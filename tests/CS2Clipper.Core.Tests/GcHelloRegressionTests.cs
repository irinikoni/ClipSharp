using System.Buffers.Binary;
using System.Reflection;
using CS2Clipper.Core.Steam;
using Google.Protobuf;
using Xunit;

namespace CS2Clipper.Core.Tests;

/// <summary>
/// Regression tests for the CS2 GC ClientHello handshake. Live-verified 2026-12-19: the GC
/// rejects a versionless EMsgGCClientHello with ClientLogonFatalError (9187) after CS2 updates;
/// a hello carrying a CMsgClientHello version body is accepted with ClientWelcome (4004).
/// </summary>
public sealed class GcHelloRegressionTests
{
    [Fact]
    public void ClientHelloBody_CarriesVersionField()
    {
        // The body sent with every EMsgGCClientHello must decode as CMsgClientHello with a
        // nonzero version (field 1, varint) — an empty body is rejected by the live GC.
        byte[] body = SteamSessionManager.GcClientHelloBody;
        Assert.NotEmpty(body);

        var cis = new CodedInputStream(body);
        uint tag = cis.ReadTag();
        Assert.Equal(1, WireFormat.GetTagFieldNumber(tag));
        Assert.Equal(WireFormat.WireType.Varint, WireFormat.GetTagWireType(tag));
        uint version = cis.ReadUInt32();
        Assert.Equal(SteamSessionManager.GcClientHelloVersion, version);
        Assert.True(version > 0);
        Assert.Equal(0u, cis.ReadTag()); // no trailing fields
    }

    [Fact]
    public void ParseGcLogonFatalError_DecodesLiveCapturedVector()
    {
        // Raw GC payload captured from the live CS2 GC on 2026-12-19 when the app sent a
        // versionless ClientHello: 8-byte GC header (msgtype 0x800023E3 = 9187, hdrLen 0)
        // followed by the fatal-error body { errorcode: 4, country: "NL" }.
        byte[] payload = Convert.FromHexString("E32300800000000008041A024E4C");

        var (code, country) = SteamSessionManager.ParseGcLogonFatalError(payload);

        Assert.Equal(4u, code);
        Assert.Equal("NL", country);
    }

    [Fact]
    public void ParseGcLogonFatalError_ToleratesTruncatedPayload()
    {
        Assert.Equal((0u, ""), SteamSessionManager.ParseGcLogonFatalError(Array.Empty<byte>()));
        Assert.Equal((0u, ""), SteamSessionManager.ParseGcLogonFatalError(new byte[] { 1, 2, 3 }));
        // Header claims a body beyond the payload length.
        byte[] bad = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4, 4), 100);
        Assert.Equal((0u, ""), SteamSessionManager.ParseGcLogonFatalError(bad));
    }

    [Fact]
    public void DispatchPacket_FatalError_CompletesGcReadyWithActionableException()
    {
        // Build a minimal manager + published connection, then feed a ClientFromGC packet
        // carrying the live-captured fatal error and assert the GC waiter fails fast with the
        // real reason instead of hanging until the hello-loop timeout.
        var manager = new SteamSessionManager(new SecretStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dat")));
        try
        {
            var ctx = NewContext(manager);
            SetGcReadyWaiter(ctx);

            byte[] gcPayload = Convert.FromHexString("E32300800000000008041A024E4C");
            byte[] packet = BuildClientFromGcPacket(appid: 730, msgType: 0x80000000u | 9187u, gcPayload);

            InvokeDispatch(manager, ctx, packet);

            var tcs = GetGcReadyTcs(ctx);
            Assert.True(tcs.Task.IsCompleted);
            var ex = Assert.ThrowsAny<Exception>(() => tcs.Task.GetAwaiter().GetResult());
            Assert.Contains("ClientLogonFatalError code 4", ex.Message);
            Assert.Contains("NL", ex.Message);
        }
        finally
        {
            manager.Dispose();
        }
    }

    [Fact]
    public async Task DispatchPacket_Welcome_StillCompletesGcReadySuccessfully()
    {
        var manager = new SteamSessionManager(new SecretStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dat")));
        try
        {
            var ctx = NewContext(manager);
            SetGcReadyWaiter(ctx);

            // Minimal ClientWelcome payload: 8-byte GC header (msgtype 4004|proto, hdrLen 0) + empty body.
            byte[] gcPayload = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(gcPayload.AsSpan(0, 4), 0x80000000u | 4004u);
            byte[] packet = BuildClientFromGcPacket(appid: 730, msgType: 0x80000000u | 4004u, gcPayload);

            InvokeDispatch(manager, ctx, packet);

            var tcs = GetGcReadyTcs(ctx);
            Assert.True(tcs.Task.IsCompletedSuccessfully);
            Assert.True(await tcs.Task);
        }
        finally
        {
            manager.Dispose();
        }
    }

    private static object NewContext(SteamSessionManager manager)
    {
        var ctxType = typeof(SteamSessionManager).GetNestedType("ConnectionContext", BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ConnectionContext nested type not found");
        var socket = new System.Net.WebSockets.ClientWebSocket();
        var ctx = Activator.CreateInstance(ctxType, 1L, socket)
            ?? throw new InvalidOperationException("Could not construct ConnectionContext");
        // Publish it as the manager's current connection so DispatchPacket identity checks pass.
        typeof(SteamSessionManager).GetField("_conn", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(manager, ctx);
        return ctx;
    }

    private static void SetGcReadyWaiter(object ctx)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.GetType().GetField("GcReadyTcs")!.SetValue(ctx, tcs);
    }

    private static TaskCompletionSource<bool> GetGcReadyTcs(object ctx) =>
        (TaskCompletionSource<bool>)ctx.GetType().GetField("GcReadyTcs")!.GetValue(ctx)!;

    private static byte[] BuildClientFromGcPacket(uint appid, uint msgType, byte[] gcPayload)
    {
        // CMsgClientFromGC body: appid=1 varint, msgtype=2 varint, payload=3 bytes.
        using var body = new MemoryStream();
        var cos = new CodedOutputStream(body, true);
        cos.WriteTag(1, WireFormat.WireType.Varint);
        cos.WriteUInt32(appid);
        cos.WriteTag(2, WireFormat.WireType.Varint);
        cos.WriteUInt32(msgType);
        cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
        cos.WriteBytes(ByteString.CopyFrom(gcPayload));
        cos.Flush();

        // CM packet: emsg|proto (4) + header length (4) + empty proto header + body.
        byte[] bodyBytes = body.ToArray();
        byte[] packet = new byte[8 + bodyBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), 5453u | 0x80000000u); // EMsgClientFromGC
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), 0);                     // empty proto header
        bodyBytes.CopyTo(packet, 8);
        return packet;
    }

    private static void InvokeDispatch(SteamSessionManager manager, object ctx, byte[] packet)
    {
        
        var m = typeof(SteamSessionManager).GetMethod("DispatchPacketForTesting", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("DispatchPacketForTesting not found");
        m.Invoke(manager, new[] { ctx, (object)packet });
    }
}
