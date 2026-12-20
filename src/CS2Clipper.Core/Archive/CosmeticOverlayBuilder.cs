namespace CS2Clipper.Core.Archive;

public sealed record CosmeticOverlayResult(
    string? OverrideDirVpkPath,
    int SlicedFromLiveCount,
    long SlicedFromLiveBytes,
    int FetchedFromCdnCount,
    long FetchedFromCdnBytes,
    List<VpkEntry> UnresolvedEntries);

/// <summary>
/// Hybrid 3+1 Cosmetic Overlay Builder:
/// - Primary (Option 3, 0 bytes downloaded): matches target build cosmetic entries against live CS2's pak01_dir.vpk
///   by normalized path + CRC32, and slices bytes locally from live CS2's pak01_NNN.vpk.
/// - Fallback (Option 1): invokes an optional ~1 MB Steam chunk-range fetcher only for rare entries that are
///   missing or CRC-mismatched in live CS2.
/// - Packs all resolved entries into a compact override VPK (e.g. pak02_dir.vpk + pak02_000.vpk).
/// </summary>
public static class CosmeticOverlayBuilder
{
    public static async Task<CosmeticOverlayResult> BuildAsync(
        VpkDirectory targetBuildVpk,
        VpkDirectory liveCs2Vpk,
        IEnumerable<string> requestedPaths,
        string outputDir,
        string prefix = "pak02",
        Func<VpkEntry, CancellationToken, Task<byte[]?>>? chunkFallbackFetcher = null,
        CancellationToken ct = default)
    {
        var packed = new List<(string FullPath, byte[] Data)>();
        var unresolved = new List<VpkEntry>();
        int liveCount = 0;
        long liveBytes = 0;
        int cdnCount = 0;
        long cdnBytes = 0;

        foreach (var raw in requestedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var norm = raw.Replace('\\', '/').TrimStart('/');
            if (!targetBuildVpk.Entries.TryGetValue(norm, out var targetEntry))
                continue;

            // Option 3: Zero-download local slice when live CS2 has the exact same CRC32.
            if (liveCs2Vpk.Entries.TryGetValue(norm, out var liveEntry) && liveEntry.Crc32 == targetEntry.Crc32)
            {
                try
                {
                    var bytes = VpkArchive.ReadEntryBytes(liveCs2Vpk, liveEntry);
                    if (VpkArchive.ComputeCrc32(bytes) == targetEntry.Crc32)
                    {
                        packed.Add((targetEntry.FullPath, bytes));
                        liveCount++;
                        liveBytes += bytes.Length;
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or EndOfStreamException)
                {
                    // Live VPK changed mid-read; fall through to chunk fallback fetcher.
                }
            }

            // Option 1: ~1 MB Steam depot chunk-range fallback for missing/CRC-mismatched entries.
            if (chunkFallbackFetcher != null)
            {
                var fetched = await chunkFallbackFetcher(targetEntry, ct);
                if (fetched != null && VpkArchive.ComputeCrc32(fetched) == targetEntry.Crc32)
                {
                    packed.Add((targetEntry.FullPath, fetched));
                    cdnCount++;
                    cdnBytes += fetched.Length;
                    continue;
                }
            }

            unresolved.Add(targetEntry);
        }

        string? outDirVpk = packed.Count > 0
            ? VpkArchive.WriteOverrideVpk(outputDir, prefix, packed)
            : null;

        return new CosmeticOverlayResult(outDirVpk, liveCount, liveBytes, cdnCount, cdnBytes, unresolved);
    }

    /// <summary>
    /// Computes how many cosmetic entries in a target build can be reused directly from live CS2 (0 bytes downloaded)
    /// vs how many would need the ~1 MB chunk fallback.
    /// </summary>
    public static (int Total, int ReusableFromLive, long ReusableBytes, int NeedFallback, long FallbackBytes) EstimateCosmeticReuse(
        VpkDirectory targetBuildVpk,
        VpkDirectory liveCs2Vpk)
    {
        int total = 0, reuse = 0, fallback = 0;
        long reuseBytes = 0, fallbackBytes = 0;

        foreach (var entry in targetBuildVpk.Entries.Values)
        {
            if (!VpkArchive.IsCosmeticPath(entry.FullPath))
                continue;
            total++;
            long entrySize = (long)entry.EntryLength + entry.PreloadData.Length;
            if (liveCs2Vpk.Entries.TryGetValue(entry.FullPath, out var live) &&
                live.Crc32 == entry.Crc32 &&
                live.EntryLength == entry.EntryLength &&
                live.PreloadData.Length == entry.PreloadData.Length)
            {
                reuse++;
                reuseBytes += entrySize;
            }
            else
            {
                fallback++;
                fallbackBytes += entrySize;
            }
        }
        return (total, reuse, reuseBytes, fallback, fallbackBytes);
    }
}
