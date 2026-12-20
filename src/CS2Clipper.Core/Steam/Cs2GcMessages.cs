using Google.Protobuf;

namespace CS2Clipper.Core.Steam;

/// <summary>
/// CS2 Game Coordinator message IDs &amp; zero-reflection Google.Protobuf coded-stream codecs
/// verified against SteamTracking/Protobufs and SteamKit2 3.5.0.
/// </summary>
public static class Cs2GcMsgIds
{
    public const uint EMsgGCClientWelcome = 4004;
    public const uint EMsgGCClientHello = 4006;
    public const uint EMsgGCCStrike15_v2_MatchList = 9139;
    public const uint EMsgGCCStrike15_v2_MatchListRequestFullGameInfo = 9147;
    // Sent by the GC when it rejects the client session (e.g. a ClientHello without a
    // CMsgClientHello version body after CS2 updates). Verified live 2026-12-19.
    public const uint EMsgGCCStrike15_v2_ClientLogonFatalError = 9187;
}

public sealed class CMsgGCCStrike15_v2_MatchListRequestFullGameInfo
{
    public ulong MatchId { get; set; }
    public ulong OutcomeId { get; set; }
    public uint Token { get; set; }

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms, leaveOpen: true);
        if (MatchId != 0)
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(MatchId);
        }
        if (OutcomeId != 0)
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt64(OutcomeId);
        }
        if (Token != 0)
        {
            cos.WriteTag(3, WireFormat.WireType.Varint);
            cos.WriteUInt32(Token);
        }
        cos.Flush();
        return ms.ToArray();
    }

    public static CMsgGCCStrike15_v2_MatchListRequestFullGameInfo Decode(ReadOnlySpan<byte> data)
    {
        var msg = new CMsgGCCStrike15_v2_MatchListRequestFullGameInfo();
        var cis = new CodedInputStream(data.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: msg.MatchId = cis.ReadUInt64(); break;
                case 2: msg.OutcomeId = cis.ReadUInt64(); break;
                case 3: msg.Token = cis.ReadUInt32(); break;
                default: cis.SkipLastField(); break;
            }
        }
        return msg;
    }
}

public sealed class CMsgGCCStrike15_v2_MatchList
{
    public uint MsgRequestId { get; set; }
    public uint AccountId { get; set; }
    public uint ServerTime { get; set; }
    public List<CDataGCCStrike15_v2_MatchInfo> Matches { get; set; } = [];

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms, leaveOpen: true);
        if (MsgRequestId != 0)
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt32(MsgRequestId);
        }
        if (AccountId != 0)
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt32(AccountId);
        }
        if (ServerTime != 0)
        {
            cos.WriteTag(3, WireFormat.WireType.Varint);
            cos.WriteUInt32(ServerTime);
        }
        foreach (var m in Matches)
        {
            var b = m.Encode();
            cos.WriteTag(4, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(b));
        }
        cos.Flush();
        return ms.ToArray();
    }

    public static CMsgGCCStrike15_v2_MatchList Decode(ReadOnlySpan<byte> data)
    {
        var msg = new CMsgGCCStrike15_v2_MatchList();
        var cis = new CodedInputStream(data.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: msg.MsgRequestId = cis.ReadUInt32(); break;
                case 2: msg.AccountId = cis.ReadUInt32(); break;
                case 3: msg.ServerTime = cis.ReadUInt32(); break;
                case 4:
                    msg.Matches.Add(CDataGCCStrike15_v2_MatchInfo.Decode(cis.ReadBytes().Span));
                    break;
                default: cis.SkipLastField(); break;
            }
        }
        return msg;
    }
}

public sealed class CDataGCCStrike15_v2_MatchInfo
{
    public ulong MatchId { get; set; }
    public uint MatchTime { get; set; }
    public CMsgGCCStrike15_v2_MatchmakingServerRoundStats? RoundStatsLegacy { get; set; }
    public List<CMsgGCCStrike15_v2_MatchmakingServerRoundStats> RoundStatsAll { get; set; } = [];

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms, leaveOpen: true);
        if (MatchId != 0)
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(MatchId);
        }
        if (MatchTime != 0)
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt32(MatchTime);
        }
        if (RoundStatsLegacy != null)
        {
            cos.WriteTag(4, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(RoundStatsLegacy.Encode()));
        }
        foreach (var rs in RoundStatsAll)
        {
            cos.WriteTag(5, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(rs.Encode()));
        }
        cos.Flush();
        return ms.ToArray();
    }

    public static CDataGCCStrike15_v2_MatchInfo Decode(ReadOnlySpan<byte> data)
    {
        var msg = new CDataGCCStrike15_v2_MatchInfo();
        var cis = new CodedInputStream(data.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: msg.MatchId = cis.ReadUInt64(); break;
                case 2: msg.MatchTime = cis.ReadUInt32(); break;
                case 4:
                    msg.RoundStatsLegacy = CMsgGCCStrike15_v2_MatchmakingServerRoundStats.Decode(cis.ReadBytes().Span);
                    break;
                case 5:
                    msg.RoundStatsAll.Add(CMsgGCCStrike15_v2_MatchmakingServerRoundStats.Decode(cis.ReadBytes().Span));
                    break;
                default: cis.SkipLastField(); break;
            }
        }
        return msg;
    }
}

public sealed class CMsgGCCStrike15_v2_MatchmakingServerRoundStats
{
    public ulong ReservationId { get; set; }
    public string? Map { get; set; }
    public int Round { get; set; }
    public int MatchDuration { get; set; }

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms, leaveOpen: true);
        if (ReservationId != 0)
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(ReservationId);
        }
        if (!string.IsNullOrEmpty(Map))
        {
            cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
            cos.WriteString(Map);
        }
        if (Round != 0)
        {
            cos.WriteTag(4, WireFormat.WireType.Varint);
            cos.WriteInt32(Round);
        }
        if (MatchDuration != 0)
        {
            cos.WriteTag(15, WireFormat.WireType.Varint);
            cos.WriteInt32(MatchDuration);
        }
        cos.Flush();
        return ms.ToArray();
    }

    public static CMsgGCCStrike15_v2_MatchmakingServerRoundStats Decode(ReadOnlySpan<byte> data)
    {
        var msg = new CMsgGCCStrike15_v2_MatchmakingServerRoundStats();
        var cis = new CodedInputStream(data.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: msg.ReservationId = cis.ReadUInt64(); break;
                case 3: msg.Map = cis.ReadString(); break;
                case 4: msg.Round = cis.ReadInt32(); break;
                case 15: msg.MatchDuration = cis.ReadInt32(); break;
                default: cis.SkipLastField(); break;
            }
        }
        return msg;
    }
}
