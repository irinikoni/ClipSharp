using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Steam;

public sealed partial class SteamSessionManager
{
    private static async Task<byte[]> PostAuthProtoAsync(string url, byte[] protoReq, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("input_protobuf_encoded", Convert.ToBase64String(protoReq))
        ]);
        using var resp = await Http.PostAsync(url, form, ct);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsByteArrayAsync(ct);
        var hdrResult = resp.Headers.TryGetValues("x-eresult", out var vals) ? vals.FirstOrDefault() : "1";
        if (hdrResult != "1" && hdrResult != "0")
            throw new InvalidOperationException($"Steam auth endpoint returned EResult={hdrResult}.");
        return raw;
    }

    private static async Task<List<string>> FetchCmWebSocketEndpointsAsync(CancellationToken ct)
    {
        var json = await Http.GetStringAsync("https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cmtype=websockets&maxcount=5", ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<string>();
        if (doc.RootElement.TryGetProperty("response", out var resp) &&
            resp.TryGetProperty("serverlist", out var sl) &&
            sl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sl.EnumerateArray())
            {
                if (item.TryGetProperty("endpoint", out var ep) && ep.GetString() is { Length: > 0 } str)
                    list.Add(str);
            }
        }
        return list;
    }

    /// <summary>
    /// Requests the AES-256 depot decryption key from Steam CM (EMsg 5438 -> 5439) for Option 1 chunk-range fallback.
    /// </summary>
    public async Task<byte[]?> GetDepotDecryptionKeyAsync(uint depotId, uint appId = Cs2AppId, CancellationToken ct = default)
    {
        if (!await EnsureLoggedInAsync(ct))
            throw new InvalidOperationException("Not signed into Steam. Scan the QR code in Settings first.");
        var ctx = Volatile.Read(ref _conn) ?? throw new InvalidOperationException("Steam connection is not active.");

        await ctx.DepotKeyLock.WaitAsync(ct);
        try
        {
            var tcs = new TaskCompletionSource<(int, byte[]?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ctx.ExpectedDepotKeyId = depotId;
                ctx.PendingDepotKeyTcs = tcs;
            }

            byte[] reqBody;
            using (var ms = new MemoryStream())
            using (var cos = new CodedOutputStream(ms, leaveOpen: true))
            {
                cos.WriteTag(1, WireFormat.WireType.Varint);
                cos.WriteUInt32(depotId);
                cos.WriteTag(2, WireFormat.WireType.Varint);
                cos.WriteUInt32(appId);
                cos.Flush();
                reqBody = ms.ToArray();
            }

            await SendCmProtoAsync(ctx, EMsgClientGetDepotDecryptionKey, EncodeProtoHeader(_steamId64, ctx.ClientSessionId, 0), reqBody, ct);

            using var reg = ct.Register(() => tcs.TrySetCanceled());
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15), ct));
            if (done != tcs.Task)
                return null;
            var (eresult, key) = await tcs.Task;
            return eresult == 1 && key is { Length: 32 } ? key : null;
        }
        finally
        {
            lock (_gate)
            {
                ctx.ExpectedDepotKeyId = 0;
                ctx.PendingDepotKeyTcs = null;
            }
            ctx.DepotKeyLock.Release();
        }
    }

    /// <summary>
    /// Requests a temporary Steam depot manifest request code via ContentServerDirectory.GetManifestRequestCode#1.
    /// </summary>
    public async Task<ulong?> GetManifestRequestCodeAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        string appBranch = "public",
        CancellationToken ct = default)
    {
        if (!await EnsureLoggedInAsync(ct))
            throw new InvalidOperationException("Not signed into Steam. Scan the QR code in Settings first.");
        var ctx = Volatile.Read(ref _conn) ?? throw new InvalidOperationException("Steam connection is not active.");

        byte[] reqBody;
        using (var ms = new MemoryStream())
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt32(appId);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt32(depotId);
            cos.WriteTag(3, WireFormat.WireType.Varint);
            cos.WriteUInt64(manifestId);
            if (!string.IsNullOrEmpty(appBranch))
            {
                cos.WriteTag(4, WireFormat.WireType.LengthDelimited);
                cos.WriteString(appBranch);
            }
            cos.Flush();
            reqBody = ms.ToArray();
        }

        ulong jobId = (ulong)Interlocked.Increment(ref ctx.JobSeq);
        var tcs = new TaskCompletionSource<(int EResult, byte[] Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.PendingJobs[jobId] = tcs;
        try
        {
            var hdr = EncodeProtoHeader(_steamId64, ctx.ClientSessionId, 0, jobIdSource: jobId, targetJobName: "ContentServerDirectory.GetManifestRequestCode#1");
            await SendCmProtoAsync(ctx, EMsgServiceMethodCallFromClient, hdr, reqBody, ct);
            using var reg = ct.Register(() => tcs.TrySetCanceled());
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15), ct));
            if (done != tcs.Task)
                return null;
            var (eresult, respBody) = await tcs.Task;
            if (eresult != 1 || respBody.Length == 0)
                return null;
            var cis = new CodedInputStream(respBody);
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) == 1)
                    return cis.ReadUInt64();
                cis.SkipLastField();
            }
            return null;
        }
        finally
        {
            ctx.PendingJobs.TryRemove(jobId, out _);
        }
    }

    public static byte[] EncodeProtoHeader(
        ulong steamId,
        int clientSessionId,
        uint routingAppId,
        ulong jobIdSource = 0,
        string? targetJobName = null)
    {
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms, leaveOpen: true);
        if (steamId != 0)
        {
            cos.WriteTag(1, WireFormat.WireType.Fixed64);
            cos.WriteFixed64(steamId);
        }
        if (clientSessionId != 0)
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteInt32(clientSessionId);
        }
        if (routingAppId != 0)
        {
            cos.WriteTag(3, WireFormat.WireType.Varint);
            cos.WriteUInt32(routingAppId);
        }
        if (jobIdSource != 0)
        {
            cos.WriteTag(10, WireFormat.WireType.Fixed64);
            cos.WriteFixed64(jobIdSource);
        }
        if (!string.IsNullOrEmpty(targetJobName))
        {
            cos.WriteTag(12, WireFormat.WireType.LengthDelimited);
            cos.WriteString(targetJobName);
        }
        cos.Flush();
        return ms.ToArray();
    }

    public static (ulong SteamId, int ClientSessionId) DecodeProtoHeader(ReadOnlySpan<byte> hdr)
    {
        var (sid, sessId, _, _) = DecodeProtoHeaderFull(hdr);
        return (sid, sessId);
    }

    private static (ulong SteamId, int ClientSessionId, ulong JobIdTarget, int EResult) DecodeProtoHeaderFull(ReadOnlySpan<byte> hdr)
    {
        ulong sid = 0;
        int sessId = 0;
        ulong jobTarget = 0;
        int eresult = 1;
        var cis = new CodedInputStream(hdr.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: sid = cis.ReadFixed64(); break;
                case 2: sessId = cis.ReadInt32(); break;
                case 11: jobTarget = cis.ReadFixed64(); break;
                case 13: eresult = cis.ReadInt32(); break;
                default: cis.SkipLastField(); break;
            }
        }
        return (sid, sessId, jobTarget, eresult);
    }

    public static ulong? ParseSteamIdFromJwt(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight((b64.Length + 3) / 4 * 4, '=');
            var bytes = Convert.FromBase64String(b64);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("sub", out var sub))
            {
                if (sub.ValueKind == JsonValueKind.String &&
                    ulong.TryParse(sub.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var u))
                    return u;
                if (sub.ValueKind == JsonValueKind.Number && sub.TryGetUInt64(out var un))
                    return un;
            }
        }
        catch { }
        return null;
    }

    private bool IsQrLifecycleCurrent(long lifecycleVersion) =>
        Volatile.Read(ref _disposed) == 0 && Interlocked.Read(ref _lifecycleVersion) == lifecycleVersion;

    private void ThrowIfQrLifecycleChanged(long lifecycleVersion)
    {
        lock (_gate)
        {
            if (!IsQrLifecycleCurrent(lifecycleVersion))
                throw new OperationCanceledException("Steam QR login was cancelled because the Steam session changed.");
        }
    }

    private void SetQrIfCurrent(long lifecycleVersion, QrLoginState state)
    {
        lock (_gate)
        {
            if (!IsQrLifecycleCurrent(lifecycleVersion))
                throw new OperationCanceledException("Steam QR login was cancelled because the Steam session changed.");
            SetQr(state);
        }
    }

    private void SetQrErrorIfCurrent(long lifecycleVersion, Exception ex)
    {
        lock (_gate)
        {
            if (!IsQrLifecycleCurrent(lifecycleVersion)) return;
            SetQr(new QrLoginState(false, false, null, null, null, ex.Message, ex.Message));
        }
    }

    private async Task CompleteQrLogin(long lifecycleVersion, string accountName, string refreshToken)
    {
        ConnectionContext? previous = null;
        ulong previousSid = 0;
        var newSid = ParseSteamIdFromJwt(refreshToken);

        // Serialize the account change with logon. This also closes the tail window where an
        // old logon could otherwise return just as new QR credentials were being published.
        await _connectLock.WaitAsync();
        try
        {
            lock (_gate)
            {
                if (!IsQrLifecycleCurrent(lifecycleVersion))
                    throw new OperationCanceledException("Steam QR login was cancelled because the Steam session changed.");

                previousSid = _steamId64;
                var published = Volatile.Read(ref _conn);
                var sameAccount = published != null && published.LoggedOn && !published.IsClosed &&
                    newSid.HasValue && previousSid != 0 && newSid.Value == previousSid;

                // A same-account token refresh keeps its healthy generation and any in-flight
                // sync. An account switch (or an unproven identity) must detach and drain it.
                previous = sameAccount ? null : Interlocked.Exchange(ref _conn, null);
            }

            if (previous != null)
            {
                // Clear the old account's presence before new credentials can produce a new
                // connection. The detached generation cannot be published again by a late worker.
                try
                {
                    using var clearCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await SendGamesPlayedAsync(previous, previousSid, playing: false, clearCts.Token);
                }
                catch { }
                await TeardownConnectionAsync(previous);
            }

            lock (_gate)
            {
                // Logout/Dispose may have landed while the old generation drained.
                if (!IsQrLifecycleCurrent(lifecycleVersion))
                    throw new OperationCanceledException("Steam QR login was cancelled because the Steam session changed.");

                var sec = _secrets.Load();
                sec.SteamUsername = accountName;
                sec.SteamRefreshToken = refreshToken;
                _secrets.Save(sec);

                // Invalidate every logon that read the previous credentials while waiting for
                // _connectLock. The next EnsureLoggedInAsync takes a fresh epoch + secret snapshot.
                Interlocked.Increment(ref _lifecycleVersion);
                _steamId64 = newSid ?? _steamId64;
                SetQr(new QrLoginState(false, true, null, accountName, SteamId64, $"Signed in as {accountName}", null));
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void SetQr(QrLoginState st)
    {
        lock (_gate) _qrState = st;
    }
}