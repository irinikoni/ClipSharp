using System.Globalization;

namespace CS2Clipper.Core.Demos;

/// <summary>
/// Moves or copies demos into the archive's <c>demos/&lt;network protocol&gt;/</c> folder, the single
/// place the app reads demos from. The CS2 <c>.dem.info</c> sidecar travels with its demo.
/// </summary>
public static class ArchiveDemoImporter
{
    /// <summary>
    /// False for the renderer's temporary demo copies (<c>_clip_tmp_*.dem</c>) and any other
    /// underscore-prefixed app-private file in the replays folder.
    /// </summary>
    public static bool IsImportCandidate(string path) =>
        !Path.GetFileName(path).StartsWith('_') &&
        path.EndsWith(".dem", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when nothing else holds the file open (CS2 finished downloading or playing it) and it
    /// carries a complete CS2 demo header.
    /// </summary>
    public static bool IsReady(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            if (fs.Length < 1024) return false;
            Span<byte> hdr = stackalloc byte[7];
            return fs.Read(hdr) == 7 && hdr.SequenceEqual("PBDEMS2"u8);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Imports <paramref name="source"/> and returns its archive path. When the archive already
    /// has an identical-size file of that name the source is treated as a duplicate (deleted when
    /// moving) and the existing archive path is returned.
    /// </summary>
    public static string Import(string source, string demosDir, bool move)
    {
        var src = Path.GetFullPath(source);
        var root = Path.GetFullPath(demosDir);
        if (src.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return src; // already archived

        var proto = DemoAnalyzer.ReadNetworkProtocolFast(src)?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var destDir = Path.Combine(root, proto);
        Directory.CreateDirectory(destDir);

        var name = Path.GetFileNameWithoutExtension(src);
        var dest = Path.Combine(destDir, name + ".dem");
        var srcLen = new FileInfo(src).Length;
        for (int i = 1; File.Exists(dest); i++)
        {
            if (new FileInfo(dest).Length == srcLen)
            {
                if (move) TryDeleteWithSidecar(src);
                return dest;
            }
            dest = Path.Combine(destDir, string.Create(CultureInfo.InvariantCulture, $"{name}_{i}.dem"));
        }

        Transfer(src, dest, move);
        var info = src + ".info";
        if (File.Exists(info))
        {
            try { Transfer(info, dest + ".info", move); }
            catch { /* sidecar is optional */ }
        }
        return dest;
    }

    private static void Transfer(string src, string dest, bool move)
    {
        if (move)
        {
            // Same volume: an instant rename. Cross-volume: copy then delete, done by File.Move.
            File.Move(src, dest, overwrite: false);
            return;
        }
        var tmp = dest + ".importing";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void TryDeleteWithSidecar(string src)
    {
        try { File.Delete(src); } catch { }
        try { if (File.Exists(src + ".info")) File.Delete(src + ".info"); } catch { }
    }
}
