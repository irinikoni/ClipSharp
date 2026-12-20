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
    private async Task ConnectAndLogonAsync(string accountName, string refreshToken, CancellationToken ct, long? expectedLifecycleVersion = null)
    {
        var lifecycleVersion = expectedLifecycleVersion ?? Interlocked.Read(ref _lifecycleVersion);
        ThrowIfDisposed();
        await _connectLock.WaitAsync(ct);
        try
        {
            ThrowIfDisposed();
            if (Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
                throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");
            // Detach the previous generation, then stop and join its workers BEFORE publishing
            // any new connection state, so an old receive/heartbeat loop can never observe or
            // clear the new generation's logon/GC/pending state.
            var previous = Interlocked.Exchange(ref _conn, null);
            if (previous != null)
                await TeardownConnectionAsync(previous);
            if (Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
                throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");

            var endpoints = await FetchCmWebSocketEndpointsAsync(ct);
            if (endpoints.Count == 0)
                throw new InvalidOperationException("No Steam WebSocket CM servers returned.");

            ClientWebSocket? connected = null;
            foreach (var ep in endpoints.Take(3))
            {
                var ws = new ClientWebSocket();
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(8));
                    await ws.ConnectAsync(new Uri($"wss://{ep}/cmsocket/"), attemptCts.Token);
                    connected = ws;
                    break;
                }
                catch
                {
                    ws.Dispose();
                }
            }
            if (connected == null)
                throw new InvalidOperationException("Could not connect to any Steam WebSocket CM server.");
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
            {
                connected.Dispose();
                ThrowIfDisposed();
                throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");
            }

            var ctx = new ConnectionContext(Interlocked.Increment(ref _generationCounter), connected);
            Volatile.Write(ref _conn, ctx);

            // Dispose/logout is terminal: if either raced with this connect, tear the fresh
            // generation down instead of leaving it published.
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
            {
                Interlocked.CompareExchange(ref _conn, null, ctx);
                await TeardownConnectionAsync(ctx);
                ThrowIfDisposed();
                throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");
            }

            ctx.ReceiveTask = Task.Run(() => ReceiveLoopAsync(ctx, ctx.Cts.Token), ctx.Cts.Token);

            try
            {
                byte[] logonBody;
                using (var ms = new MemoryStream())
                using (var cos = new CodedOutputStream(ms, leaveOpen: true))
                {
                    cos.WriteTag(1, WireFormat.WireType.Varint);
                    cos.WriteUInt32(65580);
                    cos.WriteTag(3, WireFormat.WireType.Varint); // cell_id (field 7 is obfuscated_private_ip)
                    cos.WriteUInt32(20);
                    cos.WriteTag(8, WireFormat.WireType.Varint);
                    cos.WriteBool(true);
                    cos.WriteTag(50, WireFormat.WireType.LengthDelimited);
                    cos.WriteString(accountName);
                    cos.WriteTag(108, WireFormat.WireType.LengthDelimited);
                    cos.WriteString(refreshToken);
                    cos.Flush();
                    logonBody = ms.ToArray();
                }

                ulong sid = _steamId64 > 0 ? _steamId64 : DefaultSteamId;
                await SendCmProtoAsync(ctx, EMsgClientLogon, EncodeProtoHeader(sid, 0, 0), logonBody, ct);

                using var reg = ct.Register(() => ctx.LogonTcs.TrySetCanceled());
                var done = await Task.WhenAny(ctx.LogonTcs.Task, Task.Delay(TimeSpan.FromSeconds(20), ct));
                ct.ThrowIfCancellationRequested();
                if (done != ctx.LogonTcs.Task)
                    throw new TimeoutException("Timed out waiting for Steam logon response.");

                var eresult = await ctx.LogonTcs.Task;
                // BeginTeardown completes LogonTcs with 0 during Logout/Dispose. Report the
                // user's cancellation rather than mislabeling it as a Steam EResult=0 failure.
                if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
                {
                    ThrowIfDisposed();
                    throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");
                }
                if (eresult != 1)
                    throw new InvalidOperationException($"Steam logon failed (EResult={eresult}). Please scan QR again.");

                ctx.LoggedOn = true;
                if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _lifecycleVersion) != lifecycleVersion)
                {
                    ThrowIfDisposed();
                    throw new OperationCanceledException("Steam login was cancelled because the Steam session changed. Please retry.");
                }
            }
            catch
            {
                // Logon failed: detach this generation (if still published) and tear it down so
                // no half-open connection state lingers for the next attempt.
                Interlocked.CompareExchange(ref _conn, null, ctx);
                await TeardownConnectionAsync(ctx);
                throw;
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task EnsureGcReadyAsync(ConnectionContext ctx, CancellationToken ct)
    {
        // Re-announce CS2 as played whenever the previous announcement was cleared
        // (end of last sync / logout) or never sent on this connection generation.
        if (!ctx.GamesPlayedSent)
        {
            await SendGamesPlayedAsync(ctx, _steamId64, playing: true, ct);
            ctx.GamesPlayedSent = true;
        }

        if (ctx.GcReadyTcs?.Task.IsCompletedSuccessfully == true)
            return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.GcReadyTcs = tcs;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            await SendGcMessageAsync(ctx, Cs2GcMsgIds.EMsgGCClientHello, GcClientHelloBody, ct);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(3), ct));
            if (done == tcs.Task && await tcs.Task)
                return;
            if (ctx.IsClosed)
                throw new InvalidOperationException("Steam connection was closed while waiting for the Game Coordinator.");
        }
        throw new TimeoutException("CS2 Game Coordinator did not respond.");
    }

    /// <summary>
    /// ClientGamesPlayed (EMsg 742). playing=true announces CS2 (games_played[0].game_id,
    /// tag 2 fixed64 = 730); playing=false sends an empty message which clears the
    /// games-played list and removes the Steam "In-Game" status.
    /// </summary>
    private async Task SendGamesPlayedAsync(ConnectionContext ctx, ulong steamId, bool playing, CancellationToken ct)
    {
        byte[] gpBody;
        if (playing)
        {
            byte[] gpInner;
            using (var ms = new MemoryStream())
            using (var cos = new CodedOutputStream(ms, leaveOpen: true))
            {
                cos.WriteTag(2, WireFormat.WireType.Fixed64);
                cos.WriteFixed64(Cs2AppId);
                cos.Flush();
                gpInner = ms.ToArray();
            }
            using (var ms = new MemoryStream())
            using (var cos = new CodedOutputStream(ms, leaveOpen: true))
            {
                cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
                cos.WriteBytes(ByteString.CopyFrom(gpInner));
                cos.Flush();
                gpBody = ms.ToArray();
            }
        }
        else
        {
            // Empty CMsgClientGamesPlayed: zero games_played entries clears the status.
            gpBody = [];
        }
        await SendCmProtoAsync(ctx, EMsgClientGamesPlayed, EncodeProtoHeader(steamId, ctx.ClientSessionId, 0), gpBody, ct);
    }

    private async Task SendGcMessageAsync(ConnectionContext ctx, uint gcMsgType, byte[] protoBody, CancellationToken ct)
    {
        uint masked = gcMsgType | ProtoMask;
        var payload = new byte[8 + protoBody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), masked);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), 0);
        if (protoBody.Length > 0)
            Buffer.BlockCopy(protoBody, 0, payload, 8, protoBody.Length);

        byte[] gcClientBody;
        using (var ms = new MemoryStream())
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt32(Cs2AppId);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt32(masked);
            cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(payload));
            cos.WriteTag(4, WireFormat.WireType.Fixed64);
            cos.WriteFixed64(_steamId64);
            cos.Flush();
            gcClientBody = ms.ToArray();
        }

        await SendCmProtoAsync(ctx, EMsgClientToGC, EncodeProtoHeader(_steamId64, ctx.ClientSessionId, Cs2AppId), gcClientBody, ct);
    }

    private static async Task SendCmProtoAsync(ConnectionContext ctx, uint emsg, byte[] headerBytes, byte[] bodyBytes, CancellationToken ct)
    {
        if (ctx.IsClosed)
            throw new InvalidOperationException("Steam connection is closed.");

        var frame = new byte[8 + headerBytes.Length + bodyBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), emsg | ProtoMask);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), headerBytes.Length);
        Buffer.BlockCopy(headerBytes, 0, frame, 8, headerBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, frame, 8 + headerBytes.Length, bodyBytes.Length);

        // Per-generation send lock: a stuck send on an old generation can never block sends
        // on the current one.
        await ctx.SendLock.WaitAsync(ct);
        try
        {
            if (ctx.IsClosed)
                throw new InvalidOperationException("Steam connection is closed.");
            await ctx.Socket.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            ctx.SendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ConnectionContext ctx, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && ctx.Socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ctx.Socket.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                        return;
                    ms.Write(buf, 0, res.Count);
                }
                while (!res.EndOfMessage);

                if (ms.Length >= 8)
                    DispatchPacket(ctx, ms.GetBuffer().AsSpan(0, (int)ms.Length));
            }
        }
        catch { }
        finally
        {
            // Generation-scoped cleanup: only this connection's own state is touched, so a
            // late exit can never clear a newer generation's logon/GC/pending state.
            ctx.LoggedOn = false;
            ctx.GcReadyTcs?.TrySetResult(false);
            ctx.LogonTcs.TrySetResult(0);
            // Release any in-flight match request instead of leaving it hanging until its timeout.
            CompletePendingMatch(ctx, null);
        }
    }

    private void CompletePendingMatch(ConnectionContext ctx, CMsgGCCStrike15_v2_MatchList? result)
    {
        PendingMatchRequest? pending;
        lock (_gate)
        {
            pending = ctx.PendingMatch;
            ctx.PendingMatch = null;
        }
        pending?.Completion.TrySetResult(result);
    }

    private void DispatchPacket(ConnectionContext ctx, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 8) return;
        uint rawEmsg = BinaryPrimitives.ReadUInt32LittleEndian(packet[..4]);
        bool isProto = (rawEmsg & ProtoMask) != 0;
        uint emsg = rawEmsg & ~ProtoMask;
        if (!isProto) return;

        int hdrLen = BinaryPrimitives.ReadInt32LittleEndian(packet.Slice(4, 4));
        if (hdrLen < 0 || 8 + hdrLen > packet.Length) return;

        var hdrBytes = packet.Slice(8, hdrLen);
        var bodyBytes = packet[(8 + hdrLen)..];

        var (sid, sessId, jobTarget, hdrEResult) = DecodeProtoHeaderFull(hdrBytes);
        if (sessId != 0) ctx.ClientSessionId = sessId;
        // Account-level identity may only be updated by the currently published generation.
        // The re-check and write share _gate with connection detach/QR account switches, so a
        // late old-generation packet cannot overwrite the new account after the check.
        if (sid != 0)
        {
            lock (_gate)
            {
                if (ReferenceEquals(Volatile.Read(ref _conn), ctx))
                    _steamId64 = sid;
            }
        }

        if (emsg == EMsgMulti)
        {
            UnpackMulti(ctx, bodyBytes);
        }
        else if (emsg == EMsgServiceMethodResponse)
        {
            if (jobTarget != 0 && ctx.PendingJobs.TryRemove(jobTarget, out var jobTcs))
                jobTcs.TrySetResult((hdrEResult, bodyBytes.ToArray()));
        }
        else if (emsg == EMsgClientGetDepotDecryptionKeyResponse)
        {
            int eresult = 0;
            uint depotId = 0;
            byte[]? key = null;
            var cis = new CodedInputStream(bodyBytes.ToArray());
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                switch (WireFormat.GetTagFieldNumber(tag))
                {
                    case 1: eresult = cis.ReadInt32(); break;
                    case 2: depotId = cis.ReadUInt32(); break;
                    case 3: key = cis.ReadBytes().ToByteArray(); break;
                    default: cis.SkipLastField(); break;
                }
            }
            TaskCompletionSource<(int, byte[]?)>? target = null;
            lock (_gate)
            {
                if (ctx.PendingDepotKeyTcs != null && (ctx.ExpectedDepotKeyId == 0 || ctx.ExpectedDepotKeyId == depotId))
                    target = ctx.PendingDepotKeyTcs;
            }
            target?.TrySetResult((eresult, key));
        }
        else if (emsg == EMsgClientLogOnResponse)
        {
            int eresult = 0;
            int hbSeconds = 30;
            var cis = new CodedInputStream(bodyBytes.ToArray());
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                switch (WireFormat.GetTagFieldNumber(tag))
                {
                    case 1: eresult = cis.ReadInt32(); break;
                    case 3: hbSeconds = cis.ReadInt32(); break;
                    default: cis.SkipLastField(); break;
                }
            }
            if (eresult == 1) StartHeartbeat(ctx, Math.Max(10, hbSeconds));
            ctx.LogonTcs.TrySetResult(eresult);
        }
        else if (emsg == EMsgClientFromGC)
        {
            uint appid = 0;
            uint gcMsgType = 0;
            byte[]? gcPayload = null;
            var cis = new CodedInputStream(bodyBytes.ToArray());
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                switch (WireFormat.GetTagFieldNumber(tag))
                {
                    case 1: appid = cis.ReadUInt32(); break;
                    case 2: gcMsgType = cis.ReadUInt32(); break;
                    case 3: gcPayload = cis.ReadBytes().ToByteArray(); break;
                    default: cis.SkipLastField(); break;
                }
            }
            if (appid != Cs2AppId) return;
            uint unmasked = gcMsgType & ~ProtoMask;
            if (unmasked == Cs2GcMsgIds.EMsgGCClientWelcome)
            {
                ctx.GcReadyTcs?.TrySetResult(true);
            }
            else if (unmasked == Cs2GcMsgIds.EMsgGCCStrike15_v2_ClientLogonFatalError && gcPayload is { Length: >= 8 })
            {
                // The GC actively rejected the session (e.g. versionless ClientHello after a
                // CS2 update, or an account restriction). Surface the real reason instead of
                // letting the hello loop time out with a misleading "did not respond".
                var (code, country) = ParseGcLogonFatalError(gcPayload);
                ctx.GcReadyTcs?.TrySetException(new InvalidOperationException(
                    $"CS2 Game Coordinator rejected the session (ClientLogonFatalError code {code}" +
                    (string.IsNullOrEmpty(country) ? "" : $", country {country}") +
                    "). The account may be restricted (VAC/game ban or cooldown), or the client hello version is stale."));
            }
            else if (unmasked == Cs2GcMsgIds.EMsgGCCStrike15_v2_MatchList && gcPayload is { Length: >= 8 })
            {
                int gcHdrLen = BinaryPrimitives.ReadInt32LittleEndian(gcPayload.AsSpan(4, 4));
                int offset = 8 + Math.Max(0, gcHdrLen);
                if (offset <= gcPayload.Length)
                {
                    var list = CMsgGCCStrike15_v2_MatchList.Decode(gcPayload.AsSpan(offset));
                    PendingMatchRequest? pending;
                    lock (_gate) pending = ctx.PendingMatch;
                    // Correlate by generation (the pending request lives on this generation's own
                    // context, so a reply arriving on any other generation can never reach it) and
                    // by full request identity, not just match id.
                    if (pending != null && ReplyMatchesRequest(list, pending))
                        pending.Completion.TrySetResult(list);
                }
            }
        }
    }

    // Test hook: reflection cannot marshal byte[] into ReadOnlySpan<byte>, so tests enter
    // through this internal wrapper (InternalsVisibleTo CS2Clipper.Core.Tests). The context
    // is passed as object because ConnectionContext is private.
    internal void DispatchPacketForTesting(object ctx, byte[] packet) => DispatchPacket((ConnectionContext)ctx, packet);

    /// <summary>
    /// Parses a CMsgGCCStrike15_v2_ClientLogonFatalError GC payload (8-byte GC message header
    /// followed by the protobuf body: errorcode = field 1, message = field 2, country = field 3).
    /// Captured live vector: payload E32300800000000008041A024E4C decodes to code 4, country "NL".
    /// </summary>
    internal static (uint Code, string Country) ParseGcLogonFatalError(byte[] gcPayload)
    {
        if (gcPayload.Length < 8) return (0, "");
        int hdrLen = BinaryPrimitives.ReadInt32LittleEndian(gcPayload.AsSpan(4, 4));
        int offset = 8 + Math.Max(0, hdrLen);
        if (offset >= gcPayload.Length) return (0, "");

        uint code = 0;
        string country = "";
        var cis = new CodedInputStream(gcPayload.AsSpan(offset).ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: code = cis.ReadUInt32(); break;
                case 3: country = cis.ReadString(); break;
                default: cis.SkipLastField(); break;
            }
        }
        return (code, country);
    }

    /// <summary>
    /// Full-identity correlation between a GC match-list reply and the pending request.
    /// Generation correlation is structural (the pending request lives on the replying
    /// generation's own context). Identity: a non-zero reply account id must match the logged-on
    /// account, the match id must match, and the outcome id is verified through the reply's
    /// round-stats reservation id whenever the reply carries one. The reply proto has no token
    /// field, so the token cannot be verified reply-side.
    /// </summary>
    private static bool ReplyMatchesRequest(CMsgGCCStrike15_v2_MatchList list, PendingMatchRequest pending)
    {
        if (list.AccountId != 0 && (pending.AccountId == 0 || list.AccountId != pending.AccountId))
            return false;

        foreach (var m in list.Matches)
        {
            if (m.MatchId != pending.MatchId)
                continue;

            bool sawReservation = false;
            bool reservationMatches = false;
            if (m.RoundStatsLegacy is { ReservationId: > 0 } legacy)
            {
                sawReservation = true;
                if (legacy.ReservationId == pending.OutcomeId)
                    reservationMatches = true;
            }
            foreach (var rs in m.RoundStatsAll)
            {
                if (rs.ReservationId == 0)
                    continue;
                sawReservation = true;
                if (rs.ReservationId == pending.OutcomeId)
                    reservationMatches = true;
            }

            // No reservation id in the reply: outcome identity unavailable, match id suffices.
            // Reservation ids present but none equal to the requested outcome id: this reply
            // belongs to a different request and must not complete the pending one.
            if (!sawReservation || reservationMatches)
                return true;
        }
        return false;
    }

    private void UnpackMulti(ConnectionContext ctx, ReadOnlySpan<byte> body)
    {
        uint sizeUnzipped = 0;
        byte[]? inner = null;
        var cis = new CodedInputStream(body.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: sizeUnzipped = cis.ReadUInt32(); break;
                case 2: inner = cis.ReadBytes().ToByteArray(); break;
                default: cis.SkipLastField(); break;
            }
        }
        if (inner == null || inner.Length == 0) return;

        if (sizeUnzipped > 0)
        {
            using var src = new MemoryStream(inner);
            using var gz = new GZipStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream((int)Math.Min(sizeUnzipped, 16 * 1024 * 1024));
            gz.CopyTo(dst);
            inner = dst.ToArray();
        }

        int pos = 0;
        while (pos + 4 <= inner.Length)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(inner.AsSpan(pos, 4));
            pos += 4;
            if (len <= 0 || pos + len > inner.Length) break;
            DispatchPacket(ctx, inner.AsSpan(pos, len));
            pos += len;
        }
    }

    private void StartHeartbeat(ConnectionContext ctx, int intervalSeconds)
    {
        if (ctx.IsClosed)
            return;
        if (ctx.HeartbeatTask is { IsCompleted: false })
            return; // one heartbeat loop per generation

        var ct = ctx.Cts.Token;
        ctx.HeartbeatTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && ctx.Socket.State == WebSocketState.Open)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct);
                    await SendCmProtoAsync(ctx, EMsgClientHeartBeat, EncodeProtoHeader(_steamId64, ctx.ClientSessionId, 0), [], ct);
                }
                catch { break; }
            }
        }, ct);
    }

    /// <summary>
    /// Synchronous, idempotent first phase of tearing down one connection generation: marks it
    /// closed, cancels its token, disposes its socket and releases its logon/GC/pending waiters.
    /// Never blocks on I/O, and only ever touches this generation's own state.
    /// </summary>
    private void BeginTeardown(ConnectionContext ctx)
    {
        if (!ctx.TryClose())
            return;

        ctx.LoggedOn = false;
        try { ctx.Cts.Cancel(); } catch { }
        try { ctx.Socket.Dispose(); } catch { }
        ctx.LogonTcs.TrySetResult(0);
        ctx.GcReadyTcs?.TrySetResult(false);
        CompletePendingMatch(ctx, null);
        foreach (var kv in ctx.PendingJobs)
        {
            if (ctx.PendingJobs.TryRemove(kv.Key, out var j))
                j.TrySetResult((3, [])); // EResult.NoConnection
        }
        TaskCompletionSource<(int, byte[]?)>? dk;
        lock (_gate) dk = ctx.PendingDepotKeyTcs;
        dk?.TrySetResult((3, null));
    }

    /// <summary>
    /// Terminal, idempotent teardown of one connection generation: synchronous cancel/dispose
    /// (never blocks on I/O) followed by a bounded join of its receive/heartbeat workers.
    /// </summary>
    private async Task TeardownConnectionAsync(ConnectionContext ctx)
    {
        BeginTeardown(ctx);
        await JoinWorkersAsync(ctx);
    }

    /// <summary>
    /// Bounded join of a generation's receive/heartbeat workers. Cancellation plus socket
    /// disposal end the loops promptly; the timeout only guards against a worker stuck in
    /// unmanaged I/O so callers never hang, and late failures are observed so they never
    /// surface as unobserved task exceptions.
    /// </summary>
    private static async Task JoinWorkersAsync(ConnectionContext ctx)
    {
        var workers = new List<Task>(2);
        if (ctx.ReceiveTask != null) workers.Add(ctx.ReceiveTask);
        if (ctx.HeartbeatTask != null) workers.Add(ctx.HeartbeatTask);
        if (workers.Count == 0)
            return;

        var all = Task.WhenAll(workers);
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)));
        if (finished != all)
        {
            _ = all.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return;
        }

        try { await all; } catch { /* workers swallow their own errors */ }
        try { ctx.Cts.Dispose(); } catch { }
    }

}
