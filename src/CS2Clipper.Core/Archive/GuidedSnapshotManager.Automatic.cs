using System.Globalization;
using System.Text;
using CS2Clipper.Core.Diagnostics;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

public sealed partial class GuidedSnapshotManager
{
    private IDepotDeltaBackend? _deltaBackend;
    private Func<string?, bool> _steamStableProbe = DefaultSteamStableProbe;
    private Func<string?, string?> _liveFallbackRootProvider = DefaultLiveFallbackRootProvider;
    private TaskCompletionSource<bool>? _autoConfirmation;
    private bool _automaticMode;
    private DeltaAcquisitionPlan? _autoPlan;
    private string? _autoQr;
    private long? _autoDownloadedBytes;

    public GuidedSnapshotManager(
        CasPoolManager pool,
        IDepotDeltaBackend deltaBackend,
        Func<string?, bool>? steamStableProbe = null,
        Func<string?, string?>? liveFallbackRootProvider = null) : this(pool)
    {
        _deltaBackend = deltaBackend ?? throw new ArgumentNullException(nameof(deltaBackend));
        if (steamStableProbe != null) _steamStableProbe = steamStableProbe;
        if (liveFallbackRootProvider != null) _liveFallbackRootProvider = liveFallbackRootProvider;
    }

    /// <summary>Starts nearest-pack automatic acquisition. File data waits for ConfirmAutomatic.</summary>
    public void StartAutomatic(string branchName, int targetProtocol, string? csgoDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            throw new ArgumentException("A Steam branch name is required.", nameof(branchName));
        if (targetProtocol <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetProtocol));

        CancellationToken ct;
        lock (_gate)
        {
            if (_status.Running || _workerTask is { IsCompleted: false })
                throw new InvalidOperationException("A snapshot acquisition is already running.");
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
            _skipRequested = false;
            ResetAutomaticStateLocked();
            _automaticMode = true;
            _autoConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _status = new GuidedSnapshotStatus(true, "planning", branchName, targetProtocol, 2,
                "Finding the nearest reusable Legacy Pack...", null) { Mode = "automatic" };
            var worker = Task.Run(() => RunAutomaticAsync(branchName, targetProtocol, csgoDirOverride, ct));
            _workerTask = worker;
        }
    }

    public void ConfirmAutomatic()
    {
        TaskCompletionSource<bool> confirmation;
        lock (_gate)
        {
            if (!_automaticMode || !_status.Running || !_status.AwaitingConfirmation || _autoConfirmation == null)
                throw new InvalidOperationException("Automatic acquisition is not waiting for download confirmation.");
            confirmation = _autoConfirmation;
        }
        if (!confirmation.TrySetResult(true))
            throw new InvalidOperationException("Automatic acquisition confirmation was already completed.");
    }

    private void ResetAutomaticStateLocked()
    {
        _automaticMode = false;
        _autoConfirmation = null;
        _autoPlan = null;
        _autoQr = null;
        _autoDownloadedBytes = null;
    }

    private async Task RunAutomaticAsync(string branchName, int targetProtocol, string? csgoDirOverride, CancellationToken ct)
    {
        var operationName = $"auto_{PathSafety.SanitizeComponent(branchName, "branch", 48)}_{Guid.NewGuid():N}";
        var operationDir = Path.Combine(_pool.StagingDir, operationName);
        var manifestDir = Path.Combine(operationDir, "manifests");
        var payloadDir = Path.Combine(operationDir, "payload");
        var sharedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var phase = "planning";
        var pct = 2;

        void Report(DepotBackendProgress update)
        {
            if (update.QrAscii != null)
                lock (_gate) _autoQr = update.QrAscii;
            if (update.Message.StartsWith("Success!", StringComparison.OrdinalIgnoreCase))
                lock (_gate) _autoQr = null;
            SetAutomaticStatus(true, phase, update.Percent.HasValue && phase == "fetching_manifests"
                ? Math.Clamp(3 + update.Percent.Value / 10, 3, 13)
                : pct, update.Message);
        }
        var progress = new InlineProgress<DepotBackendProgress>(Report);

        string finalPhase = "error";
        int finalPct = 0;
        string finalMessage = "";
        string? finalError = null;
        bool finalCanFallback = false;

        try
        {
            _pool.EnsureDirectories();
            ThrowIfSteamNotIdle(csgoDirOverride);
            var snapshotFolder = $"branch_{branchName}";
            if (_pool.HasCompleteSnapshot(targetProtocol, snapshotFolder))
            {
                finalPhase = "done";
                finalPct = 100;
                finalMessage = $"CS2 {branchName} is already archived and verified.";
                return;
            }

            var baseCandidate = SelectNearestBase(targetProtocol);
            phase = "fetching_manifests";
            pct = 5;
            SetAutomaticStatus(true, phase, pct, baseCandidate.HasValue
                ? $"Nearest base: {baseCandidate.Value.Build.Id} (protocol {baseCandidate.Value.Build.Protocol}). Fetching pinned target manifests..."
                : "No reusable Legacy Pack was found. Fetching pinned target manifests for an honest full-build fallback...");

            var backend = _deltaBackend ??= new DepotDownloaderBackend();
            var manifests = await backend.FetchManifestsAsync(branchName, manifestDir, progress, ct).ConfigureAwait(false);

            phase = "comparing";
            pct = 15;
            SetAutomaticStatus(true, phase, pct, "Comparing the target manifest with local build sources; every reused file is hashed before staging...");
            string? fallbackRoot = null;
            try { fallbackRoot = _liveFallbackRootProvider(csgoDirOverride); }
            catch (Exception ex) { AppLog.Warn($"Live CS2 reuse fallback skipped: {ex.Message}"); }
            if (fallbackRoot != null)
                ThrowIfSteamNotIdle(csgoDirOverride);
            var plan = DeltaAcquisitionPlanner.CreatePlan(
                manifests, branchName, targetProtocol,
                baseCandidate?.Build, baseCandidate?.Root, progress, ct,
                fallbackRoot: fallbackRoot);
            lock (_gate) _autoPlan = plan;

            phase = "awaiting_confirmation";
            pct = 20;
            var localReuse = DescribeLocalReuse(plan);
            var confirmationMessage = localReuse.Length > 0
                ? $"Ready to reuse {localReuse}. Changed/missing file data: {FormatBytes(plan.ChangedDataBytes)}; actual chunk download may be smaller. Additional disk: {FormatBytes(plan.AdditionalDiskBytes)}."
                : plan.BasePackId != null
                    ? $"No exact local matches were reused from {plan.BasePackId}. Full target file data: {FormatBytes(plan.ChangedDataBytes)}. Confirm only if you want this full download."
                    : $"No reusable base is available. Full target file data: {FormatBytes(plan.ChangedDataBytes)}. Confirm only if you want this full download.";
            SetAutomaticStatus(true, phase, pct, confirmationMessage, awaitingConfirmation: true);

            Task confirmation;
            lock (_gate) confirmation = _autoConfirmation?.Task
                ?? throw new InvalidOperationException("Automatic confirmation state was lost.");
            await confirmation.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ThrowIfSteamNotIdle(csgoDirOverride);
            if (_pool.HasCompleteSnapshot(targetProtocol, snapshotFolder))
            {
                finalPhase = "done";
                finalPct = 100;
                finalMessage = $"CS2 {branchName} is already archived and verified.";
                return;
            }
            var (_, _, freeBytes, totalBytes) = _pool.GetDiskUsageSummary();
            var requiredBytes = plan.AdditionalDiskBytes + 256L * 1024 * 1024;
            if (totalBytes > 0 && freeBytes < requiredBytes)
                throw new InvalidOperationException($"Not enough free disk space for {branchName}: need ~{FormatBytes(requiredBytes)}, only {FormatBytes(freeBytes)} free.");
            lock (_gate) _autoQr = null;

            phase = "preparing";
            pct = 25;
            SetAutomaticStatus(true, phase, pct, "Preparing isolated staging. Safe archived matches are hardlinked; live fallback and changed files are independent copies...");
            Directory.CreateDirectory(payloadDir);
            PreparePayload(plan, payloadDir, sharedLinks, progress, ct);
            CopyBaseMetadata(plan.BaseRoot, payloadDir);
            CopyTargetBinaryMetadata(manifestDir, payloadDir);
            var fileListPath = Path.Combine(operationDir, "files.txt");
            await File.WriteAllLinesAsync(
                fileListPath,
                plan.Files.Select(f => f.ManifestFile.RelativePath),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                ct).ConfigureAwait(false);

            phase = "downloading";
            pct = 40;
            SetAutomaticStatus(true, phase, pct, $"Downloading only missing/changed chunks for the pinned {branchName} manifests...");
            var result = await backend.DownloadAsync(manifests, branchName, payloadDir, fileListPath, progress, ct).ConfigureAwait(false);
            lock (_gate) _autoDownloadedBytes = result.CompressedBytesDownloaded;

            phase = "verifying";
            pct = 85;
            SetAutomaticStatus(true, phase, pct, "Verifying every target file hash and the actual CS2 protocol before publishing...");
            VerifyPayload(plan, payloadDir, progress, ct);
            CopyTargetTextMetadata(manifestDir, payloadDir);
            WriteAcquisitionMetadata(plan, payloadDir, result.CompressedBytesDownloaded);
            VerifyNoUnexpectedPayloadFiles(plan, payloadDir);
            ThrowIfSteamNotIdle(csgoDirOverride);

            var markerLines = new List<string>
            {
                "acquisition_mode=automatic_delta",
                $"branch_name={branchName}",
                $"base_pack_id={plan.BasePackId ?? ""}",
                $"base_protocol={plan.BaseProtocol?.ToString(CultureInfo.InvariantCulture) ?? ""}",
                $"reused_bytes={plan.ReusedBytes.ToString(CultureInfo.InvariantCulture)}",
                $"fallback_reused_bytes={plan.FallbackReusedBytes.ToString(CultureInfo.InvariantCulture)}",
                $"hardlink_bytes={plan.HardlinkBytes.ToString(CultureInfo.InvariantCulture)}",
                $"changed_data_bytes={plan.ChangedDataBytes.ToString(CultureInfo.InvariantCulture)}",
                $"downloaded_compressed_bytes_final_pass={result.CompressedBytesDownloaded?.ToString(CultureInfo.InvariantCulture) ?? ""}",
                "delta_metadata=true",
            };
            var created = _pool.PublishDeltaSnapshot(payloadDir, snapshotFolder, targetProtocol, markerLines);
            var downloaded = result.CompressedBytesDownloaded.HasValue
                ? $" Final downloader pass reported {FormatBytes(result.CompressedBytesDownloaded.Value)} of compressed chunk data."
                : "";
            var doneLocalReuse = DescribeLocalReuse(plan);
            var doneReuseText = doneLocalReuse.Length > 0
                ? doneLocalReuse
                : $"{FormatBytes(0)} from {plan.BasePackId ?? "no base"}";
            finalPhase = "done";
            finalPct = 100;
            finalMessage = $"CS2 {branchName} is ready. Reused {doneReuseText}.{downloaded} {(created ? "Snapshot published." : "Existing snapshot verified.")}";
        }
        catch (OperationCanceledException)
        {
            finalPhase = "cancelled";
            finalPct = 0;
            finalMessage = "Automatic acquisition cancelled. The base pack was not modified.";
        }
        catch (DepotAccessException ex)
        {
            finalPhase = "error";
            finalPct = 0;
            finalMessage = $"{ex.Message} Retry automatic acquisition to scan a different account, or use the guided Steam snapshot flow.";
            finalError = ex.Message;
            finalCanFallback = true;
        }
        catch (DepotAuthenticationException ex)
        {
            finalPhase = "error";
            finalPct = 0;
            finalMessage = $"{ex.Message} You can use the guided Steam snapshot flow instead.";
            finalError = ex.Message;
            finalCanFallback = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Automatic CS2 delta acquisition failed for {branchName}: {ex}");
            finalPhase = "error";
            finalPct = 0;
            finalMessage = ex.Message;
            finalError = ex.Message;
        }
        finally
        {
            TryCleanupOperation(operationDir, sharedLinks);
            SetAutomaticStatus(false, finalPhase, finalPct, finalMessage, finalError, canFallbackGuided: finalCanFallback);
        }
    }

    private static string? DefaultLiveFallbackRootProvider(string? csgoDirOverride)
    {
        try
        {
            var steamPath = SteamEnvironment.FindSteamPath();
            var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, csgoDirOverride);
            if (string.IsNullOrWhiteSpace(liveCsgo)) return null;
            var root = PathSafety.FullPath(Path.Combine(liveCsgo, "..", ".."));
            var resolved = PathSafety.ResolveCs2CsgoDir(root);
            return resolved != null && PathSafety.IsWithin(root, resolved) ? root : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Live CS2 reuse fallback unavailable: {ex.Message}");
            return null;
        }
    }

    private static bool DefaultSteamStableProbe(string? csgoDirOverride)
    {
        try
        {
            var steamPath = SteamEnvironment.FindSteamPath();
            var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, csgoDirOverride);
            // With no discoverable live installation there are no live hardlinks for Steam to
            // mutate. If one exists, unknown/locked/updating state must fail closed.
            if (string.IsNullOrEmpty(liveCsgo)) return true;
            var state = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
            return state.IsKnown && !state.Updating && state.StateFlags == 4;
        }
        catch { return false; }
    }

    private void ThrowIfSteamNotIdle(string? csgoDirOverride)
    {
        if (_steamStableProbe(csgoDirOverride)) return;
        throw new InvalidOperationException(
            "Steam is updating CS2 or its app manifest state is unknown. Wait until Steam is idle and the manifest is readable, then retry automatic acquisition; no staged files were published.");
    }

    private static void EnsureNoReparsePath(string archiveRoot, string candidate)
    {
        var root = PathSafety.FullPath(archiveRoot);
        var current = PathSafety.FullPath(candidate);
        PathSafety.EnsureWithin(root, current, "a delta base directory", includeRoot: true);
        while (true)
        {
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Delta base directory '{current}' is a reparse point.");
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) break;
            current = Directory.GetParent(current)?.FullName
                ?? throw new InvalidDataException("Delta base directory escaped the archive root.");
            PathSafety.EnsureWithin(root, current, "a delta base parent directory", includeRoot: true);
        }
    }

    private (CasPoolManager.ArchivedBuildInfo Build, string Root)? SelectNearestBase(int targetProtocol)
    {
        foreach (var candidate in DeltaAcquisitionPlanner.RankBaseCandidates(
                     _pool.DiscoverArchivedBuilds(includeIncompleteSnapshots: true), targetProtocol))
        {
            try
            {
                var root = PathSafety.FullPath(Path.Combine(candidate.CsgoDir, "..", ".."));
                EnsureNoReparsePath(_pool.ArchiveRoot, root);
                _pool.ValidateSameNtfsVolume(candidate.CsgoDir);
                return (candidate, root);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Skipping delta base {candidate.Id}: {ex.Message}");
            }
        }
        return null;
    }

    private void PreparePayload(
        DeltaAcquisitionPlan plan,
        string payloadDir,
        HashSet<string> sharedLinks,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        var index = 0;
        foreach (var file in plan.Files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = file.ManifestFile.RelativePath;
            var destination = PathSafety.FullPath(Path.Combine(payloadDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            PathSafety.EnsureWithin(payloadDir, destination, "a delta payload file");
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new InvalidDataException($"Delta destination '{relative}' already exists before downloader start; refusing to replace it.");
            switch (file.ReuseKind)
            {
                case DeltaReuseKind.Hardlink:
                    if (file.BaseSourcePath == null) throw new InvalidDataException($"Hardlink source missing for '{relative}'.");
                    _pool.LinkIntoTree(payloadDir, relative, file.BaseSourcePath);
                    sharedLinks.Add(destination);
                    break;
                case DeltaReuseKind.Copy:
                    if (file.BaseSourcePath == null) throw new InvalidDataException($"Copy source missing for '{relative}'.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(file.BaseSourcePath, destination, overwrite: false);
                    SafeConfigGuard.ClearReadOnly(destination);
                    break;
                case DeltaReuseKind.Download:
                    break;
                default:
                    throw new InvalidDataException($"Unknown delta reuse kind for '{relative}'.");
            }

            index++;
            if (index % 32 == 0)
                progress.Report(new DepotBackendProgress($"Prepared {index}/{plan.Files.Count} target files in isolated staging..."));
        }
    }

    private static void CopyBaseMetadata(string? baseRoot, string payloadDir)
    {
        if (string.IsNullOrWhiteSpace(baseRoot) || !HasDeltaMetadata(baseRoot)) return;
        var source = Path.Combine(baseRoot, ".DepotDownloader");
        CopyExpectedMetadata(source, Path.Combine(payloadDir, ".DepotDownloader"), includeConfig: true, overwrite: false);
    }

    private static void CopyTargetBinaryMetadata(string manifestDir, string payloadDir)
    {
        var source = Path.Combine(manifestDir, ".DepotDownloader");
        // Never copy the manifest-only depot.config: its IDs are deliberately invalid. Base
        // IDs must remain intact so DepotDownloader can perform previous-manifest chunk reuse.
        CopyExpectedMetadata(source, Path.Combine(payloadDir, ".DepotDownloader"), includeConfig: false, overwrite: true);
    }

    private static void CopyExpectedMetadata(string sourceDir, string destinationDir, bool includeConfig, bool overwrite)
    {
        if (!Directory.Exists(sourceDir)) return;
        Directory.CreateDirectory(destinationDir);
        foreach (var source in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(source);
            var expected = includeConfig && name.Equals("depot.config", StringComparison.OrdinalIgnoreCase) ||
                           name.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase) ||
                           name.EndsWith(".manifest.sha", StringComparison.OrdinalIgnoreCase) ||
                           name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
                           name.EndsWith(".bin.sha", StringComparison.OrdinalIgnoreCase);
            if (!expected) continue;
            var destination = Path.Combine(destinationDir, name);
            File.Copy(source, destination, overwrite);
            SafeConfigGuard.ClearReadOnly(destination);
        }
    }

    private static bool HasDeltaMetadata(string baseRoot)
    {
        try
        {
            var marker = Path.Combine(baseRoot, "snapshot.complete");
            return File.Exists(marker) && File.ReadLines(marker)
                .Any(line => line.Equals("delta_metadata=true", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private static void CopyTargetTextMetadata(string manifestDir, string payloadDir)
    {
        if (!Directory.Exists(manifestDir)) return;
        var destinationDir = Path.Combine(payloadDir, ".cs2clipper", "manifests");
        Directory.CreateDirectory(destinationDir);
        foreach (var source in Directory.EnumerateFiles(manifestDir, "manifest_*.txt", SearchOption.TopDirectoryOnly))
        {
            var destination = Path.Combine(destinationDir, Path.GetFileName(source));
            File.Copy(source, destination, overwrite: true);
            SafeConfigGuard.ClearReadOnly(destination);
        }
    }

    private static void WriteAcquisitionMetadata(DeltaAcquisitionPlan plan, string payloadDir, long? downloadedBytes)
    {
        var directory = Path.Combine(payloadDir, ".cs2clipper");
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, "acquisition.txt"),
        [
            $"branch={SanitizeMetadata(plan.BranchName)}",
            $"target_protocol={plan.TargetProtocol.ToString(CultureInfo.InvariantCulture)}",
            $"base_pack_id={SanitizeMetadata(plan.BasePackId ?? "")}",
            $"base_protocol={plan.BaseProtocol?.ToString(CultureInfo.InvariantCulture) ?? ""}",
            $"reused_bytes={plan.ReusedBytes.ToString(CultureInfo.InvariantCulture)}",
            $"fallback_reused_bytes={plan.FallbackReusedBytes.ToString(CultureInfo.InvariantCulture)}",
            $"hardlink_bytes={plan.HardlinkBytes.ToString(CultureInfo.InvariantCulture)}",
            $"changed_data_bytes={plan.ChangedDataBytes.ToString(CultureInfo.InvariantCulture)}",
            $"additional_disk_bytes={plan.AdditionalDiskBytes.ToString(CultureInfo.InvariantCulture)}",
            $"downloaded_compressed_bytes_final_pass={downloadedBytes?.ToString(CultureInfo.InvariantCulture) ?? ""}",
            $"completed_utc={DateTime.UtcNow:O}",
        ]);
    }

    private static string SanitizeMetadata(string value) => (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static void VerifyPayload(
        DeltaAcquisitionPlan plan,
        string payloadDir,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        foreach (var _ in EnumerateFilesWithoutReparsePoints(payloadDir)) { }
        var index = 0;
        foreach (var file in plan.Files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = file.ManifestFile.RelativePath;
            var path = PathSafety.FullPath(Path.Combine(payloadDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            PathSafety.EnsureWithin(payloadDir, path, "a verified delta payload file");
            if (!File.Exists(path)) throw new InvalidDataException($"Target file '{relative}' was not downloaded.");
            var info = new FileInfo(path);
            if (info.Length != file.ManifestFile.Size)
                throw new InvalidDataException($"Target file '{relative}' has length {info.Length}, expected {file.ManifestFile.Size}.");
            var actual = DeltaAcquisitionPlanner.ComputeSha1(path);
            if (!actual.Equals(file.ManifestFile.Sha1Hex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Target file '{relative}' failed SHA-1 verification; the snapshot was not published.");
            index++;
            if (index % 128 == 0)
                progress.Report(new DepotBackendProgress($"Verified {index}/{plan.Files.Count} target file hashes..."));
        }

        var csgo = PathSafety.ResolveCs2CsgoDir(payloadDir)
                   ?? throw new InvalidDataException("The downloaded target is not a routable CS2 build.");
        var protocol = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(csgo));
        if (protocol != plan.TargetProtocol)
            throw new InvalidDataException($"Downloaded steam.inf protocol {protocol?.ToString() ?? "unknown"} does not match target {plan.TargetProtocol}; the snapshot was not published.");
    }

    private static void VerifyNoUnexpectedPayloadFiles(DeltaAcquisitionPlan plan, string payloadDir)
    {
        var expected = plan.Files.Select(f => f.ManifestFile.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stagingMetadata = Path.Combine(payloadDir, ".DepotDownloader", "staging");
        if (Directory.Exists(stagingMetadata) && EnumerateFilesWithoutReparsePoints(stagingMetadata).Any())
            throw new InvalidDataException("DepotDownloader left temporary chunk files after completion; refusing to publish.");

        foreach (var path in EnumerateFilesWithoutReparsePoints(payloadDir))
        {
            var relative = Path.GetRelativePath(payloadDir, path).Replace('\\', '/');
            if (expected.Contains(relative) ||
                relative.Equals("snapshot.complete", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(".DepotDownloader/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(".cs2clipper/", StringComparison.OrdinalIgnoreCase))
                continue;
            throw new InvalidDataException($"Unexpected file '{relative}' appeared in the delta payload; refusing to publish.");
        }
    }

    private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string root)
    {
        var pending = new Stack<string>();
        pending.Push(PathSafety.FullPath(root));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Payload directory '{current}' is a reparse point; refusing to traverse it.");
            foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Payload file '{file}' is a reparse point; refusing to publish or follow it.");
                yield return file;
            }
            foreach (var directory in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Payload directory '{directory}' is a reparse point; refusing to traverse it.");
                pending.Push(directory);
            }
        }
    }

    private static void TryCleanupOperation(string operationDir, HashSet<string> sharedLinks)
    {
        try
        {
            if (!Directory.Exists(operationDir)) return;
            if ((File.GetAttributes(operationDir) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(operationDir, recursive: false);
                return;
            }
            CleanupDirectoryContents(operationDir, sharedLinks);
            Directory.Delete(operationDir, recursive: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Automatic-delta staging cleanup was incomplete at {operationDir}: {ex.Message}");
        }
    }

    private static bool IsSharedHardlink(string path, HashSet<string> sharedLinks)
    {
        if (sharedLinks.Contains(PathSafety.FullPath(path))) return true;
        try
        {
            // DepotDownloader may move a link into .DepotDownloader/staging, so also check
            // the inode rather than relying only on its original path. Unknown means fail safe.
            return NativeMethods.GetHardLinkCount(path) > 1;
        }
        catch { return true; }
    }

    private static void CleanupDirectoryContents(string directory, HashSet<string> sharedLinks)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) == 0 && !IsSharedHardlink(path, sharedLinks))
                    SafeConfigGuard.ClearReadOnly(path);
                // Reparse points are deleted as links and never followed. Tracked hardlinks
                // never have their shared read-only attribute changed.
                File.Delete(path);
            }
            catch { }
        }

        foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(child, recursive: false);
                    continue;
                }
                CleanupDirectoryContents(child, sharedLinks);
                Directory.Delete(child, recursive: false);
            }
            catch { }
        }
    }

    private void SetAutomaticStatus(
        bool running,
        string phase,
        int pct,
        string message,
        string? error = null,
        bool awaitingConfirmation = false,
        bool canFallbackGuided = false)
    {
        lock (_gate)
        {
            if (!running) _autoQr = null;
            var plan = _autoPlan;
            _status = new GuidedSnapshotStatus(running, phase, plan?.BranchName ?? _status.BranchName,
                plan?.TargetProtocol ?? _status.TargetProtocol, pct, message, error)
            {
                Mode = "automatic",
                AwaitingConfirmation = awaitingConfirmation,
                BasePackId = plan?.BasePackId,
                BaseProtocol = plan?.BaseProtocol,
                ReusedBytes = plan?.ReusedBytes ?? 0,
                FallbackReusedBytes = plan?.FallbackReusedBytes ?? 0,
                HardlinkBytes = plan?.HardlinkBytes ?? 0,
                ChangedDataBytes = plan?.ChangedDataBytes ?? 0,
                AdditionalDiskBytes = plan?.AdditionalDiskBytes ?? 0,
                DownloadedBytes = _autoDownloadedBytes,
                QrAscii = _autoQr,
                CanFallbackGuided = canFallbackGuided,
            };
        }
    }

    private static string DescribeLocalReuse(DeltaAcquisitionPlan plan)
    {
        var parts = new List<string>(2);
        var baseReusedBytes = Math.Max(0, plan.ReusedBytes - plan.FallbackReusedBytes);
        if (plan.BasePackId != null && baseReusedBytes > 0)
            parts.Add($"{FormatBytes(baseReusedBytes)} from {plan.BasePackId}");
        if (plan.FallbackReusedBytes > 0)
            parts.Add($"{FormatBytes(plan.FallbackReusedBytes)} copied from the current local CS2 installation");
        return string.Join(" + ", parts);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1_000_000_000) return $"{bytes / 1_000_000_000.0:0.00} GB";
        if (bytes >= 1_000_000) return $"{bytes / 1_000_000.0:0.0} MB";
        if (bytes >= 1_000) return $"{bytes / 1_000.0:0.0} kB";
        return $"{bytes} B";
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
