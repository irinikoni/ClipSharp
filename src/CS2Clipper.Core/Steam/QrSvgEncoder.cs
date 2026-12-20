using System.Globalization;
using System.Text;

namespace CS2Clipper.Core.Steam;

/// <summary>
/// Pure C#, zero-dependency, Native-AOT-safe QR Code SVG generator (Byte mode, ECC-L, Versions 1–6).
/// Supports payloads up to 134 UTF-8 bytes (Steam QR challenge URLs are ~35–60 bytes).
/// </summary>
public static class QrSvgEncoder
{
    private readonly record struct VersionSpec(int Version, int DataCodewords, int EccCodewords, int[] AlignCenters);

    // Standard ISO/IEC 18004 ECC-L single-block specs (Versions 1..5) and 2-block spec (Version 6 = 68*2 data, 18*2 ecc).
    private static readonly VersionSpec[] Specs =
    [
        new(1, 19, 7, []),
        new(2, 34, 10, [6, 18]),
        new(3, 55, 15, [6, 22]),
        new(4, 80, 20, [6, 26]),
        new(5, 108, 26, [6, 30]),
        new(6, 136, 36, [6, 34]),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrSvgEncoder()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
            GfExp[i] = GfExp[i - 255];
    }

    public static string EncodeToSvgDataUri(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        VersionSpec spec = default;
        bool found = false;
        foreach (var s in Specs)
        {
            if (payload.Length + 2 <= s.DataCodewords)
            {
                spec = s;
                found = true;
                break;
            }
        }
        if (!found)
            throw new ArgumentException($"QR payload too long ({payload.Length} bytes; max 134 bytes).");

        var data = BuildDataCodewords(payload, spec.DataCodewords);
        byte[] finalStream;
        if (spec.Version == 6)
        {
            // Version 6-L uses 2 equal blocks of 68 data + 18 ECC codewords, interleaved.
            var b1 = data[..68];
            var b2 = data[68..136];
            var e1 = ComputeReedSolomon(b1, 18);
            var e2 = ComputeReedSolomon(b2, 18);
            finalStream = new byte[172];
            int k = 0;
            for (int i = 0; i < 68; i++) { finalStream[k++] = b1[i]; finalStream[k++] = b2[i]; }
            for (int i = 0; i < 18; i++) { finalStream[k++] = e1[i]; finalStream[k++] = e2[i]; }
        }
        else
        {
            var ecc = ComputeReedSolomon(data, spec.EccCodewords);
            finalStream = [.. data, .. ecc];
        }

        int size = 17 + 4 * spec.Version;
        var modules = new bool[size, size];
        var isFunc = new bool[size, size];

        DrawFinder(modules, isFunc, size, 0, 0);
        DrawFinder(modules, isFunc, size, size - 7, 0);
        DrawFinder(modules, isFunc, size, 0, size - 7);
        DrawTiming(modules, isFunc, size);

        if (spec.AlignCenters.Length >= 2)
        {
            foreach (var cy in spec.AlignCenters)
            {
                foreach (var cx in spec.AlignCenters)
                {
                    if ((cx == 6 && cy == 6) || (cx == 6 && cy == size - 7) || (cx == size - 7 && cy == 6))
                        continue;
                    DrawAlignment(modules, isFunc, cx, cy);
                }
            }
        }

        // Dark module
        modules[size - 8, 8] = true;
        isFunc[size - 8, 8] = true;

        // Reserve format info bits
        for (int i = 0; i < 9; i++)
        {
            if (i != 6) { isFunc[8, i] = true; isFunc[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunc[8, size - 1 - i] = true;
            isFunc[size - 1 - i, 8] = true;
        }

        // Place data bits (upward/downward zig-zag)
        int bitIdx = 0;
        int totalBits = finalStream.Length * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (isFunc[r, c]) continue;
                    bool dark = false;
                    if (bitIdx < totalBits)
                        dark = ((finalStream[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                    bitIdx++;
                    // Mask 0: (r + c) % 2 == 0
                    if (((r + c) & 1) == 0) dark = !dark;
                    modules[r, c] = dark;
                }
            }
            upward = !upward;
        }

        // Write format info for ECC-L + Mask 0 (0x77C4)
        DrawFormatInfo(modules, size, 0x77C4);

        // Render compact SVG
        const int quiet = 4;
        int viewSize = size + quiet * 2;
        var sb = new StringBuilder(4096);
        // SVG is machine-readable output: always format numbers with the invariant culture.
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {viewSize} {viewSize}\" shape-rendering=\"crispEdges\">");
        sb.Append(CultureInfo.InvariantCulture, $"<rect width=\"{viewSize}\" height=\"{viewSize}\" fill=\"#fff\"/>");
        sb.Append("<path fill=\"#000\" d=\"");
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (modules[r, c])
                    sb.Append(CultureInfo.InvariantCulture, $"M{c + quiet},{r + quiet}h1v1h-1z");
            }
        }
        sb.Append("\"/></svg>");
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static byte[] BuildDataCodewords(byte[] payload, int capacity)
    {
        var bits = new List<bool>(capacity * 8);
        void AppendBits(int val, int len)
        {
            for (int i = len - 1; i >= 0; i--)
                bits.Add(((val >> i) & 1) != 0);
        }

        // Byte mode (0100), 8-bit char count (versions 1..9)
        AppendBits(0b0100, 4);
        AppendBits(payload.Length, 8);
        foreach (var b in payload) AppendBits(b, 8);

        int maxBits = capacity * 8;
        int term = Math.Min(4, maxBits - bits.Count);
        AppendBits(0, term);
        while ((bits.Count & 7) != 0) bits.Add(false);

        var bytes = new byte[capacity];
        int byteCount = bits.Count / 8;
        for (int i = 0; i < byteCount; i++)
        {
            byte val = 0;
            for (int j = 0; j < 8; j++)
                val = (byte)((val << 1) | (bits[i * 8 + j] ? 1 : 0));
            bytes[i] = val;
        }
        byte[] pad = [0xEC, 0x11];
        for (int i = byteCount; i < capacity; i++)
            bytes[i] = pad[(i - byteCount) & 1];
        return bytes;
    }

    private static byte[] ComputeReedSolomon(byte[] data, int eccLen)
    {
        var gen = new byte[eccLen + 1];
        gen[0] = 1;
        for (int i = 0; i < eccLen; i++)
        {
            byte factor = GfExp[i];
            for (int j = i + 1; j >= 1; j--)
                gen[j] = (byte)(gen[j] ^ GfMul(gen[j - 1], factor));
        }

        var rem = new byte[eccLen];
        foreach (var b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, eccLen - 1);
            rem[eccLen - 1] = 0;
            for (int j = 0; j < eccLen; j++)
                rem[j] = (byte)(rem[j] ^ GfMul(gen[j + 1], factor));
        }
        return rem;
    }

    private static byte GfMul(byte a, byte b) =>
        (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static void DrawFinder(bool[,] m, bool[,] f, int size, int left, int top)
    {
        for (int r = -1; r <= 7; r++)
        {
            for (int c = -1; c <= 7; c++)
            {
                int rr = top + r, cc = left + c;
                if (rr < 0 || cc < 0 || rr >= size || cc >= size) continue;
                bool dark = (r is >= 0 and <= 6 && c is >= 0 and <= 6) &&
                            (r is 0 or 6 || c is 0 or 6 || (r is >= 2 and <= 4 && c is >= 2 and <= 4));
                m[rr, cc] = dark;
                f[rr, cc] = true;
            }
        }
    }

    private static void DrawTiming(bool[,] m, bool[,] f, int size)
    {
        for (int i = 8; i < size - 8; i++)
        {
            bool dark = (i & 1) == 0;
            m[6, i] = dark; f[6, i] = true;
            m[i, 6] = dark; f[i, 6] = true;
        }
    }

    private static void DrawAlignment(bool[,] m, bool[,] f, int cx, int cy)
    {
        for (int r = -2; r <= 2; r++)
        {
            for (int c = -2; c <= 2; c++)
            {
                bool dark = Math.Max(Math.Abs(r), Math.Abs(c)) != 1;
                m[cy + r, cx + c] = dark;
                f[cy + r, cx + c] = true;
            }
        }
    }

    private static void DrawFormatInfo(bool[,] m, int size, int formatBits)
    {
        bool Bit(int idx) => ((formatBits >> idx) & 1) != 0;
        for (int i = 0; i < 6; i++) m[8, i] = Bit(14 - i);
        m[8, 7] = Bit(8);
        m[8, 8] = Bit(7);
        m[7, 8] = Bit(6);
        for (int i = 0; i < 6; i++) m[5 - i, 8] = Bit(5 - i);

        for (int i = 0; i < 7; i++) m[size - 1 - i, 8] = Bit(14 - i);
        for (int i = 0; i < 8; i++) m[8, size - 8 + i] = Bit(7 - i);
    }
}
