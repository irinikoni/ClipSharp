using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// Owns archived-build projection and mutation, guided/live snapshots, pool garbage
/// collection, and the opt-in lossless demo vault. Mutating operations use the registry's
/// bundle reservations and root-swap gates.
/// </summary>
internal sealed class ArchiveService
{
    private readonly AppServiceRegistry _registry;
    private readonly SettingsService _settings;
    private readonly ScanService _scan;
    private readonly Func<IntPtr> _getHwnd;
    private readonly Func<Func<string?>, string?> _invokeUiString;

    internal ArchiveService(
        AppServiceRegistry registry,
        SettingsService settings,
        ScanService scan,
        Func<IntPtr> getHwnd,
        Func<Func<string?>, string?> invokeUiString)
    {
        _registry = registry;
        _settings = settings;
        _scan = scan;
        _getHwnd = getHwnd;
        _invokeUiString = invokeUiString;
    }

    internal GuidedSnapshotStatus GuidedStatus => _registry.CurrentBundle.Guided.CurrentStatus;

    internal JsonArray ListPacks()
    {
        var svc = _registry.CurrentBundle;
        var settings = _registry.Settings.Current;
        var installed = _registry.Ledger.ListInstalledPacks().ToDictionary(p => p.PackId, StringComparer.OrdinalIgnoreCase);
        var steamPath = SteamEnvironment.FindSteamPath();
        var branches = SteamEnvironment.DetectCs2BetaBranches(steamPath);
        var archived = svc.Pool.DiscoverArchivedBuilds(settings.ExtraArchivedBuilds);
        var arr = new JsonArray();
        foreach (var bp in _registry.Blueprints.LoadAll(svc.Pool.ArchiveRoot))
        {
            installed.TryGetValue(bp.PackId, out var inst);
            var supported = bp.ProtocolMap.Keys
                .Select(k => int.TryParse(k, out var val) ? val : 0)
                .Where(val => val > 0)
                .OrderDescending()
                .ToList();
            var pArr = new JsonArray();
            foreach (var v in supported)
                IpcJson.AddInt(pArr, v);

            var targets = GuidedAcquisitionPlanner.FindCheckpointTargets(
                supported.Concat([bp.AnchorProtocol]).Where(p => p > 0), branches);
            var targetArr = new JsonArray();
            foreach (var target in targets)
            {
                var match = archived.FirstOrDefault(a => a.Protocol == target.Protocol);
                IpcJson.AddObj(targetArr, new JsonObject
                {
                    ["branch_name"] = target.Name,
                    ["protocol"] = target.Protocol,
                    ["installed"] = match != null,
                    ["csgo_dir"] = match?.CsgoDir,
                });
            }

            IpcJson.AddObj(arr, new JsonObject
            {
                ["pack_id"] = bp.PackId,
                ["display_name"] = bp.DisplayName,
                ["era_description"] = bp.EraDescription,
                ["anchor_protocol"] = bp.AnchorProtocol,
                ["has_manifest_ids"] = bp.AnchorManifests.IsPopulated,
                ["installed"] = inst != null,
                ["exclusive_bytes"] = inst?.ExclusiveBytes ?? 0,
                ["estimated_gb_note"] = bp.EstimatedGbNote,
                ["supported_protocols"] = pArr,
                ["guided_targets"] = targetArr,
            });
        }
        return arr;
    }

    internal JsonObject GetUsage()
    {
        var svc = _registry.CurrentBundle;
        var (poolBytes, demosBytes, freeBytes, totalBytes) = svc.Pool.GetDiskUsageSummary();
        return new JsonObject
        {
            ["archive_root"] = svc.Pool.ArchiveRoot,
            ["pool_bytes"] = poolBytes,
            ["demos_bytes"] = demosBytes,
            ["free_drive_bytes"] = freeBytes,
            ["total_drive_bytes"] = totalBytes,
        };
    }

    internal JsonObject RunPoolGc()
    {
        var (deleted, reclaimed) = _registry.WithReservedOperation(svc => svc.Pool.GarbageCollectPool());
        return new JsonObject { ["deleted_files"] = deleted, ["reclaimed_bytes"] = reclaimed };
    }

    internal async Task<JsonNode?> ScanHealthAsync()
    {
        var liveCsgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), _registry.Settings.Current.CsgoDirOverride);
        var report = await _registry.WithReservedOperationAsync(svc =>
            ArchiveHealthService.ScanAsync(svc.Pool.ArchiveRoot, CancellationToken.None, liveCsgoDir: liveCsgo)).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(report, CoreJsonContext.Default.ArchiveHealthReport);
    }

    internal async Task<JsonNode?> RepairHealthAsync()
    {
        var liveCsgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), _registry.Settings.Current.CsgoDirOverride);
        var result = await _registry.WithReservedOperationAsync(svc =>
            ArchiveHealthService.RepairAsync(svc.Pool.ArchiveRoot, CancellationToken.None, liveCsgoDir: liveCsgo)).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(result, CoreJsonContext.Default.ArchiveRepairResult);
    }

    internal JsonNode? MoveArchiveSameVolume(JsonElement args)
    {
        var destination = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("destination", out var d)
            ? d.GetString()?.Trim() ?? ""
            : "";
        var result = _registry.MoveArchiveRoot(destination);
        return JsonSerializer.SerializeToNode(result, CoreJsonContext.Default.ArchiveMoveResult);
    }

    internal JsonObject ListBranches()
    {
        var svc = _registry.CurrentBundle;
        var steamPath = SteamEnvironment.FindSteamPath();
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, _registry.Settings.Current.CsgoDirOverride);
        var livePatch = SteamEnvironment.ReadPatchVersion(liveCsgo);
        var liveProto = SteamEnvironment.PatchVersionToProtocol(livePatch);

        var discovered = SteamEnvironment.DetectCs2BetaBranches(steamPath);
        var archived = svc.Pool.DiscoverArchivedBuilds(_registry.Settings.Current.ExtraArchivedBuilds);

        var brArr = new JsonArray();
        foreach (var b in discovered)
        {
            bool isLive = liveProto.HasValue && liveProto.Value == b.Protocol;
            var match = archived.FirstOrDefault(a => a.Protocol.HasValue && a.Protocol.Value == b.Protocol);
            IpcJson.AddObj(brArr, new JsonObject
            {
                ["branch_name"] = b.Name,
                ["protocol"] = b.Protocol,
                ["date"] = b.Date,
                ["installed"] = isLive || match != null,
                ["is_live"] = isLive,
                ["csgo_dir"] = isLive ? liveCsgo : match?.CsgoDir,
                ["can_delete"] = match?.CanDelete ?? false,
                ["source"] = isLive ? "live" : match?.Source ?? "steam_beta",
            });
        }

        var archArr = new JsonArray();
        foreach (var a in archived)
        {
            IpcJson.AddObj(archArr, new JsonObject
            {
                ["id"] = a.Id,
                ["csgo_dir"] = a.CsgoDir,
                ["patch_version"] = a.PatchVersion,
                ["protocol"] = a.Protocol,
                ["version_date"] = a.VersionDate,
                ["can_delete"] = a.CanDelete,
                ["source"] = a.Source,
            });
        }

        return new JsonObject
        {
            ["live_patch"] = livePatch,
            ["live_protocol"] = liveProto,
            ["branches"] = brArr,
            ["archived_builds"] = archArr,
        };
    }

    internal JsonObject StartGuidedSnapshot(JsonElement args)
    {
        var branchName = args.GetProperty("branch_name").GetString() ?? "";
        int proto = args.TryGetProperty("protocol", out var p) ? p.GetInt32() : 0;
        while (true)
        {
            var svc = _registry.CurrentBundle;
            var started = _registry.StartReservedOperation(svc,
                () => svc.Guided.Start(branchName, proto, _registry.Settings.Current.CsgoDirOverride),
                () => svc.Guided.Completion);
            if (!started) continue;
            return new JsonObject { ["started"] = true };
        }
    }

    internal JsonObject StartAutomaticSnapshot(JsonElement args)
    {
        var branchName = args.GetProperty("branch_name").GetString() ?? "";
        int proto = args.TryGetProperty("protocol", out var p) ? p.GetInt32() : 0;
        while (true)
        {
            var svc = _registry.CurrentBundle;
            var started = _registry.StartReservedOperation(svc,
                () => svc.Guided.StartAutomatic(branchName, proto, _registry.Settings.Current.CsgoDirOverride),
                () => svc.Guided.Completion);
            if (!started) continue;
            return new JsonObject { ["started"] = true, ["mode"] = "automatic" };
        }
    }

    internal JsonObject ConfirmAutomaticSnapshot()
    {
        _registry.CurrentBundle.Guided.ConfirmAutomatic();
        return new JsonObject { ["confirmed"] = true };
    }

    internal JsonObject SkipGuidedSnapshot()
    {
        _registry.ExecuteServiceExclusive(() => _registry.CurrentBundle.Guided.Skip());
        return new JsonObject { ["ok"] = true };
    }

    internal JsonObject CancelGuidedSnapshot()
    {
        var svc = _registry.CurrentBundle;
        svc.Guided.Cancel();
        return new JsonObject { ["cancelled"] = true };
    }

    internal JsonObject SnapshotLiveCs2Now()
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, _registry.Settings.Current.CsgoDirOverride)
                       ?? throw new InvalidOperationException("Live CS2 folder not found.");
        var proto = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(liveCsgo))
                    ?? throw new InvalidOperationException("Could not read CS2 protocol version from steam.inf.");
        var appState = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
        string? customFolder = !string.IsNullOrEmpty(appState.BetaKey) ? $"branch_{appState.BetaKey}" : null;
        while (true)
        {
            var svc = _registry.CurrentBundle;
            bool created = false;
            var started = _registry.StartReservedOperation(svc,
                () => created = svc.Pool.TrySnapshotLiveCs2(liveCsgo, proto, minFreeFraction: 0.05, customFolderName: customFolder),
                () => Task.CompletedTask);
            if (!started) continue;
            return new JsonObject
            {
                ["created"] = created,
                ["protocol"] = proto,
                ["message"] = created
                    ? $"Created 0-byte NTFS hardlink snapshot for protocol {proto}."
                    : $"Snapshot for protocol {proto} already exists, is incomplete, or drive space is below 5%.",
            };
        }
    }

    internal JsonObject AddExtraArchivedBuild()
    {
        var picked = _invokeUiString(() => NativeDialogs.PickFolder(_getHwnd(), null, "Select Archived CS2 Build Folder (game/csgo or root)"));
        if (string.IsNullOrWhiteSpace(picked))
            return new JsonObject { ["added"] = false };

        var resolved = CasPoolManager.ResolveCs2CsgoDir(picked)
                       ?? throw new InvalidOperationException("Selected folder does not contain game/bin/win64/cs2.exe.");
        lock (_registry.SettingsGate)
        {
            var next = _registry.Settings.Current.Clone();
            if (!next.ExtraArchivedBuilds.Contains(resolved, StringComparer.OrdinalIgnoreCase))
            {
                next.ExtraArchivedBuilds.Add(resolved);
                _settings.SaveSettingsLocked(next);
            }
        }
        return new JsonObject { ["added"] = true, ["csgo_dir"] = resolved };
    }

    private void EnsureNotActiveRenderSession(string targetPath)
    {
        var activeCsgo = _registry.RenderSessions.ActiveCsgoDir;
        if (string.IsNullOrEmpty(activeCsgo)) return;
        var normTarget = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(targetPath));
        var normActive = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(activeCsgo));
        var activeRoot = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(Path.Combine(normActive, "..", "..")));
        if (string.Equals(normTarget, normActive, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normTarget, activeRoot, StringComparison.OrdinalIgnoreCase) ||
            PathSafety.IsWithin(normTarget, normActive))
            throw new InvalidOperationException("Close the kept-open CS2 session before deleting this archived build.");
    }

    internal JsonObject RemoveExtraArchivedBuild(JsonElement args)
    {
        var path = args.GetProperty("path").GetString() ?? "";
        bool deleteFiles = args.TryGetProperty("delete_files", out var df) && df.GetBoolean();
        int deleted = 0;
        long reclaimed = 0;

        if (deleteFiles)
        {
            EnsureNotActiveRenderSession(path);
            var liveCsgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), _registry.Settings.Current.CsgoDirOverride);
            (deleted, reclaimed) = _registry.WithReservedOperation(svc => svc.Pool.DeleteArchivedBuildSafe(path, liveCsgo));
        }

        lock (_registry.SettingsGate)
        {
            var next = _registry.Settings.Current.Clone();
            var normPath = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(path));
            next.ExtraArchivedBuilds.RemoveAll(p =>
                string.Equals(Path.TrimEndingDirectorySeparator(PathSafety.FullPath(p)), normPath, StringComparison.OrdinalIgnoreCase));
            _settings.SaveSettingsLocked(next);
        }
        return new JsonObject { ["removed"] = path, ["deleted_files"] = deleted, ["reclaimed_bytes"] = reclaimed };
    }

    internal JsonObject DeleteArchivedBuild(JsonElement args)
    {
        var csgoDir = args.GetProperty("csgo_dir").GetString() ?? "";
        EnsureNotActiveRenderSession(csgoDir);
        var liveCsgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), _registry.Settings.Current.CsgoDirOverride);
        var (deleted, reclaimed) = _registry.WithReservedOperation(svc =>
        {
            var result = svc.Pool.DeleteArchivedBuildSafe(csgoDir, liveCsgo);
            lock (_registry.SettingsGate)
            {
                var next = _registry.Settings.Current.Clone();
                var normDir = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(csgoDir));
                if (next.ExtraArchivedBuilds.RemoveAll(p =>
                        string.Equals(Path.TrimEndingDirectorySeparator(PathSafety.FullPath(p)), normDir, StringComparison.OrdinalIgnoreCase)) > 0)
                    _settings.SaveSettingsLocked(next);
            }
            return result;
        });
        return new JsonObject { ["deleted_files"] = deleted, ["reclaimed_bytes"] = reclaimed };
    }

    internal JsonObject ListVault()
    {
        var svc = _registry.CurrentBundle;
        var entries = svc.Vault.ListVaultEntries(500);
        long totalCompressed = entries.Sum(e => e.CompressedBytes);
        var candidates = FindNonHighlightDemoCandidates(svc, _registry.Settings.Current);
        long bulkBytes = candidates.Sum(c => c.Bytes);

        return new JsonObject
        {
            ["count"] = entries.Count,
            ["total_compressed_bytes"] = totalCompressed,
            ["estimated_ratio"] = DemoVaultService.EstimatedCompressionRatio,
            ["items"] = JsonSerializer.SerializeToNode(entries, CoreJsonContext.Default.ListVaultEntry),
            ["bulk_candidates"] = new JsonObject
            {
                ["count"] = candidates.Count,
                ["bytes"] = bulkBytes,
                ["estimated_vault_bytes"] = DemoVaultService.EstimateCompressedBytes(bulkBytes),
            },
        };
    }

    internal async Task<JsonNode?> VaultDemoAsync(JsonElement args)
    {
        var matchId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("match_id", out var m)
            ? m.GetString()?.Trim() ?? ""
            : "";
        var safeMatchId = DemoVaultService.SanitizeMatchId(matchId);

        var entry = await _registry.WithReservedOperationAsync(async svc =>
        {
            var ledgerMatch = _registry.Ledger.GetMatch(safeMatchId);
            var parsedMatch = _scan.GetParsedMatches()
                .FirstOrDefault(pm => string.Equals(pm.MatchId, safeMatchId, StringComparison.OrdinalIgnoreCase));

            if (parsedMatch == null && ledgerMatch == null)
                throw new KeyNotFoundException($"Match '{safeMatchId}' not found in scan cache or ledger.");
            if (parsedMatch == null && ledgerMatch != null && !string.IsNullOrWhiteSpace(ledgerMatch.VaultPath))
                throw new InvalidOperationException($"Match '{safeMatchId}' is already vaulted.");

            var candidatePath = parsedMatch?.DemoPath ?? ledgerMatch?.DemPath;
            if (string.IsNullOrWhiteSpace(candidatePath))
                throw new FileNotFoundException($"No raw .dem file recorded for match '{safeMatchId}'.");

            var fullDemPath = PathSafety.FullPath(candidatePath);
            if (!fullDemPath.EndsWith(".dem", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only .dem files can be vaulted.");
            PathSafety.EnsureWithin(svc.Pool.DemosDir, fullDemPath, "vaulting a demo");
            if (!File.Exists(fullDemPath))
                throw new FileNotFoundException($"Demo file not found: '{fullDemPath}'.", fullDemPath);

            EnsureDemoNotOpenInSession(fullDemPath);

            var proto = parsedMatch?.NetworkProtocol ?? ledgerMatch?.NetworkProtocol ?? 0;
            return await svc.Vault.VaultAsync(safeMatchId, fullDemPath, proto, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return JsonSerializer.SerializeToNode(entry, CoreJsonContext.Default.VaultEntry);
    }

    internal async Task<JsonNode?> VaultNonHighlightsAsync()
    {
        var result = await _registry.WithReservedOperationAsync(async svc =>
        {
            var candidates = FindNonHighlightDemoCandidates(svc, _registry.Settings.Current);
            int vaulted = 0, skipped = 0, failed = 0;
            long bytesBefore = 0, bytesAfter = 0;
            var errors = new List<string>();

            foreach (var c in candidates)
            {
                if (!File.Exists(c.DemPath))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    var entry = await svc.Vault.VaultAsync(c.MatchId, c.DemPath, c.Protocol, CancellationToken.None).ConfigureAwait(false);
                    vaulted++;
                    bytesBefore += c.Bytes;
                    bytesAfter += entry.CompressedBytes;
                }
                catch (Exception ex)
                {
                    failed++;
                    if (errors.Count < 10)
                        errors.Add($"{c.MatchId}: {ex.Message}");
                }
            }

            return new VaultBulkResult(vaulted, skipped, failed, bytesBefore, bytesAfter, errors);
        }).ConfigureAwait(false);

        return JsonSerializer.SerializeToNode(result, CoreJsonContext.Default.VaultBulkResult);
    }

    internal async Task<JsonObject> RestoreVaultedDemoAsync(JsonElement args)
    {
        var matchId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("match_id", out var m)
            ? m.GetString()?.Trim() ?? ""
            : "";
        var safeMatchId = DemoVaultService.SanitizeMatchId(matchId);
        var requestedTargetDir = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("target_dir", out var td)
            ? td.GetString()?.Trim()
            : null;

        var restoredPath = await _registry.WithReservedOperationAsync(async svc =>
        {
            var rec = _registry.Ledger.GetMatch(safeMatchId)
                      ?? throw new KeyNotFoundException($"Match '{safeMatchId}' not found in ledger.");
            var protoDir = rec.NetworkProtocol is > 0
                ? rec.NetworkProtocol.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "unknown";
            var targetDir = string.IsNullOrWhiteSpace(requestedTargetDir)
                ? Path.Combine(svc.Pool.DemosDir, protoDir)
                : PathSafety.FullPath(requestedTargetDir);
            PathSafety.EnsureWithin(svc.Pool.DemosDir, targetDir, "restoring a vaulted demo", includeRoot: true);
            return await svc.Vault.RestoreAsync(safeMatchId, targetDir, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return new JsonObject
        {
            ["ok"] = true,
            ["match_id"] = safeMatchId,
            ["restored_path"] = restoredPath,
        };
    }

    private void EnsureDemoNotOpenInSession(string fullDemPath)
    {
        var activeDemo = _registry.RenderSessions.SessionDemoDescription;
        if (string.IsNullOrWhiteSpace(activeDemo)) return;
        var fileName = Path.GetFileName(fullDemPath);
        if (!string.IsNullOrEmpty(fileName) &&
            activeDemo.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Close the kept-open CS2 session before vaulting this demo.");
    }

    private List<(string MatchId, string DemPath, int Protocol, long Bytes)> FindNonHighlightDemoCandidates(
        ServicesBundle svc,
        AppSettings settings)
    {
        var results = new List<(string MatchId, string DemPath, int Protocol, long Bytes)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var demosDir = svc.Pool.DemosDir;
        if (!Directory.Exists(demosDir)) return results;

        var ledgerMatches = _registry.Ledger.ListMatches(MatchLedgerStore.MaxCoachMatches);
        var vaultedIds = new HashSet<string>(
            ledgerMatches.Where(m => !string.IsNullOrWhiteSpace(m.VaultPath)).Select(m => m.MatchId),
            StringComparer.OrdinalIgnoreCase);

        var activeDemo = _registry.RenderSessions.SessionDemoDescription;
        bool IsOpenInSession(string path) =>
            !string.IsNullOrWhiteSpace(activeDemo) &&
            activeDemo.Contains(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);

        var policy = ValueGatePolicy.FromSettings(settings);
        var localSids = SteamEnvironment.DetectSteamAccounts(SteamEnvironment.FindSteamPath())
            .Select(a => a.SteamId64)
            .ToHashSet();
        IReadOnlyCollection<ulong>? filterSids = localSids.Count > 0 ? localSids : null;

        foreach (var pm in _scan.GetParsedMatches())
        {
            if (string.IsNullOrWhiteSpace(pm.MatchId) || string.IsNullOrWhiteSpace(pm.DemoPath)) continue;
            if (vaultedIds.Contains(pm.MatchId)) continue;
            string full;
            try { full = PathSafety.FullPath(pm.DemoPath); }
            catch { continue; }
            if (!full.EndsWith(".dem", StringComparison.OrdinalIgnoreCase) ||
                !PathSafety.IsWithin(demosDir, full) ||
                !File.Exists(full) ||
                IsOpenInSession(full))
                continue;

            var candidates = DemoAnalyzer.ExtractHighlights(pm, filterSids, minKills: 1);
            var gate = policy.Evaluate(candidates);
            if (gate.Keep) continue;

            if (!seenPaths.Add(full)) continue;
            long len = 0;
            try { len = new FileInfo(full).Length; } catch { }
            if (len > 0)
                results.Add((pm.MatchId, full, pm.NetworkProtocol ?? 0, len));
        }

        foreach (var m in ledgerMatches)
        {
            if (!string.Equals(m.Status, "discarded", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(m.VaultPath) || string.IsNullOrWhiteSpace(m.DemPath)) continue;
            string full;
            try { full = PathSafety.FullPath(m.DemPath); }
            catch { continue; }
            if (!full.EndsWith(".dem", StringComparison.OrdinalIgnoreCase) ||
                !PathSafety.IsWithin(demosDir, full) ||
                !File.Exists(full) ||
                IsOpenInSession(full))
                continue;
            if (!seenPaths.Add(full)) continue;

            long len = 0;
            try { len = new FileInfo(full).Length; } catch { }
            if (len > 0)
                results.Add((m.MatchId, full, m.NetworkProtocol ?? 0, len));
        }

        return results;
    }
}
