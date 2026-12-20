using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Win32;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace CS2Clipper.Core.Demos;

public sealed record TriageOutcome(string MatchId, bool Kept, string Reason, string? FinalDemPath, ValueGateResult Gate);

public sealed class DemoTriageService
{
    private readonly DemoAnalyzer _analyzer;
    private readonly MatchLedgerStore _ledger;
    private readonly string _archiveDemosRoot;

    public DemoTriageService(DemoAnalyzer analyzer, MatchLedgerStore ledger, string archiveRoot)
    {
        _analyzer = analyzer;
        _ledger = ledger;
        _archiveDemosRoot = Path.Combine(archiveRoot, "demos");
    }

    public static bool HasValidDemoHeader(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = File.OpenRead(path);
            Span<byte> hdr = stackalloc byte[7];
            return fs.Read(hdr) == 7 && hdr.SequenceEqual("PBDEMS2"u8);
        }
        catch { return false; }
    }

    public static async Task DecompressBzip2Async(string bz2Path, string destDemPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destDemPath)!);
        await using var src = File.OpenRead(bz2Path);
        await using var bz = new BZip2Stream(src, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: false);
        await using var dst = File.Create(destDemPath);
        await bz.CopyToAsync(dst, 128 * 1024, ct);
    }

    public static async Task<List<string>> ExtractDemoIfCompressedAsync(
        string inputPath,
        string? extractedDir = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            throw new FileNotFoundException($"Demo file not found: {inputPath}");

        var lower = inputPath.ToLowerInvariant();
        if (lower.EndsWith(".dem"))
        {
            if (!HasValidDemoHeader(inputPath))
                throw new InvalidDataException($"'{Path.GetFileName(inputPath)}' does not have a valid CS2 Source 2 (PBDEMS2) header.");
            return [Path.GetFullPath(inputPath)];
        }

        var outRoot = extractedDir ?? Path.Combine(SteamEnvironment.GetAppDataDir(), "extracted_demos");
        Directory.CreateDirectory(outRoot);

        static string SafeStem(string name) =>
            Regex.Replace(Path.GetFileName(name), @"[^A-Za-z0-9_\-]+", "_").Trim('_');

        var fi = new FileInfo(inputPath);
        var tag = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))).ToLowerInvariant()[..8];

        static async Task StreamExtractValidatedAsync(Func<Stream> openStream, string finalPath, CancellationToken token)
        {
            var tmp = finalPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var src = openStream())
                await using (var dst = File.Create(tmp))
                {
                    await src.CopyToAsync(dst, 128 * 1024, token);
                }
                if (!HasValidDemoHeader(tmp))
                    throw new InvalidDataException("Archive does not contain a valid CS2 Source 2 (.dem) replay.");
                File.Move(tmp, finalPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        if (lower.EndsWith(".dem.bz2") || lower.EndsWith(".bz2"))
        {
            var stem = SafeStem(lower.EndsWith(".dem.bz2") ? fi.Name[..^8] : Path.GetFileNameWithoutExtension(fi.Name));
            var outPath = Path.Combine(outRoot, $"{stem}_{tag}.dem");
            if (!HasValidDemoHeader(outPath))
            {
                await StreamExtractValidatedAsync(() =>
                {
                    var fs = File.OpenRead(inputPath);
                    return new BZip2Stream(fs, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: false);
                }, outPath, ct);
            }
            return [outPath];
        }

        if (lower.EndsWith(".dem.gz") || lower.EndsWith(".gz"))
        {
            var stem = SafeStem(lower.EndsWith(".dem.gz") ? fi.Name[..^7] : Path.GetFileNameWithoutExtension(fi.Name));
            var outPath = Path.Combine(outRoot, $"{stem}_{tag}.dem");
            if (!HasValidDemoHeader(outPath))
            {
                await StreamExtractValidatedAsync(() =>
                {
                    var fs = File.OpenRead(inputPath);
                    return new GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
                }, outPath, ct);
            }
            return [outPath];
        }

        if (lower.EndsWith(".zip"))
        {
            var extracted = new List<string>();
            using var zip = ZipFile.OpenRead(inputPath);
            foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".dem", StringComparison.OrdinalIgnoreCase)))
            {
                var stem = SafeStem(Path.GetFileNameWithoutExtension(entry.Name));
                var outPath = Path.Combine(outRoot, $"{stem}_{tag}.dem");
                if (!HasValidDemoHeader(outPath))
                    await StreamExtractValidatedAsync(() => entry.Open(), outPath, ct);
                extracted.Add(outPath);
            }
            if (extracted.Count == 0)
                throw new InvalidDataException($"No .dem files found inside '{fi.Name}'.");
            return extracted;
        }

        throw new NotSupportedException($"Unsupported demo file format: '{fi.Name}' (use .dem, .dem.gz, .dem.bz2, or .zip).");
    }

    internal static string GetFinalDemoPath(string destDir, string matchId, string? demoFileName) =>
        Path.Combine(destDir, demoFileName ?? $"{matchId}.dem");

    public async Task<TriageOutcome> TriageAsync(
        string matchId,
        string? shareCode,
        string source,
        long? playedAtUtc,
        string tempDemPath,
        IReadOnlyCollection<ulong>? targetSteamIds,
        ValueGatePolicy policy,
        bool includeWarmup = false,
        string? demoFileName = null,
        CancellationToken ct = default)
    {
        var parsed = await _analyzer.ParseAsync(tempDemPath, includeWarmup, ct);
        // Evaluate ALL 1K+ rounds so the Value Gate can inspect 2K specials and 1v2+ clutches.
        var candidates = DemoAnalyzer.ExtractHighlights(parsed, targetSteamIds, minKills: 1);
        var gate = policy.Evaluate(candidates);
        var effectivePlayedAtUtc = playedAtUtc ?? parsed.MtimeUnix;

        // Always persist Tier 1 + Tier 2 coaching telemetry before discarding zero-highlight demos
        // so the Coach tab retains full match history even when the .dem file is deleted.
        if (parsed.PlayerStats is { Count: > 0 })
        {
            try
            {
                foreach (var s in parsed.PlayerStats)
                {
                    s.MatchId = matchId;
                    s.PlayedAtUtc = effectivePlayedAtUtc;
                }
                _ledger.UpsertPlayerMatchStats(parsed.PlayerStats);
            }
            catch (Exception ex)
            {
                Diagnostics.AppLog.Warn($"Coaching stats save skipped during triage for {matchId}: {ex.Message}");
            }
        }

        var summaryJson = JsonSerializer.Serialize(new TriageSummaryDto(
            matchId,
            parsed.MapName,
            parsed.NetworkProtocol,
            parsed.Rounds.Count,
            gate.BestScore,
            gate.BestKills,
            gate.Reason), CoreJsonContext.Default.TriageSummaryDto);

        var ownerSid = targetSteamIds?.FirstOrDefault();
        string? finalPath = null;
        string status;

        if (gate.Keep)
        {
            var protoDir = parsed.NetworkProtocol?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            var destDir = Path.Combine(_archiveDemosRoot, protoDir);
            Directory.CreateDirectory(destDir);
            finalPath = GetFinalDemoPath(destDir, matchId, demoFileName);
            if (!string.Equals(Path.GetFullPath(tempDemPath), Path.GetFullPath(finalPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Move(tempDemPath, finalPath, overwrite: true);
            }
            status = "kept";
        }
        else
        {
            // Only the freshly downloaded staging copy may be discarded. A demo that already lives
            // in the archive (imported replay, dropped demo, earlier keep) is never deleted here.
            if (!Win32.PathSafety.IsWithin(_archiveDemosRoot, Path.GetFullPath(tempDemPath)))
            {
                try { File.Delete(tempDemPath); } catch { }
            }
            status = "discarded";
        }

        _ledger.UpsertMatch(new MatchRecord(
            MatchId: matchId,
            SteamId64: ownerSid,
            ShareCode: shareCode,
            Source: source,
            PlayedAtUtc: playedAtUtc ?? parsed.MtimeUnix,
            MapName: parsed.MapName,
            NetworkProtocol: parsed.NetworkProtocol,
            Status: status,
            BestScore: gate.BestScore,
            BestKills: gate.BestKills,
            BestTagsJson: JsonSerializer.Serialize(gate.BestTags, CoreJsonContext.Default.ListString),
            DemPath: finalPath,
            SummaryJson: summaryJson));

        return new TriageOutcome(matchId, gate.Keep, gate.Reason, finalPath, gate);
    }
}
