using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Google.Protobuf;
using SharpCompress.Compressors.LZMA;

namespace CS2Clipper.Core.Steam;

public sealed record ManifestChunkData(byte[] Sha, uint Crc, ulong Offset, uint CbOriginal, uint CbCompressed)
{
    public string ShaHex => Convert.ToHexString(Sha).ToLowerInvariant();
}

public sealed record ManifestFileMapping(
    string Filename,
    ulong Size,
    uint Flags,
    byte[] ShaFilename,
    byte[] ShaContent,
    List<ManifestChunkData> Chunks);

public sealed record ChunkSlice(
    ManifestChunkData Chunk,
    int SkipInChunk,
    int TakeFromChunk,
    int DestOffset);

/// <summary>
/// Pure-C#, zero-new-dependency Steam depot 1 MB chunk-range fetcher (Option 1 fallback).
/// Intersects VPK entry byte ranges against ContentManifestPayload chunks, downloads only overlapping
/// ~1 MB CDN chunks, decrypts with the depot AES-256 key, and decompresses VZip (LZMA) / ZIP payloads.
/// </summary>
public static class SteamChunkRangeFetcher
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    public static List<ManifestFileMapping> DecodeContentManifestPayload(ReadOnlySpan<byte> protoBytes)
    {
        var list = new List<ManifestFileMapping>();
        var cis = new CodedInputStream(protoBytes.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == 1)
                list.Add(DecodeFileMapping(cis.ReadBytes().Span));
            else
                cis.SkipLastField();
        }
        return list;
    }

    private static ManifestFileMapping DecodeFileMapping(ReadOnlySpan<byte> bytes)
    {
        string filename = "";
        ulong size = 0;
        uint flags = 0;
        byte[] shaName = [];
        byte[] shaContent = [];
        var chunks = new List<ManifestChunkData>();

        var cis = new CodedInputStream(bytes.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: filename = cis.ReadString(); break;
                case 2: size = cis.ReadUInt64(); break;
                case 3: flags = cis.ReadUInt32(); break;
                case 4: shaName = cis.ReadBytes().ToByteArray(); break;
                case 5: shaContent = cis.ReadBytes().ToByteArray(); break;
                case 6: chunks.Add(DecodeChunkData(cis.ReadBytes().Span)); break;
                default: cis.SkipLastField(); break;
            }
        }
        return new ManifestFileMapping(filename.Replace('\\', '/'), size, flags, shaName, shaContent, chunks);
    }

    private static ManifestChunkData DecodeChunkData(ReadOnlySpan<byte> bytes)
    {
        byte[] sha = [];
        uint crc = 0;
        ulong offset = 0;
        uint cbOrig = 0;
        uint cbComp = 0;

        var cis = new CodedInputStream(bytes.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: sha = cis.ReadBytes().ToByteArray(); break;
                case 2: crc = cis.ReadFixed32(); break;
                case 3: offset = cis.ReadUInt64(); break;
                case 4: cbOrig = cis.ReadUInt32(); break;
                case 5: cbComp = cis.ReadUInt32(); break;
                default: cis.SkipLastField(); break;
            }
        }
        return new ManifestChunkData(sha, crc, offset, cbOrig, cbComp);
    }

    /// <summary>
    /// Computes the minimal set of ~1 MB Steam depot chunks covering [rangeOffset, rangeOffset + rangeLength).
    /// </summary>
    public static List<ChunkSlice> ComputeOverlappingChunks(
        IReadOnlyList<ManifestChunkData> fileChunks,
        ulong rangeOffset,
        uint rangeLength)
    {
        if (rangeLength == 0) return [];
        ulong rangeEnd = rangeOffset + rangeLength;
        var slices = new List<ChunkSlice>();

        foreach (var ch in fileChunks.OrderBy(c => c.Offset))
        {
            ulong chStart = ch.Offset;
            ulong chEnd = chStart + ch.CbOriginal;
            if (ch.CbOriginal == 0 || chEnd <= rangeOffset) continue;
            if (chStart >= rangeEnd) break;

            ulong overlapStart = Math.Max(chStart, rangeOffset);
            ulong overlapEnd = Math.Min(chEnd, rangeEnd);
            int skip = checked((int)(overlapStart - chStart));
            int take = checked((int)(overlapEnd - overlapStart));
            int destOff = checked((int)(overlapStart - rangeOffset));
            slices.Add(new ChunkSlice(ch, skip, take, destOff));
        }

        return slices;
    }

    /// <summary>
    /// Decrypts a Steam depot chunk using AES-256 (first 16 bytes encrypted via ECB as IV, rest CBC/PKCS7).
    /// </summary>
    public static byte[] DecryptSteamChunk(byte[] encrypted, byte[] depotKey)
    {
        if (depotKey.Length != 32)
            throw new ArgumentException("Steam depot key must be 32 bytes (AES-256).", nameof(depotKey));
        if (encrypted.Length < 32 || (encrypted.Length % 16) != 0)
            throw new InvalidDataException($"Invalid encrypted Steam chunk length: {encrypted.Length}.");

        using var aes = Aes.Create();
        aes.Key = depotKey;
        var iv = aes.DecryptEcb(encrypted.AsSpan(0, 16), PaddingMode.None);
        return aes.DecryptCbc(encrypted.AsSpan(16), iv, PaddingMode.PKCS7);
    }

    /// <summary>
    /// Encrypts a plaintext chunk in the exact Steam depot chunk format (used by unit tests).
    /// </summary>
    public static byte[] EncryptSteamChunk(byte[] plaintext, byte[] depotKey, byte[]? iv = null)
    {
        if (depotKey.Length != 32)
            throw new ArgumentException("Steam depot key must be 32 bytes (AES-256).", nameof(depotKey));
        var useIv = iv ?? RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = depotKey;
        var encIv = aes.EncryptEcb(useIv, PaddingMode.None);
        var encBody = aes.EncryptCbc(plaintext, useIv, PaddingMode.PKCS7);
        var outBuf = new byte[encIv.Length + encBody.Length];
        Buffer.BlockCopy(encIv, 0, outBuf, 0, encIv.Length);
        Buffer.BlockCopy(encBody, 0, outBuf, encIv.Length, encBody.Length);
        return outBuf;
    }

    /// <summary>
    /// Decompresses a decrypted Steam depot chunk: supports PK/ZIP, Valve VZip ('VZ' 'a' ... 'zv'), or raw bytes.
    /// </summary>
    public static byte[] DecompressSteamChunk(byte[] decrypted, uint expectedUncompressedLength)
    {
        if (decrypted.Length >= 4 && decrypted[0] == (byte)'P' && decrypted[1] == (byte)'K')
        {
            using var ms = new MemoryStream(decrypted);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault() ?? throw new InvalidDataException("Empty ZIP chunk.");
            using var es = entry.Open();
            using var outMs = new MemoryStream(checked((int)expectedUncompressedLength));
            es.CopyTo(outMs);
            return outMs.ToArray();
        }

        if (decrypted.Length >= 22 &&
            decrypted[0] == (byte)'V' && decrypted[1] == (byte)'Z' && decrypted[2] == (byte)'a' &&
            decrypted[^2] == (byte)'z' && decrypted[^1] == (byte)'v')
        {
            // Header: 'V'(0) 'Z'(1) 'a'(2) + timestamp/crc(3..7) + 5-byte LZMA properties(7..12)
            // Footer: 4-byte CRC32 + 4-byte uncompressed size + 'z' 'v' (10 bytes total)
            var props = decrypted.AsSpan(7, 5).ToArray();
            int payloadLen = decrypted.Length - 12 - 10;
            uint footerSize = BinaryPrimitives.ReadUInt32LittleEndian(decrypted.AsSpan(decrypted.Length - 6, 4));
            if (footerSize > 64u * 1024u * 1024u)
                throw new InvalidDataException($"VZip chunk declares unreasonable uncompressed size: {footerSize} bytes.");
            using var payloadStream = new MemoryStream(decrypted, 12, payloadLen, writable: false);
            using var lzma = new LzmaStream(props, payloadStream, payloadLen, footerSize, null, false);
            using var outMs = new MemoryStream(checked((int)footerSize));
            lzma.CopyTo(outMs);
            return outMs.ToArray();
        }

        // Already uncompressed
        if (decrypted.Length == expectedUncompressedLength)
            return decrypted;

        throw new NotSupportedException(
            $"Unsupported Steam chunk format (magic: {(decrypted.Length >= 2 ? $"0x{decrypted[0]:X2}{decrypted[1]:X2}" : "short")}).");
    }

    public static async Task<byte[]> FetchEntryBytesAsync(
        string cdnBaseUrl,
        string? cdnAuthQuery,
        uint depotId,
        byte[] depotKey,
        ManifestFileMapping shardMapping,
        ulong entryOffset,
        uint entryLength,
        CancellationToken ct = default)
    {
        var slices = ComputeOverlappingChunks(shardMapping.Chunks, entryOffset, entryLength);
        if (slices.Count == 0 && entryLength > 0)
            throw new InvalidOperationException($"No manifest chunks cover {shardMapping.Filename} [{entryOffset}..{entryOffset + entryLength}).");

        var output = new byte[entryLength];
        var baseUrl = cdnBaseUrl.TrimEnd('/');
        var auth = string.IsNullOrEmpty(cdnAuthQuery) ? "" : (cdnAuthQuery.StartsWith('?') ? cdnAuthQuery : "?" + cdnAuthQuery);

        foreach (var slice in slices)
        {
            var url = $"{baseUrl}/depot/{depotId}/chunk/{slice.Chunk.ShaHex}{auth}";
            using var resp = await Http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            var encrypted = await resp.Content.ReadAsByteArrayAsync(ct);
            var decrypted = DecryptSteamChunk(encrypted, depotKey);
            var rawChunk = DecompressSteamChunk(decrypted, slice.Chunk.CbOriginal);
            if (slice.SkipInChunk + slice.TakeFromChunk > rawChunk.Length)
                throw new InvalidDataException($"Decompressed chunk {slice.Chunk.ShaHex} shorter than expected ({rawChunk.Length}).");
            Buffer.BlockCopy(rawChunk, slice.SkipInChunk, output, slice.DestOffset, slice.TakeFromChunk);
        }

        return output;
    }
}
