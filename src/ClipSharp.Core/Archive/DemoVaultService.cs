using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using ClipSharp.Core.Data;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Archive;

public sealed record VaultEntry(
    [property: JsonPropertyName("match_id")] string MatchId,
    [property: JsonPropertyName("vault_path")] string VaultPath,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("orig_name")] string OrigName,
    [property: JsonPropertyName("protocol")] int? Protocol,
    [property: JsonPropertyName("map")] string MapName,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("compressed_bytes")] long CompressedBytes,
    [property: JsonPropertyName("played_at_utc")] long? PlayedAtUtc,
    [property: JsonPropertyName("exists")] bool Exists = true);

public sealed record VaultBulkResult(
    [property: JsonPropertyName("vaulted_count")] int VaultedCount,
    [property: JsonPropertyName("skipped_count")] int SkippedCount,
    [property: JsonPropertyName("failed_count")] int FailedCount,
    [property: JsonPropertyName("bytes_before")] long BytesBefore,
    [property: JsonPropertyName("bytes_after")] long BytesAfter,
    [property: JsonPropertyName("errors")] List<string> Errors);

/// <summary>
/// Opt-in lossless .dem.gz vault using BCL GZipStream + SHA-256 verification.
/// Raw demos are removed only after temp archive verification, atomic publish, and DB indexing.
/// Restores verify SHA-256 before moving and never overwrite an existing demo or delete the archive.
/// </summary>
public sealed class DemoVaultService
{
    public const double EstimatedCompressionRatio = 0.72;
    internal const string RestoreTempSuffix = ".dem.tmp";
    private const int BufferBytes = 128 * 1024;

    private readonly MatchLedgerStore _ledger;

    public string ArchiveRoot { get; }
    public string VaultDir { get; }

    /// <summary>Internal test seam invoked on the temp .tmp.dem.gz before decompress verification.</summary>
    internal Action<string>? BeforeVerifyHook { get; set; }

    /// <summary>Internal test seam invoked after final archive publish and before SetVaultInfo commits.</summary>
    internal Action? BeforeSetVaultInfoHook { get; set; }

    internal static string BuildRestoreTempPath(string targetDir) =>
        Path.Combine(targetDir, $".restore_{Guid.NewGuid():N}{RestoreTempSuffix}");

    public DemoVaultService(string? archiveRoot, MatchLedgerStore ledger, string? csgoDir = null)
    {
        var resolved = string.IsNullOrWhiteSpace(archiveRoot)
            ? CasPoolManager.DefaultArchiveRoot(csgoDir)
            : archiveRoot;
        ArchiveRoot = PathSafety.FullPath(resolved);
        VaultDir = Path.Combine(ArchiveRoot, "vault");
        _ledger = ledger;
    }

    public static long EstimateCompressedBytes(long rawBytes) =>
        rawBytes <= 0 ? 0 : (long)Math.Round(rawBytes * EstimatedCompressionRatio);

    public static string SanitizeMatchId(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId))
            throw new ArgumentException("Match ID is required.", nameof(matchId));
        if (!string.Equals(matchId, matchId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Match ID cannot contain leading or trailing whitespace.", nameof(matchId));
        if (matchId.Length > 160)
            throw new ArgumentException("Match ID is too long.", nameof(matchId));
        if (matchId is "." or ".." || matchId.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Unsafe match ID: '{matchId}'.", nameof(matchId));
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in matchId)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or ':' or '"' || Array.IndexOf(invalid, ch) >= 0)
                throw new ArgumentException($"Unsafe character in match ID: '{matchId}'.", nameof(matchId));
        }
        return matchId;
    }

    public async Task<VaultEntry> VaultAsync(string matchId, string demPath, int protocol, CancellationToken ct = default)
    {
        var safeMatchId = SanitizeMatchId(matchId);
        if (string.IsNullOrWhiteSpace(demPath))
            throw new ArgumentException("Demo path is required.", nameof(demPath));
        var fullDemPath = PathSafety.FullPath(demPath);
        if (!File.Exists(fullDemPath))
            throw new FileNotFoundException($"Demo file not found: '{fullDemPath}'.", fullDemPath);

        var origName = Path.GetFileName(fullDemPath);
        if (!MatchLedgerStore.IsSafeVaultOrigName(origName))
            throw new ArgumentException($"Unsafe demo filename for vaulting: '{origName}'.", nameof(demPath));

        var protoSegment = protocol > 0 ? protocol.ToString(CultureInfo.InvariantCulture) : "unknown";
        var protoDir = PathSafety.FullPath(Path.Combine(VaultDir, protoSegment));
        PathSafety.EnsureWithin(VaultDir, protoDir, "a vault protocol folder");
        Directory.CreateDirectory(protoDir);

        var finalPath = PathSafety.FullPath(Path.Combine(protoDir, $"{safeMatchId}.dem.gz"));
        PathSafety.EnsureWithin(protoDir, finalPath, "a vault archive");

        var tmpPath = Path.Combine(protoDir, $"{safeMatchId}.{Guid.NewGuid():N}.tmp.dem.gz");
        var backupPath = Path.Combine(protoDir, $"{safeMatchId}.{Guid.NewGuid():N}.bak.dem.gz");
        var priorRec = _ledger.GetMatch(safeMatchId);
        bool hadRow = priorRec != null;
        string? priorVaultPath = priorRec?.VaultPath;
        string? priorVaultSha = priorRec?.VaultSha256;
        string? priorVaultOrig = priorRec?.VaultOrigName;
        bool hasBackup = false;
        bool movedFinal = false;
        bool dbCommitted = false;
        bool succeeded = false;

        try
        {
            long sourceBytes = 0;
            byte[] sourceHash;
            var buffer = new byte[BufferBytes];

            using (var srcHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var inFs = new FileStream(fullDemPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            using (var outFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            {
                using (var gz = new GZipStream(outFs, CompressionLevel.Optimal, leaveOpen: true))
                {
                    int read;
                    while ((read = await inFs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        srcHash.AppendData(buffer, 0, read);
                        sourceBytes += read;
                        await gz.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                    gz.Flush();
                }
                outFs.Flush(flushToDisk: true);
                sourceHash = srcHash.GetHashAndReset();
            }

            BeforeVerifyHook?.Invoke(tmpPath);

            long verifiedBytes = 0;
            byte[] verifiedHash;
            using (var verHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var inFs = new FileStream(tmpPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            using (var gz = new GZipStream(inFs, CompressionMode.Decompress, leaveOpen: false))
            {
                int read;
                while ((read = await gz.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    verHash.AppendData(buffer, 0, read);
                    verifiedBytes += read;
                }
                verifiedHash = verHash.GetHashAndReset();
            }

            if (verifiedBytes != sourceBytes || !CryptographicOperations.FixedTimeEquals(sourceHash, verifiedHash))
                throw new InvalidDataException($"Vault verification failed for '{safeMatchId}': decompressed stream did not match original demo.");

            ct.ThrowIfCancellationRequested();

            if (File.Exists(finalPath))
            {
                File.Move(finalPath, backupPath, overwrite: false);
                hasBackup = true;
            }

            File.Move(tmpPath, finalPath, overwrite: false);
            movedFinal = true;

            var shaHex = Convert.ToHexString(sourceHash).ToLowerInvariant();
            var compressedBytes = new FileInfo(finalPath).Length;

            if (!hadRow)
            {
                var playedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(fullDemPath)).ToUnixTimeSeconds();
                _ledger.UpsertMatch(new MatchRecord(
                    MatchId: safeMatchId,
                    SteamId64: null,
                    ShareCode: null,
                    Source: "local",
                    PlayedAtUtc: playedAt,
                    MapName: "unknown",
                    NetworkProtocol: protocol > 0 ? protocol : null,
                    Status: "kept",
                    BestScore: 0,
                    BestKills: 0,
                    BestTagsJson: "[]",
                    DemPath: fullDemPath,
                    SummaryJson: null));
            }

            BeforeSetVaultInfoHook?.Invoke();
            _ledger.SetVaultInfo(safeMatchId, finalPath, shaHex, origName);
            dbCommitted = true;

            // Everything that can fail runs before the raw demo is deleted: after that point the
            // vault archive is the only copy left.
            var rec = _ledger.GetMatch(safeMatchId);
            var entry = new VaultEntry(
                MatchId: safeMatchId,
                VaultPath: finalPath,
                Sha256: shaHex,
                OrigName: origName,
                Protocol: rec?.NetworkProtocol ?? (protocol > 0 ? protocol : null),
                MapName: rec?.MapName ?? "unknown",
                Status: rec?.Status ?? "kept",
                CompressedBytes: compressedBytes,
                PlayedAtUtc: rec?.PlayedAtUtc,
                Exists: true);

            // Delete the raw demo only after verification, flush, backup-guarded publish, and DB indexing succeed.
            File.Delete(fullDemPath);
            if (File.Exists(fullDemPath))
                throw new IOException($"Demo file still exists after deletion: '{fullDemPath}'.");

            succeeded = true;
            return entry;
        }
        catch
        {
            // Never roll back once the raw demo is gone: the published archive is the only copy.
            if (movedFinal && !File.Exists(fullDemPath))
                throw;

            if (dbCommitted)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(priorVaultPath) &&
                        !string.IsNullOrWhiteSpace(priorVaultSha) &&
                        !string.IsNullOrWhiteSpace(priorVaultOrig))
                    {
                        _ledger.SetVaultInfo(safeMatchId, priorVaultPath, priorVaultSha, priorVaultOrig);
                    }
                    else
                    {
                        _ledger.ClearVaultInfo(safeMatchId);
                    }
                }
                catch { }
            }

            if (movedFinal)
            {
                if (hasBackup && File.Exists(backupPath))
                {
                    try
                    {
                        File.Move(backupPath, finalPath, overwrite: true);
                        hasBackup = false;
                    }
                    catch { }
                }
                else
                {
                    try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
                }
            }
            else if (hasBackup && File.Exists(backupPath))
            {
                try
                {
                    File.Move(backupPath, finalPath, overwrite: false);
                    hasBackup = false;
                }
                catch { }
            }
            throw;
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            if (succeeded && hasBackup)
            {
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            }
        }
    }

    public async Task<string> RestoreAsync(string matchId, string targetDir, CancellationToken ct = default)
    {
        var safeMatchId = SanitizeMatchId(matchId);
        if (string.IsNullOrWhiteSpace(targetDir))
            throw new ArgumentException("Target directory is required.", nameof(targetDir));

        var rec = _ledger.GetMatch(safeMatchId)
                  ?? throw new KeyNotFoundException($"Match '{safeMatchId}' not found in ledger.");
        if (string.IsNullOrWhiteSpace(rec.VaultPath) || string.IsNullOrWhiteSpace(rec.VaultSha256) || string.IsNullOrWhiteSpace(rec.VaultOrigName))
            throw new InvalidOperationException($"Match '{safeMatchId}' is not vaulted.");
        if (!MatchLedgerStore.IsSafeVaultOrigName(rec.VaultOrigName))
            throw new InvalidOperationException($"Unsafe vaulted demo filename: '{rec.VaultOrigName}'.");
        if (!MatchLedgerStore.IsValidSha256Hex(rec.VaultSha256.Trim()))
            throw new InvalidOperationException($"Invalid stored SHA-256 for vaulted match '{safeMatchId}'.");

        var fullVaultPath = PathSafety.FullPath(rec.VaultPath);
        PathSafety.EnsureWithin(VaultDir, fullVaultPath, "a vaulted demo archive");
        if (!File.Exists(fullVaultPath))
            throw new FileNotFoundException($"Vault archive missing: '{fullVaultPath}'.", fullVaultPath);

        var fullTargetDir = PathSafety.FullPath(targetDir);
        Directory.CreateDirectory(fullTargetDir);
        var finalPath = PathSafety.FullPath(Path.Combine(fullTargetDir, rec.VaultOrigName));
        PathSafety.EnsureWithin(fullTargetDir, finalPath, "a restored demo");

        if (File.Exists(finalPath))
            throw new IOException($"Refusing to overwrite existing demo: '{finalPath}'.");

        var expectedHash = Convert.FromHexString(rec.VaultSha256.Trim());
        var tmpPath = BuildRestoreTempPath(fullTargetDir);

        try
        {
            var buffer = new byte[BufferBytes];
            byte[] actualHash;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var outFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            {
                using (var inFs = new FileStream(fullVaultPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
                using (var gz = new GZipStream(inFs, CompressionMode.Decompress, leaveOpen: false))
                {
                    int read;
                    while ((read = await gz.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await outFs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                outFs.Flush(flushToDisk: true);
                actualHash = hash.GetHashAndReset();
            }

            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                throw new InvalidDataException($"Vault SHA-256 verification failed for '{safeMatchId}'. Archive preserved.");

            ct.ThrowIfCancellationRequested();

            if (File.Exists(finalPath))
                throw new IOException($"Refusing to overwrite existing demo: '{finalPath}'.");

            File.Move(tmpPath, finalPath, overwrite: false);
            return finalPath;
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    public List<VaultEntry> ListVaultEntries(int limit = 500)
    {
        var list = new List<VaultEntry>();
        foreach (var rec in _ledger.ListVaultedMatches(limit))
        {
            if (string.IsNullOrWhiteSpace(rec.VaultPath)) continue;
            bool exists = false;
            long size = 0;
            try
            {
                var full = PathSafety.FullPath(rec.VaultPath);
                if (PathSafety.IsWithin(VaultDir, full) && File.Exists(full))
                {
                    exists = true;
                    size = new FileInfo(full).Length;
                }
            }
            catch { }

            list.Add(new VaultEntry(
                MatchId: rec.MatchId,
                VaultPath: rec.VaultPath,
                Sha256: rec.VaultSha256 ?? "",
                OrigName: rec.VaultOrigName ?? "",
                Protocol: rec.NetworkProtocol,
                MapName: rec.MapName,
                Status: rec.Status,
                CompressedBytes: size,
                PlayedAtUtc: rec.PlayedAtUtc,
                Exists: exists));
        }
        return list;
    }
}
