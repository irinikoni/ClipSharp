using System.Buffers.Binary;
using System.Numerics;

namespace CS2Clipper.Core.Steam;

public sealed record DecodedShareCode(ulong MatchId, ulong OutcomeId, uint Token);

/// <summary>
/// Encodes/decodes CS2 match share codes (CSGO-xxxxx-xxxxx-xxxxx-xxxxx-xxxxx)
/// using Valve's Base57 dictionary.
/// </summary>
public static class ShareCodeCodec
{
    private const string Dictionary = "ABCDEFGHJKLMNOPQRSTUVWXYZabcdefhijkmnopqrstuvwxyz23456789";

    public static DecodedShareCode Decode(string shareCode)
    {
        var clean = shareCode.Trim();
        if (clean.StartsWith("CSGO-", StringComparison.OrdinalIgnoreCase))
            clean = clean[5..];
        clean = clean.Replace("-", "");
        if (clean.Length != 25)
            throw new FormatException($"Invalid CS2 share code length: '{shareCode}'");

        BigInteger big = BigInteger.Zero;
        for (int i = clean.Length - 1; i >= 0; i--)
        {
            int idx = Dictionary.IndexOf(clean[i]);
            if (idx < 0)
                throw new FormatException($"Invalid character '{clean[i]}' in share code '{shareCode}'");
            big = big * 57 + idx;
        }

        // Convert to big-endian 18-byte buffer.
        var raw = big.ToByteArray(isUnsigned: true, isBigEndian: true);
        var buf = new byte[18];
        if (raw.Length > 18)
            throw new FormatException($"Decoded share code overflowed 18 bytes: '{shareCode}'");
        Buffer.BlockCopy(raw, 0, buf, 18 - raw.Length, raw.Length);

        // Valve stores fields in little-endian inside the reversed 18-byte payload.
        ulong matchId = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0, 8));
        ulong outcomeId = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(8, 8));
        uint token = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(16, 2));
        return new DecodedShareCode(matchId, outcomeId, token);
    }

    public static string Encode(ulong matchId, ulong outcomeId, uint token)
    {
        var buf = new byte[18];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), matchId);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), outcomeId);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)token);

        var big = new BigInteger(buf, isUnsigned: true, isBigEndian: true);
        var chars = new char[25];
        for (int i = 0; i < 25; i++)
        {
            big = BigInteger.DivRem(big, 57, out var rem);
            chars[i] = Dictionary[(int)rem];
        }

        var s = new string(chars);
        return $"CSGO-{s[..5]}-{s[5..10]}-{s[10..15]}-{s[15..20]}-{s[20..25]}";
    }
}
