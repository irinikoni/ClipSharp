using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSharp.Core.Diagnostics;

namespace ClipSharp.Core.Steam;

public sealed record GsiStatusSnapshot(
    bool Running,
    int Port,
    bool ConfigInstalled,
    string? CurrentMap,
    string? CurrentPhase,
    string? RoundPhase,
    DateTimeOffset? LastHeartbeatUtc,
    int MatchEndedCount,
    string? Error);

/// <summary>
/// Lightweight loopback-only HTTP listener for Counter-Strike 2 Game State Integration (GSI).
/// Uses <see cref="TcpListener"/> on <c>127.0.0.1</c> so no http.sys URL ACLs or admin rights
/// are required. Detects transitions into <c>map.phase == "gameover"</c> to trigger sync promptly.
/// </summary>
public sealed class Cs2GsiListener : IDisposable
{
    public const string ConfigFileName = "gamestate_integration_cs2clipper.cfg";
    public const string CoachConfigFileName = "gamestate_integration_cs2coach.cfg";
    public const int DefaultPort = 30077;
    public const int DefaultCoachPort = 30078;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 256 * 1024;
    private static readonly TimeSpan MatchEndCooldown = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _port;
    private string _expectedToken = "";
    private bool _running;
    private string? _currentMap;
    private string? _currentPhase;
    private string? _roundPhase;
    private DateTimeOffset? _lastHeartbeatUtc;
    private DateTimeOffset _lastMatchEndedUtc = DateTimeOffset.MinValue;
    private string? _lastMatchEndedMap;
    private int _matchEndedCount;
    private string? _error;

    public event Action<string>? MatchEnded;
    public event Action<JsonElement>? PayloadReceived;

    public static string GenerateAuthToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string GetConfigPath(string csgoDir, string fileName = ConfigFileName) =>
        Path.Combine(Path.GetFullPath(csgoDir), "cfg", fileName);

    public static string BuildConfigText(int port, string authToken, string serviceName = "ClipSharp GSI v1")
    {
        var clampedPort = Math.Clamp(port, 1024, 65535);
        return string.Create(CultureInfo.InvariantCulture,
            $$"""
            "{{serviceName}}"
            {
                "uri"           "http://127.0.0.1:{{clampedPort}}/"
                "timeout"       "5.0"
                "buffer"        "0.1"
                "throttle"      "0.3"
                "heartbeat"     "15.0"
                "auth"
                {
                    "token"     "{{authToken}}"
                }
                "data"
                {
                    "provider"              "1"
                    "map"                   "1"
                    "round"                 "1"
                    "player_id"             "1"
                    "player_state"          "1"
                    "player_weapons"        "1"
                    "player_match_stats"    "1"
                }
            }
            """);
    }

    public static bool InstallConfig(string csgoDir, int port, string authToken, string fileName = ConfigFileName, string serviceName = "ClipSharp GSI v1")
    {
        if (string.IsNullOrWhiteSpace(csgoDir)) return false;
        var cfgDir = Path.Combine(Path.GetFullPath(csgoDir), "cfg");
        if (!Directory.Exists(cfgDir)) return false;
        var dest = Path.Combine(cfgDir, fileName);
        var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, BuildConfigText(port, authToken, serviceName), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, dest, overwrite: true);
            return true;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static bool RemoveConfig(string csgoDir, string fileName = ConfigFileName)
    {
        if (string.IsNullOrWhiteSpace(csgoDir)) return false;
        var path = GetConfigPath(csgoDir, fileName);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public int Start(int port, string expectedToken)
    {
        if (port != 0 && (port < 1024 || port > 65535))
            throw new ArgumentOutOfRangeException(nameof(port), "GSI port must be between 1024 and 65535.");

        Stop();
        lock (_gate)
        {
            _expectedToken = expectedToken ?? "";
            _error = null;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start(backlog: 8);
                _listener = listener;
                _port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _running = true;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, ct));
                return _port;
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                _running = false;
                try { listener.Stop(); } catch { }
                _cts.Dispose();
                _cts = null;
                throw;
            }
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            loop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            _running = false;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        if (loop != null)
        {
            try { loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        cts?.Dispose();
    }

    public GsiStatusSnapshot GetStatus(bool configInstalled = false)
    {
        lock (_gate)
        {
            return new GsiStatusSnapshot(
                _running,
                _port,
                configInstalled,
                _currentMap,
                _currentPhase,
                _roundPhase,
                _lastHeartbeatUtc,
                _matchEndedCount,
                _error);
        }
    }

    public void SetError(string? message)
    {
        lock (_gate) _error = message;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                AppLog.Warn($"GSI accept error: {ex.Message}");
                continue;
            }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            try
            {
                using var stream = client.GetStream();
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(5));
                var rct = reqCts.Token;

                var headerBytes = await ReadUntilHeaderEndAsync(stream, rct).ConfigureAwait(false);
                if (headerBytes == null)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", rct).ConfigureAwait(false);
                    return;
                }

                var headerText = Encoding.ASCII.GetString(headerBytes.Header);
                var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", rct).ConfigureAwait(false);
                    return;
                }

                var reqParts = lines[0].Split(' ');
                if (reqParts.Length < 2 || !string.Equals(reqParts[0], "POST", StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, 405, "Method Not Allowed", rct).ConfigureAwait(false);
                    return;
                }

                int contentLength = 0;
                bool isChunked = false;
                for (int i = 1; i < lines.Length; i++)
                {
                    var colon = lines[i].IndexOf(':');
                    if (colon <= 0) continue;
                    var name = lines[i][..colon].Trim();
                    var val = lines[i][(colon + 1)..].Trim();
                    if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
                        {
                            await WriteResponseAsync(stream, 400, "Bad Content-Length", rct).ConfigureAwait(false);
                            return;
                        }
                    }
                    else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                             val.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        isChunked = true;
                    }
                }

                if (isChunked)
                {
                    await WriteResponseAsync(stream, 400, "Unsupported Encoding", rct).ConfigureAwait(false);
                    return;
                }
                if (contentLength > MaxBodyBytes)
                {
                    await WriteResponseAsync(stream, 413, "Payload Too Large", rct).ConfigureAwait(false);
                    return;
                }

                var body = new byte[contentLength];
                var copied = Math.Min(headerBytes.Extra.Length, contentLength);
                if (copied > 0) Buffer.BlockCopy(headerBytes.Extra, 0, body, 0, copied);
                int offset = copied;
                while (offset < contentLength)
                {
                    int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), rct).ConfigureAwait(false);
                    if (n == 0) break;
                    offset += n;
                }
                if (offset < contentLength)
                {
                    await WriteResponseAsync(stream, 400, "Incomplete Body", rct).ConfigureAwait(false);
                    return;
                }

                int status = ProcessPayload(body);
                var statusMsg = status switch
                {
                    200 => "OK",
                    401 => "Unauthorized",
                    _ => "Bad Request",
                };
                await WriteResponseAsync(stream, status, statusMsg, rct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private int ProcessPayload(byte[] jsonBytes)
    {
        if (jsonBytes.Length == 0) return 400;
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return 400;

            string? expectedToken;
            lock (_gate) expectedToken = _expectedToken;
            if (!string.IsNullOrEmpty(expectedToken))
            {
                string? received = null;
                if (root.TryGetProperty("auth", out var authEl) &&
                    authEl.ValueKind == JsonValueKind.Object &&
                    authEl.TryGetProperty("token", out var tokEl) &&
                    tokEl.ValueKind == JsonValueKind.String)
                    received = tokEl.GetString();

                var expBytes = Encoding.UTF8.GetBytes(expectedToken);
                var recBytes = Encoding.UTF8.GetBytes(received ?? "");
                if (!CryptographicOperations.FixedTimeEquals(expBytes, recBytes))
                    return 401;
            }

            string? mapName = null;
            string? mapPhase = null;
            string? roundPhase = null;

            if (root.TryGetProperty("map", out var mapEl) && mapEl.ValueKind == JsonValueKind.Object)
            {
                if (mapEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    mapName = nEl.GetString();
                if (mapEl.TryGetProperty("phase", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                    mapPhase = pEl.GetString()?.ToLowerInvariant();
            }
            if (root.TryGetProperty("round", out var roundEl) && roundEl.ValueKind == JsonValueKind.Object)
            {
                if (roundEl.TryGetProperty("phase", out var rpEl) && rpEl.ValueKind == JsonValueKind.String)
                    roundPhase = rpEl.GetString()?.ToLowerInvariant();
            }

            bool fireMatchEnded = false;
            string endedMap = "";
            var now = DateTimeOffset.UtcNow;

            lock (_gate)
            {
                var prevPhase = _currentPhase;
                _lastHeartbeatUtc = now;
                if (!string.IsNullOrWhiteSpace(mapName)) _currentMap = mapName;
                if (!string.IsNullOrWhiteSpace(mapPhase)) _currentPhase = mapPhase;
                if (!string.IsNullOrWhiteSpace(roundPhase)) _roundPhase = roundPhase;

                bool transitionedToGameOver =
                    string.Equals(mapPhase, "gameover", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(prevPhase, "gameover", StringComparison.OrdinalIgnoreCase);

                if (transitionedToGameOver)
                {
                    endedMap = _currentMap ?? "unknown";
                    bool cooldownElapsed = (now - _lastMatchEndedUtc) >= MatchEndCooldown ||
                                           !string.Equals(_lastMatchEndedMap, endedMap, StringComparison.OrdinalIgnoreCase);
                    if (cooldownElapsed)
                    {
                        _lastMatchEndedUtc = now;
                        _lastMatchEndedMap = endedMap;
                        _matchEndedCount++;
                        fireMatchEnded = true;
                    }
                }
            }

            try { PayloadReceived?.Invoke(root); }
            catch (Exception ex) { AppLog.Warn($"GSI PayloadReceived handler error: {ex.Message}"); }

            if (fireMatchEnded)
            {
                AppLog.Info($"GSI detected match end on {endedMap}.");
                try { MatchEnded?.Invoke(endedMap); }
                catch (Exception ex) { AppLog.Warn($"GSI MatchEnded handler error: {ex.Message}"); }
            }
            return 200;
        }
        catch (JsonException)
        {
            return 400;
        }
    }

    private sealed record HeaderReadResult(byte[] Header, byte[] Extra);

    private static async Task<HeaderReadResult?> ReadUntilHeaderEndAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        while (ms.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) return null;
            ms.Write(buf, 0, n);
            var data = ms.GetBuffer();
            int len = (int)ms.Length;
            for (int i = 0; i <= len - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    var header = new byte[i];
                    Buffer.BlockCopy(data, 0, header, 0, i);
                    int extraLen = len - (i + 4);
                    var extra = new byte[extraLen];
                    if (extraLen > 0) Buffer.BlockCopy(data, i + 4, extra, 0, extraLen);
                    return new HeaderReadResult(header, extra);
                }
            }
        }
        return null;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string body, CancellationToken ct)
    {
        var bodyBytes = Encoding.ASCII.GetBytes(body);
        var reason = code switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            _ => "Error",
        };
        var head = Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture,
                $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => Stop();
}
