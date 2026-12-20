using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Steam;

public sealed record QrLoginState(
    bool Running,
    bool LoggedIn,
    string? QrDataUri,
    string? AccountName,
    ulong? SteamId64,
    string Message,
    string? Error);

/// <summary>
/// Tiny Native-AOT-safe Steam client using HTTPS QR auth + raw ClientWebSocket CM + Google.Protobuf
/// coded streams (zero SteamKit2, zero protobuf-net, zero Reflection.Emit).
/// Powers Steam QR sign-in and CS2 Game Coordinator match URL lookups (EMsg 9147 -> 9139).
///
/// Lifecycle: every connection gets a generation-owned <see cref="ConnectionContext"/> holding all
/// per-connection state (socket, cancellation, logon/GC waiters, pending match request, worker
/// tasks). Receive/heartbeat loops only ever touch their own generation's context, so a late loop
/// from an old connection can never clear a newer connection's logon/GC/pending state.
/// </summary>
public sealed partial class SteamSessionManager : IDisposable
{
    public const uint Cs2AppId = 730;
    private const uint ProtoMask = 0x80000000u;
    private const uint EMsgMulti = 1;
    private const uint EMsgServiceMethodResponse = 147;
    private const uint EMsgServiceMethodCallFromClient = 151;
    private const uint EMsgClientHeartBeat = 703;
    private const uint EMsgClientGamesPlayed = 742;
    private const uint EMsgClientLogOnResponse = 751;
    private const uint EMsgClientGetDepotDecryptionKey = 5438;
    private const uint EMsgClientGetDepotDecryptionKeyResponse = 5439;
    private const uint EMsgClientToGC = 5452;
    private const uint EMsgClientFromGC = 5453;
    private const uint EMsgClientLogon = 5514;
    private const ulong DefaultSteamId = 0x0110000100000000UL;

    // CS2's GC rejects a ClientHello that carries no CMsgClientHello version body with
    // ClientLogonFatalError (9187) — verified live 2026-12-19 after the 1.42.0.x update and
    // matching the community fix (csfloat/inspect#198, node-globaloffensive PR #86). The GC
    // accepted every tested version (2000202 / 2000244 / 2000827) that day, so this only needs
    // to be a plausible recent engine version, bumped when Valve starts refusing older ones.
    internal const uint GcClientHelloVersion = 2000827;

    // CMsgClientHello body: version (field 1). Sent with every EMsgGCClientHello.
    internal static readonly byte[] GcClientHelloBody = BuildGcClientHelloBody();

    private static byte[] BuildGcClientHelloBody()
    {
        using var ms = new MemoryStream();
        var cos = new CodedOutputStream(ms, leaveOpen: true);
        cos.WriteTag(1, WireFormat.WireType.Varint);
        cos.WriteUInt32(GcClientHelloVersion);
        cos.Flush();
        return ms.ToArray();
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    private readonly SecretStore _secrets;
    private readonly object _gate = new();
    // Serializes the whole logon + GC match-request pipeline so only one match
    // request is in flight at a time and a late GC reply can never complete a newer request.
    private readonly SemaphoreSlim _matchRequestLock = new(1, 1);
    // Serializes connection establishment so two concurrent logons can never publish
    // competing connection generations.
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    // The currently published connection generation. Always access via Volatile/Interlocked.
    private ConnectionContext? _conn;
    private long _generationCounter;
    private long _lifecycleVersion; // Incremented by logout/dispose to invalidate in-flight logons/QR saves.
    private ulong _steamId64;
    private int _disposed; // Interlocked; terminal once set
    private QrLoginState _qrState = new(false, false, null, null, null, "Not signed in", null);

    /// <summary>An in-flight GC match request and the identity a reply must prove to complete it.</summary>
    private sealed record PendingMatchRequest(
        ulong MatchId,
        ulong OutcomeId,
        uint Token,
        uint AccountId,
        TaskCompletionSource<CMsgGCCStrike15_v2_MatchList?> Completion);

    /// <summary>
    /// Generation-owned connection state. Every mutable piece of per-connection state lives on
    /// this object, so worker loops of one generation can never observe or mutate another
    /// generation's state.
    /// </summary>
    private sealed class ConnectionContext
    {
        private int _closed;

        public ConnectionContext(long generation, ClientWebSocket socket)
        {
            Generation = generation;
            Socket = socket;
        }

        public long Generation { get; }
        public ClientWebSocket Socket { get; }
        public CancellationTokenSource Cts { get; } = new();
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public SemaphoreSlim DepotKeyLock { get; } = new(1, 1);
        public TaskCompletionSource<int> LogonTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? ReceiveTask;
        public Task? HeartbeatTask;
        public TaskCompletionSource<bool>? GcReadyTcs;
        public PendingMatchRequest? PendingMatch;
        public uint ExpectedDepotKeyId;
        public TaskCompletionSource<(int EResult, byte[]? Key)>? PendingDepotKeyTcs;
        public System.Collections.Concurrent.ConcurrentDictionary<ulong, TaskCompletionSource<(int EResult, byte[] Body)>> PendingJobs { get; } = new();
        public long JobSeq;
        public bool GamesPlayedSent;
        public volatile bool LoggedOn;
        public int ClientSessionId;

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        /// <summary>Atomically marks this generation closed; false when it was already closed.</summary>
        public bool TryClose() => Interlocked.Exchange(ref _closed, 1) == 0;
    }

    public bool IsLoggedOn
    {
        get
        {
            var ctx = Volatile.Read(ref _conn);
            return ctx != null && !ctx.IsClosed && ctx.LoggedOn && ctx.Socket.State == WebSocketState.Open;
        }
    }

    public ulong? SteamId64 => _steamId64 > 0 ? _steamId64 : null;

    public QrLoginState QrState
    {
        get { lock (_gate) return _qrState; }
    }

    public SteamSessionManager(SecretStore secrets)
    {
        _secrets = secrets;
        try
        {
            var sec = _secrets.Load();
            if (!string.IsNullOrEmpty(sec.SteamRefreshToken))
                _steamId64 = ParseSteamIdFromJwt(sec.SteamRefreshToken) ?? 0;
        }
        catch (InvalidDataException ex)
        {
            // Keep the UI available so the user can move aside/repair the file explicitly.
            // All later load/save paths remain strict and will not overwrite the bad file.
            Diagnostics.AppLog.Warn($"Steam secrets are unavailable: {ex.Message}");
        }
    }

    public Task StartQrLoginAsync()
    {
        ThrowIfDisposed();
        long lifecycleVersion;
        lock (_gate)
        {
            // Capture the epoch in the same critical section that publishes Running. Logout
            // cannot slip between the check and the state write and leave a stale QR running.
            ThrowIfDisposed();
            lifecycleVersion = Interlocked.Read(ref _lifecycleVersion);
            if (_qrState.Running) return Task.CompletedTask;
            _qrState = new QrLoginState(true, false, null, null, null, "Starting Steam QR auth...", null);
        }

        return Task.Run(async () =>
        {
            try
            {
                // 1. BeginAuthSessionViaQR (tag 1: device_friendly_name, tag 2: platform_type = 1)
                byte[] beginReq;
                using (var ms = new MemoryStream())
                using (var cos = new CodedOutputStream(ms, leaveOpen: true))
                {
                    cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
                    cos.WriteString("CS2Clipper");
                    cos.WriteTag(2, WireFormat.WireType.Varint);
                    cos.WriteUInt32(1);
                    cos.Flush();
                    beginReq = ms.ToArray();
                }

                var beginBytes = await PostAuthProtoAsync(
                    "https://api.steampowered.com/IAuthenticationService/BeginAuthSessionViaQR/v1/",
                    beginReq, CancellationToken.None);
                ThrowIfQrLifecycleChanged(lifecycleVersion);

                ulong clientId = 0;
                string challengeUrl = "";
                byte[] requestId = [];
                float interval = 5.0f;
                {
                    var cis = new CodedInputStream(beginBytes);
                    uint tag;
                    while ((tag = cis.ReadTag()) != 0)
                    {
                        switch (WireFormat.GetTagFieldNumber(tag))
                        {
                            case 1: clientId = cis.ReadUInt64(); break;
                            case 2: challengeUrl = cis.ReadString(); break;
                            case 3: requestId = cis.ReadBytes().ToByteArray(); break;
                            case 4: interval = cis.ReadFloat(); break;
                            default: cis.SkipLastField(); break;
                        }
                    }
                }

                if (clientId == 0 || string.IsNullOrEmpty(challengeUrl) || requestId.Length == 0)
                    throw new InvalidOperationException("Steam did not return a valid QR session.");

                SetQrIfCurrent(lifecycleVersion, new QrLoginState(true, false, QrSvgEncoder.EncodeToSvgDataUri(challengeUrl), null, null,
                    "Scan QR code with the Steam Mobile App...", null));

                // 2. PollAuthSessionStatus until refresh_token arrives (~2 min timeout)
                var deadline = DateTime.UtcNow.AddMinutes(2);
                string accountName = "";
                string refreshToken = "";

                while (DateTime.UtcNow < deadline)
                {
                    ThrowIfQrLifecycleChanged(lifecycleVersion);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(interval, 2.0, 6.0)));
                    ThrowIfQrLifecycleChanged(lifecycleVersion);

                    byte[] pollReq;
                    using (var ms = new MemoryStream())
                    using (var cos = new CodedOutputStream(ms, leaveOpen: true))
                    {
                        cos.WriteTag(1, WireFormat.WireType.Varint);
                        cos.WriteUInt64(clientId);
                        cos.WriteTag(2, WireFormat.WireType.LengthDelimited);
                        cos.WriteBytes(ByteString.CopyFrom(requestId));
                        cos.Flush();
                        pollReq = ms.ToArray();
                    }

                    var pollBytes = await PostAuthProtoAsync(
                        "https://api.steampowered.com/IAuthenticationService/PollAuthSessionStatus/v1/",
                        pollReq, CancellationToken.None);
                    ThrowIfQrLifecycleChanged(lifecycleVersion);

                    ulong newClientId = 0;
                    string newChallenge = "";
                    {
                        var cis = new CodedInputStream(pollBytes);
                        uint tag;
                        while ((tag = cis.ReadTag()) != 0)
                        {
                            switch (WireFormat.GetTagFieldNumber(tag))
                            {
                                case 1: newClientId = cis.ReadUInt64(); break;
                                case 2: newChallenge = cis.ReadString(); break;
                                case 3: refreshToken = cis.ReadString(); break;
                                case 6: accountName = cis.ReadString(); break;
                                default: cis.SkipLastField(); break;
                            }
                        }
                    }

                    if (newClientId != 0) clientId = newClientId;
                    if (!string.IsNullOrEmpty(newChallenge))
                    {
                        challengeUrl = newChallenge;
                        SetQrIfCurrent(lifecycleVersion, new QrLoginState(true, false, QrSvgEncoder.EncodeToSvgDataUri(challengeUrl), null, null,
                            "QR refreshed — scan with Steam Mobile App...", null));
                    }
                    if (!string.IsNullOrEmpty(refreshToken))
                        break;
                }

                if (string.IsNullOrEmpty(refreshToken))
                    throw new TimeoutException("QR sign-in timed out. Please try again.");

                await CompleteQrLogin(lifecycleVersion, accountName, refreshToken);
            }
            catch (Exception ex)
            {
                // A late network failure or cancellation must not overwrite a newer Signed out
                // or Signed in state. Only the attempt that still owns the epoch may report it.
                SetQrErrorIfCurrent(lifecycleVersion, ex);
            }
        });
    }

    public async Task<bool> EnsureLoggedInAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        long lifecycleVersion;
        SecretPayload sec;
        lock (_gate)
        {
            // Take the epoch and credential snapshot atomically with QR completion/logout.
            // ConnectAndLogonAsync re-checks this epoch after every await and before publishing.
            ThrowIfDisposed();
            lifecycleVersion = Interlocked.Read(ref _lifecycleVersion);
            if (IsLoggedOn) return true;
            sec = _secrets.Load();
            if (string.IsNullOrEmpty(sec.SteamUsername) || string.IsNullOrEmpty(sec.SteamRefreshToken))
                return false;

            _steamId64 = ParseSteamIdFromJwt(sec.SteamRefreshToken) ?? _steamId64;
        }

        await ConnectAndLogonAsync(sec.SteamUsername, sec.SteamRefreshToken, ct, lifecycleVersion);
        return IsLoggedOn;
    }

    public async Task<CMsgGCCStrike15_v2_MatchList?> RequestMatchInfoAsync(DecodedShareCode code, CancellationToken ct = default)
    {
        if (SteamEnvironment.IsCs2Running())
            throw new InvalidOperationException("CS2 is currently running. Close CS2 before syncing via Steam GC.");

        // Serialize the entire logon + GC request pipeline: only one match request is
        // in flight at any moment, so a late reply from a previous (e.g. timed-out)
        // request can never satisfy this one.
        await _matchRequestLock.WaitAsync(ct);
        try
        {
            if (!await EnsureLoggedInAsync(ct))
                throw new InvalidOperationException("Not signed into Steam. Scan the QR code in Settings first.");

            // Bind the whole request (GC handshake, send, reply correlation) to the single
            // connection generation that is current right now.
            var ctx = Volatile.Read(ref _conn) ?? throw new InvalidOperationException("Steam WebSocket not connected.");
            await EnsureGcReadyAsync(ctx, ct);

            var accountId = _steamId64 >= SteamEnvironment.SteamId64Base
                ? (uint)(_steamId64 - SteamEnvironment.SteamId64Base)
                : 0;
            var pending = new PendingMatchRequest(code.MatchId, code.OutcomeId, code.Token, accountId,
                new TaskCompletionSource<CMsgGCCStrike15_v2_MatchList?>(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_gate) ctx.PendingMatch = pending;
            try
            {
                var reqBody = new CMsgGCCStrike15_v2_MatchListRequestFullGameInfo
                {
                    MatchId = code.MatchId,
                    OutcomeId = code.OutcomeId,
                    Token = code.Token,
                }.Encode();

                await SendGcMessageAsync(ctx, Cs2GcMsgIds.EMsgGCCStrike15_v2_MatchListRequestFullGameInfo, reqBody, ct);

                using var reg = ct.Register(() => pending.Completion.TrySetCanceled());
                var done = await Task.WhenAny(pending.Completion.Task, Task.Delay(TimeSpan.FromSeconds(15), ct));
                ct.ThrowIfCancellationRequested();
                if (done != pending.Completion.Task)
                    return null;
                return await pending.Completion.Task;
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(ctx.PendingMatch, pending))
                        ctx.PendingMatch = null;
                }
            }
        }
        finally
        {
            _matchRequestLock.Release();
        }
    }

    /// <summary>
    /// Sends an empty ClientGamesPlayed so Steam clears the "In-Game" status that
    /// syncing leaves behind. Bounded best-effort send; re-arms GC readiness on the generation
    /// the clear was sent on so the next sync re-announces games-played and re-hellos the GC.
    /// </summary>
    public async Task ClearGamesPlayedAsync(CancellationToken ct = default)
    {
        var ctx = Volatile.Read(ref _conn);
        if (ctx == null || ctx.IsClosed || !ctx.LoggedOn || ctx.Socket.State != WebSocketState.Open)
            return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await SendGamesPlayedAsync(ctx, _steamId64, playing: false, timeoutCts.Token);
        }
        finally
        {
            ctx.GamesPlayedSent = false;
            ctx.GcReadyTcs = null;
        }
    }

    public void Logout()
    {
        ConnectionContext? ctx = null;
        ulong sid = 0;
        try
        {
            lock (_gate)
            {
                // Idempotent: repeated calls find no published connection and simply re-apply
                // the signed-out state. A disposed manager ignores logout (disposal is terminal).
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                // Serialize the epoch check + credential write with QR completion. This keeps
                // an old QR task from resurrecting a session after logout.
                Interlocked.Increment(ref _lifecycleVersion);
                ctx = Interlocked.Exchange(ref _conn, null);
                sid = _steamId64;
                _steamId64 = 0;
                try { _secrets.ClearSteamSession(); }
                finally { SetQr(new QrLoginState(false, false, null, null, null, "Signed out", null)); }
            }
        }
        finally
        {
            if (ctx != null)
            {
                // Best-effort games-played clear, then terminal teardown with a worker join —
                // all off the calling thread so a UI caller never blocks on socket I/O.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var clearCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await SendGamesPlayedAsync(ctx, sid, playing: false, clearCts.Token);
                    }
                    catch { }
                    await TeardownConnectionAsync(ctx);
                });
            }
        }
    }

    public void Dispose()
    {
        ConnectionContext? ctx;
        ulong sid;
        lock (_gate)
        {
            // Terminal and idempotent: the first call wins, later calls are no-ops. The lock
            // also prevents a QR completion from saving credentials after this epoch change.
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Interlocked.Increment(ref _lifecycleVersion);
            ctx = Interlocked.Exchange(ref _conn, null);
            sid = _steamId64;
        }
        if (ctx == null)
            return;

        // Same non-blocking pattern as Logout: bounded best-effort games-played clear, then
        // cancel/dispose and join the generation's workers on a background thread so the
        // calling (possibly UI) thread never blocks on socket I/O.
        _ = Task.Run(async () =>
        {
            try
            {
                using var clearCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SendGamesPlayedAsync(ctx, sid, playing: false, clearCts.Token);
            }
            catch { }
            await TeardownConnectionAsync(ctx);
        });
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(SteamSessionManager));
    }

}
