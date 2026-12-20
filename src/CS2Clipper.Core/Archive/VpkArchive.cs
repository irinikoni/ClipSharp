using System.Buffers.Binary;
using System.Text;

namespace CS2Clipper.Core.Archive;

public sealed record VpkEntry(
    string Directory,
    string Name,
    string Extension,
    uint Crc32,
    ushort ArchiveIndex,
    uint EntryOffset,
    uint EntryLength,
    byte[] PreloadData)
{
    public string FullPath
    {
        get
        {
            var dir = Directory == " " || string.IsNullOrEmpty(Directory) ? "" : Directory + "/";
            var ext = Extension == " " || string.IsNullOrEmpty(Extension) ? "" : "." + Extension;
            return $"{dir}{Name}{ext}".Replace('\\', '/');
        }
    }
}

public sealed record VpkDirectory(
    string DirVpkPath,
    string BasePrefix,
    uint Version,
    Dictionary<string, VpkEntry> Entries);

/// <summary>
/// Pure-C#, zero-dependency Source 2 VPK v1/v2 directory parser, local byte slicer, and override VPK writer.
/// Powers Option 3 (local live-CS2 cosmetic slicing with 0 bytes downloaded).
/// </summary>
public static class VpkArchive
{
    public const uint VpkSignature = 0x55AA1234u;
    public const ushort DirArchiveIndex = 0x7FFF;
    private const uint DefaultShardLimitBytes = 200u * 1024u * 1024u;

    private static readonly uint[] CrcTable = BuildCrcTable();

    public static VpkDirectory ReadDirectory(string dirVpkPath)
    {
        var fullPath = Path.GetFullPath(dirVpkPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"VPK directory file not found: {fullPath}");

        var fileName = Path.GetFileName(fullPath);
        var basePrefix = fileName.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^"_dir.vpk".Length]
            : Path.GetFileNameWithoutExtension(fileName);

        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        uint sig = br.ReadUInt32();
        if (sig != VpkSignature)
            throw new InvalidDataException($"Invalid VPK signature 0x{sig:X8} in '{fullPath}'.");

        uint ver = br.ReadUInt32();
        uint treeSize = br.ReadUInt32();
        if (ver == 2)
            fs.Position += 16; // FileDataSectionSize, ArchiveMD5SectionSize, OtherMD5SectionSize, SignatureSectionSize
        else if (ver != 1)
            throw new NotSupportedException($"Unsupported VPK version {ver}.");

        long treeEnd = fs.Position + treeSize;
        var entries = new Dictionary<string, VpkEntry>(StringComparer.OrdinalIgnoreCase);

        while (fs.Position < treeEnd)
        {
            var ext = ReadCString(br);
            if (ext.Length == 0) break;

            while (fs.Position < treeEnd)
            {
                var dir = ReadCString(br);
                if (dir.Length == 0) break;

                while (fs.Position < treeEnd)
                {
                    var name = ReadCString(br);
                    if (name.Length == 0) break;

                    uint crc = br.ReadUInt32();
                    ushort preloadBytes = br.ReadUInt16();
                    ushort archiveIdx = br.ReadUInt16();
                    uint entryOffset = br.ReadUInt32();
                    uint entryLength = br.ReadUInt32();
                    ushort term = br.ReadUInt16();
                    if (term != 0xFFFF)
                        throw new InvalidDataException($"Corrupt VPK entry terminator 0x{term:X4}.");

                    byte[] preload = preloadBytes > 0 ? br.ReadBytes(preloadBytes) : [];
                    var entry = new VpkEntry(dir, name, ext, crc, archiveIdx, entryOffset, entryLength, preload);
                    entries[entry.FullPath] = entry;
                }
            }
        }

        return new VpkDirectory(fullPath, basePrefix, ver, entries);
    }

    public static byte[] ReadEntryBytes(VpkDirectory vpk, VpkEntry entry)
    {
        var total = checked((int)(entry.PreloadData.Length + entry.EntryLength));
        var buf = new byte[total];
        if (entry.PreloadData.Length > 0)
            Buffer.BlockCopy(entry.PreloadData, 0, buf, 0, entry.PreloadData.Length);

        if (entry.EntryLength == 0)
            return buf;

        if (entry.ArchiveIndex == DirArchiveIndex)
        {
            using var fs = new FileStream(vpk.DirVpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // For 0x7FFF entries, EntryOffset is relative to end of header + tree.
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            _ = br.ReadUInt32();
            uint ver = br.ReadUInt32();
            uint treeSize = br.ReadUInt32();
            long headerSize = ver == 2 ? 28 : 12;
            fs.Position = headerSize + treeSize + entry.EntryOffset;
            fs.ReadExactly(buf.AsSpan(entry.PreloadData.Length, (int)entry.EntryLength));
        }
        else
        {
            var parent = Path.GetDirectoryName(vpk.DirVpkPath)!;
            var shardPath = Path.Combine(parent, $"{vpk.BasePrefix}_{entry.ArchiveIndex:D3}.vpk");
            if (!File.Exists(shardPath))
                throw new FileNotFoundException($"VPK data shard not found: {shardPath}");
            using var fs = new FileStream(shardPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Position = entry.EntryOffset;
            fs.ReadExactly(buf.AsSpan(entry.PreloadData.Length, (int)entry.EntryLength));
        }

        return buf;
    }

    public static string WriteOverrideVpk(
        string outputDir,
        string prefix,
        IReadOnlyList<(string FullPath, byte[] Data)> files)
    {
        Directory.CreateDirectory(outputDir);

        // Deduplicate by normalized path (last entry wins) before writing directory tree.
        var deduped = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawPath, data) in files)
            deduped[rawPath.Replace('\\', '/').TrimStart('/')] = data;

        // Group files by extension -> directory -> name for canonical VPK directory layout.
        var grouped = new Dictionary<string, Dictionary<string, List<(string Name, byte[] Data)>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (norm, data) in deduped)
        {
            int slash = norm.LastIndexOf('/');
            var dir = slash >= 0 ? norm[..slash] : " ";
            var fileName = slash >= 0 ? norm[(slash + 1)..] : norm;
            int dot = fileName.LastIndexOf('.');
            var name = dot >= 0 ? fileName[..dot] : fileName;
            var ext = dot >= 0 ? fileName[(dot + 1)..] : " ";

            if (!grouped.TryGetValue(ext, out var byDir))
                grouped[ext] = byDir = new(StringComparer.OrdinalIgnoreCase);
            if (!byDir.TryGetValue(dir, out var list))
                byDir[dir] = list = [];
            list.Add((name, data));
        }

        ushort shardIdx = 0;
        uint shardOffset = 0;
        FileStream? shardStream = null;
        var stagedMoves = new List<(string Tmp, string Dst)>();

        FileStream OpenShard(ushort idx)
        {
            var dst = Path.Combine(outputDir, $"{prefix}_{idx:D3}.vpk");
            var tmp = dst + "." + Guid.NewGuid().ToString("N") + ".tmp";
            stagedMoves.Add((tmp, dst));
            return File.Create(tmp);
        }

        try
        {
            if (files.Count > 0)
                shardStream = OpenShard(shardIdx);

            using var treeMs = new MemoryStream();
            void WriteCString(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                treeMs.Write(bytes);
                treeMs.WriteByte(0);
            }

            Span<byte> entryMeta = stackalloc byte[18];
            foreach (var (ext, byDir) in grouped.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                WriteCString(ext);
                foreach (var (dir, list) in byDir.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    WriteCString(dir);
                    foreach (var (name, data) in list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (shardStream != null && shardOffset > 0 && shardOffset + (uint)data.Length > DefaultShardLimitBytes)
                        {
                            shardStream.Dispose();
                            shardIdx++;
                            shardOffset = 0;
                            shardStream = OpenShard(shardIdx);
                        }

                        uint crc = ComputeCrc32(data);
                        uint offset = shardOffset;
                        if (data.Length > 0 && shardStream != null)
                        {
                            shardStream.Write(data);
                            shardOffset += (uint)data.Length;
                        }

                        WriteCString(name);
                        BinaryPrimitives.WriteUInt32LittleEndian(entryMeta[0..4], crc);
                        BinaryPrimitives.WriteUInt16LittleEndian(entryMeta[4..6], 0); // preloadBytes
                        BinaryPrimitives.WriteUInt16LittleEndian(entryMeta[6..8], shardIdx);
                        BinaryPrimitives.WriteUInt32LittleEndian(entryMeta[8..12], offset);
                        BinaryPrimitives.WriteUInt32LittleEndian(entryMeta[12..16], (uint)data.Length);
                        BinaryPrimitives.WriteUInt16LittleEndian(entryMeta[16..18], 0xFFFF);
                        treeMs.Write(entryMeta);
                    }
                    treeMs.WriteByte(0);
                }
                treeMs.WriteByte(0);
            }
            treeMs.WriteByte(0);

            shardStream?.Dispose();
            shardStream = null;

            var treeBytes = treeMs.ToArray();
            var dirPath = Path.Combine(outputDir, $"{prefix}_dir.vpk");
            var dirTmp = dirPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            stagedMoves.Add((dirTmp, dirPath));
            using (var dirFs = File.Create(dirTmp))
            {
                Span<byte> hdr = stackalloc byte[28];
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], VpkSignature);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 2u);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], (uint)treeBytes.Length);
                hdr[12..28].Clear(); // optional v2 sections left 0
                dirFs.Write(hdr);
                dirFs.Write(treeBytes);
            }

            foreach (var (tmp, dst) in stagedMoves)
                File.Move(tmp, dst, overwrite: true);

            // Remove stale higher-numbered shards left over from an earlier larger overlay.
            int maxValidShard = files.Count > 0 ? shardIdx : -1;
            foreach (var fp in Directory.EnumerateFiles(outputDir, $"{prefix}_*.vpk"))
            {
                var fn = Path.GetFileNameWithoutExtension(fp);
                if (fn.Length == prefix.Length + 4 &&
                    fn.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(fn[(prefix.Length + 1)..], out var idx) &&
                    idx > maxValidShard)
                {
                    try { File.Delete(fp); } catch { }
                }
            }

            return dirPath;
        }
        finally
        {
            shardStream?.Dispose();
            foreach (var (tmp, _) in stagedMoves)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static bool IsCosmeticPath(string fullPath)
    {
        var p = fullPath.ToLowerInvariant();
        return p.StartsWith("items/assets/paintkits/", StringComparison.Ordinal) ||
               p.StartsWith("stickers/", StringComparison.Ordinal) ||
               p.StartsWith("characters/models/", StringComparison.Ordinal) && !p.StartsWith("characters/models/shared/", StringComparison.Ordinal) ||
               p.StartsWith("sounds/vo/agents/", StringComparison.Ordinal) ||
               p.StartsWith("panorama/images/econ/", StringComparison.Ordinal) ||
               p.Contains("weapons/paints/", StringComparison.Ordinal) ||
               p.Contains("keychains/", StringComparison.Ordinal) ||
               p.Contains("patches/", StringComparison.Ordinal);
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static string ReadCString(BinaryReader br)
    {
        using var ms = new MemoryStream(64);
        while (true)
        {
            int b = br.ReadByte();
            if (b == 0) break;
            ms.WriteByte((byte)b);
        }
        return ms.Length == 0 ? "" : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
