using System.Text;
using CS2Clipper.Core.Archive;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class DeltaAcquisitionPlannerTests
{
    [Fact]
    public void ManifestParser_PreservesDepotOrderAndLastDepotWins()
    {
        var tmp = NewTempDirectory();
        try
        {
            WriteManifest(tmp, 100, 1000,
                [Entry("game/csgo/shared.vpk", "old"), Entry("game/csgo/folder", "", flags: 64)]);
            WriteManifest(tmp, 200, 2000,
                [Entry("game/csgo/shared.vpk", "new")]);

            var parsed = DepotManifestParser.Parse(tmp, ["Processing depot 100", "Processing depot 200"]);

            Assert.Equal([100u, 200u], parsed.Depots.Select(d => d.DepotId).ToArray());
            var file = Assert.Single(parsed.Files);
            Assert.Equal("game/csgo/shared.vpk", file.RelativePath);
            Assert.Equal(2000ul, file.ManifestId);
            Assert.Equal(Sha1("new"), file.Sha1Hex);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void ManifestParser_RejectsTraversalPaths()
    {
        var tmp = NewTempDirectory();
        try
        {
            WriteManifest(tmp, 100, 1000, [Entry("../outside.bin", "bad")]);
            Assert.ThrowsAny<InvalidOperationException>(() => DepotManifestParser.Parse(tmp));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void Planner_RejectsSymlinkEntries()
    {
        var target = new Dictionary<string, byte[]>
        {
            ["game/bin/win64/cs2.exe"] = Bytes("exe"),
            ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
            ["game/csgo/link.vpk"] = Bytes("target"),
        };
        var manifests = ManifestSet(target);
        manifests = new DepotManifestSet
        {
            Depots = manifests.Depots,
            Files = manifests.Files.Select(f => f.RelativePath == "game/csgo/link.vpk" ? f with { Flags = 512 } : f).ToList(),
        };

        Assert.Throws<InvalidDataException>(() => DeltaAcquisitionPlanner.CreatePlan(manifests, "1.41.6.7", 14167));
    }

    [Fact]
    public void Planner_RequiresDefaultKeybindingConfig()
    {
        var manifests = ManifestSet(new Dictionary<string, byte[]>
        {
            ["game/bin/win64/cs2.exe"] = Bytes("exe"),
            ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
        });

        var ex = Assert.Throws<InvalidDataException>(() =>
            DeltaAcquisitionPlanner.CreatePlan(manifests, "1.41.6.7", 14167));
        Assert.Contains("user_keys_default.vcfg", ex.Message);
    }

    [Fact]
    public void Planner_ReusesOnlyVerifiedUnchangedFilesAndCopiesChangedData()
    {
        var tmp = NewTempDirectory();
        try
        {
            var baseRoot = Path.Combine(tmp, "base");
            var target = new Dictionary<string, byte[]>
            {
                ["game/bin/win64/cs2.exe"] = Bytes("exe"),
                ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
                ["game/csgo/same.vpk"] = Bytes("same"),
                ["game/csgo/change.vpk"] = Bytes("new"),
                ["game/csgo/readonly.vpk"] = Bytes("readonly"),
                ["game/csgo/new.vpk"] = Bytes("new-file"),
                ["game/csgo/cfg/boot.vcfg"] = Bytes("boot"),
                ["game/csgo/cfg/user_keys_default.vcfg"] = Bytes("default-keys"),
                ["game/csgo/cfg/config.cfg"] = Bytes("target-config"),
                ["game/csgo/user.setting"] = Bytes("user-config"),
            };
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(baseRoot, "game/csgo/steam.inf", target["game/csgo/steam.inf"]);
            WriteBase(baseRoot, "game/csgo/same.vpk", target["game/csgo/same.vpk"]);
            WriteBase(baseRoot, "game/csgo/change.vpk", Bytes("old"));
            WriteBase(baseRoot, "game/csgo/readonly.vpk", target["game/csgo/readonly.vpk"]);
            WriteBase(baseRoot, "game/csgo/cfg/boot.vcfg", target["game/csgo/cfg/boot.vcfg"]);
            WriteBase(baseRoot, "game/csgo/cfg/config.cfg", Bytes("base-config"));
            WriteBase(baseRoot, "game/csgo/user.setting", target["game/csgo/user.setting"]);
            var readonlyPath = Path.Combine(baseRoot, "game", "csgo", "readonly.vpk");
            File.SetAttributes(readonlyPath, File.GetAttributes(readonlyPath) | FileAttributes.ReadOnly);

            var baseBuild = new CasPoolManager.ArchivedBuildInfo("pack", "csgo", "1.41.6.7", 14167, null, true, "pack");
            var manifestSet = ManifestSet(target);
            manifestSet = new DepotManifestSet
            {
                Depots = manifestSet.Depots,
                Files = manifestSet.Files.Select(f => f.RelativePath == "game/csgo/user.setting" ? f with { Flags = 1 } : f).ToList(),
            };
            var plan = DeltaAcquisitionPlanner.CreatePlan(manifestSet, "1.41.6.7", 14167, baseBuild, baseRoot);
            var byPath = plan.Files.ToDictionary(f => f.ManifestFile.RelativePath, StringComparer.OrdinalIgnoreCase);

            Assert.Equal(DeltaReuseKind.Hardlink, byPath["game/csgo/same.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/csgo/change.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/csgo/readonly.vpk"].ReuseKind);
            Assert.True(byPath["game/csgo/readonly.vpk"].IsUnchanged);
            Assert.Equal(DeltaReuseKind.Download, byPath["game/csgo/new.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/csgo/cfg/boot.vcfg"].ReuseKind);
            Assert.True(byPath["game/csgo/cfg/boot.vcfg"].IsUnchanged);
            Assert.Equal(DeltaReuseKind.Download, byPath["game/csgo/cfg/user_keys_default.vcfg"].ReuseKind);
            Assert.False(byPath.ContainsKey("game/csgo/cfg/config.cfg"));
            Assert.False(byPath.ContainsKey("game/csgo/user.setting"));
            Assert.Equal(5, plan.UnchangedFileCount);
            Assert.Equal(1, plan.ChangedFileCount);
            Assert.Equal(2, plan.MissingFileCount);
            Assert.Equal(target["game/csgo/change.vpk"].Length, plan.ChangedBytes);
            Assert.Equal(target["game/csgo/new.vpk"].Length + target["game/csgo/cfg/user_keys_default.vcfg"].Length, plan.MissingBytes);
            Assert.Equal(plan.LocalCopyBytes + plan.MissingBytes, plan.AdditionalDiskBytes);
            Assert.Equal(plan.ChangedBytes + plan.MissingBytes, plan.ChangedDataBytes);
            Assert.True(plan.HardlinkBytes < plan.ReusedBytes); // Read-only unchanged data was copied, not linked.
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void Planner_CopiesExactFallbackMatchesWithoutHardlinkingLiveFiles()
    {
        var tmp = NewTempDirectory();
        try
        {
            var baseRoot = Path.Combine(tmp, "base");
            var fallbackRoot = Path.Combine(tmp, "live");
            var target = new Dictionary<string, byte[]>
            {
                ["game/bin/win64/cs2.exe"] = Bytes("exe"),
                ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
                ["game/csgo/same.vpk"] = Bytes("same"),
                ["game/csgo/change.vpk"] = Bytes("new-content"),
                ["game/csgo/fallback.vpk"] = Bytes("fallback-content"),
                ["game/csgo/missing.vpk"] = Bytes("missing-content"),
                ["game/csgo/cfg/user_keys_default.vcfg"] = Bytes("default-keys"),
            };
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(baseRoot, "game/csgo/steam.inf", target["game/csgo/steam.inf"]);
            WriteBase(baseRoot, "game/csgo/same.vpk", target["game/csgo/same.vpk"]);
            WriteBase(baseRoot, "game/csgo/change.vpk", Bytes("old-content"));
            WriteBase(fallbackRoot, "game/csgo/change.vpk", target["game/csgo/change.vpk"]);
            WriteBase(fallbackRoot, "game/csgo/fallback.vpk", target["game/csgo/fallback.vpk"]);
            WriteBase(fallbackRoot, "game/csgo/missing.vpk", Bytes("wrong-content"));
            var baseBuild = new CasPoolManager.ArchivedBuildInfo("pack", "csgo", "1.41.6.7", 14167, null, true, "pack");

            var plan = DeltaAcquisitionPlanner.CreatePlan(
                ManifestSet(target), "1.41.6.7", 14167, baseBuild, baseRoot,
                fallbackRoot: fallbackRoot);
            var byPath = plan.Files.ToDictionary(f => f.ManifestFile.RelativePath, StringComparer.OrdinalIgnoreCase);

            Assert.Equal(DeltaReuseKind.Hardlink, byPath["game/csgo/same.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/csgo/change.vpk"].ReuseKind);
            Assert.True(byPath["game/csgo/change.vpk"].IsUnchanged);
            Assert.Equal(Path.GetFullPath(Path.Combine(fallbackRoot, "game", "csgo", "change.vpk")),
                byPath["game/csgo/change.vpk"].BaseSourcePath);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/csgo/fallback.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Download, byPath["game/csgo/missing.vpk"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Download, byPath["game/csgo/cfg/user_keys_default.vcfg"].ReuseKind);
            Assert.Equal(target["game/csgo/change.vpk"].Length + target["game/csgo/fallback.vpk"].Length,
                plan.FallbackReusedBytes);
            Assert.Equal(plan.FallbackReusedBytes, plan.LocalCopyBytes);
            Assert.Equal(0, plan.ChangedBytes);
            Assert.Equal(target["game/csgo/missing.vpk"].Length + target["game/csgo/cfg/user_keys_default.vcfg"].Length,
                plan.MissingBytes);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void Planner_IncompleteBaseIsCopyOnlyAndSameFallbackRootIsIgnored()
    {
        var tmp = NewTempDirectory();
        try
        {
            var baseRoot = Path.Combine(tmp, "incomplete");
            var target = new Dictionary<string, byte[]>
            {
                ["game/bin/win64/cs2.exe"] = Bytes("exe"),
                ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
                ["game/csgo/same.vpk"] = Bytes("same"),
                ["game/csgo/cfg/user_keys_default.vcfg"] = Bytes("default-keys"),
            };
            foreach (var file in target) WriteBase(baseRoot, file.Key, file.Value);
            var baseBuild = new CasPoolManager.ArchivedBuildInfo(
                "branch_1.41.6.7", "csgo", "1.41.6.7", 14167, null, true, "branch", IsComplete: false);

            var plan = DeltaAcquisitionPlanner.CreatePlan(
                ManifestSet(target), "1.41.6.7", 14167, baseBuild, baseRoot,
                fallbackRoot: baseRoot);

            Assert.All(plan.Files, f => Assert.Equal(DeltaReuseKind.Copy, f.ReuseKind));
            Assert.Equal(0L, plan.FallbackReusedBytes);
            Assert.Equal(0L, plan.HardlinkBytes);
            Assert.Equal(0L, plan.MissingBytes);
            Assert.Equal(plan.ReusedBytes, plan.LocalCopyBytes);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void Planner_IncludesLowViolenceContentAndCopiesRuntimeSignatures()
    {
        var tmp = NewTempDirectory();
        try
        {
            var baseRoot = Path.Combine(tmp, "base");
            var target = new Dictionary<string, byte[]>
            {
                ["game/bin/win64/cs2.exe"] = Bytes("exe"),
                ["game/bin/win64/csgo.signatures"] = Bytes("signatures"),
                ["game/csgo/steam.inf"] = Bytes("PatchVersion=1.41.6.7\n"),
                ["game/csgo/cfg/user_keys_default.vcfg"] = Bytes("default-keys"),
                ["game/csgo_lv/gameinfo.gi"] = Bytes("low-violence"),
            };
            foreach (var file in target) WriteBase(baseRoot, file.Key, file.Value);
            var baseBuild = new CasPoolManager.ArchivedBuildInfo("pack", "csgo", "1.41.6.7", 14167, null, true, "pack");

            var plan = DeltaAcquisitionPlanner.CreatePlan(ManifestSet(target), "1.41.6.7", 14167, baseBuild, baseRoot);
            var byPath = plan.Files.ToDictionary(f => f.ManifestFile.RelativePath, StringComparer.OrdinalIgnoreCase);

            Assert.Equal(DeltaReuseKind.Hardlink, byPath["game/csgo_lv/gameinfo.gi"].ReuseKind);
            Assert.Equal(DeltaReuseKind.Copy, byPath["game/bin/win64/csgo.signatures"].ReuseKind);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void BaseRanking_UsesNearestEligibleLegacyPackNotOverlayOrExternalBuild()
    {
        var builds = new[]
        {
            Build("overlay", 14166, true, "overlay"),
            Build("external", 14167, false, "extra"),
            Build("far", 14141, true, "pack"),
            Build("nearest", 14163, true, "snapshot"),
            Build("newer", 14171, true, "branch"),
        };

        var ranked = DeltaAcquisitionPlanner.RankBaseCandidates(builds, 14167);

        Assert.Equal(["nearest", "newer", "far"], ranked.Select(b => b.Id).ToArray());
    }

    [Fact]
    public void DownloadArguments_UseGroupedDepotAndManifestLists()
    {
        var manifests = new DepotManifestSet
        {
            Depots = [new DepotManifestDescriptor(100, 1000), new DepotManifestDescriptor(200, 2000)],
            Files = [],
        };

        var args = DepotDownloaderBackend.BuildDownloadArguments(manifests, "beta", "payload", "files.txt");
        var depotIndex = args.IndexOf("-depot");
        var manifestIndex = args.IndexOf("-manifest");

        Assert.Equal(1, args.Count(a => a == "-depot"));
        Assert.Equal(1, args.Count(a => a == "-manifest"));
        Assert.Equal(manifestIndex, depotIndex + 3);
        Assert.Equal(["100", "200"], args.Skip(depotIndex + 1).Take(2).ToArray());
        Assert.Equal(["1000", "2000"], args.Skip(manifestIndex + 1).Take(2).ToArray());
        Assert.Equal("-filelist", args[^2]);
        Assert.Equal("files.txt", args[^1]);
    }

    [Fact]
    public void OutputParsing_CapturesQrAccountAndDownloadTotals()
    {
        var qr = new DepotDownloaderOutput.QrCapture();
        Assert.Equal("", qr.Capture(DepotDownloaderOutput.QrHeading));
        Assert.NotNull(qr.Capture("    ")); // All-space quiet-zone rows are significant.
        Assert.NotNull(qr.Capture("████ ▀▀"));
        Assert.Null(qr.Capture("Logging in..."));
        Assert.Null(qr.Capture("    ")); // Inactive capture ignores later whitespace.
        Assert.StartsWith("    ", qr.Text);
        Assert.Contains("████", qr.Text);
        Assert.Equal("player1", DepotDownloaderOutput.TryParseSavedAccount(
            "Success! Next time you can login with -username player1 -remember-password instead of -qr"));
        var total = DepotDownloaderOutput.ParseTotalDownloaded(["Total downloaded: 123 bytes (456 bytes uncompressed) from 2 depots"]);
        Assert.Equal(123, total.Compressed);
        Assert.Equal(456, total.Uncompressed);
    }

    [Fact]
    public void OutputParsing_SeparatesDepotAccessFromAuthenticationFailure()
    {
        var lines = new[]
        {
            "Logging 'player' into Steam3...",
            "Got manifest request code for depot 737 from app 730, manifest 8489927205082838966, result: 24194548029291373711",
            "Depot 2347777 is not available from this account.",
            "Processing depot 2347770",
            "Total downloaded: 0 bytes (0 bytes uncompressed) from 12 depots",
            "Disconnected from Steam",
        };

        Assert.Null(DepotDownloaderOutput.FindAuthenticationFailure(lines));
        Assert.False(DepotDownloaderOutput.IsAuthenticationFailure(string.Join(Environment.NewLine, lines)));
        // An unpinned (manifest-only) denial is a graceful optional-depot skip, not a failure:
        // DepotDownloader exits zero and the parser simply never sees that depot.
        Assert.Null(DepotDownloaderOutput.FindDepotAccessFailure(lines, new HashSet<uint>()));
        Assert.Equal(2347777u, DepotDownloaderOutput.TryParseDeniedDepotId(lines[2]));
        Assert.Null(DepotDownloaderOutput.TryParseDeniedDepotId("Got depot key for 2347770 result: OK"));
        // The same denial is fatal when the depot was explicitly pinned via -depot.
        Assert.Equal(lines[2], DepotDownloaderOutput.FindDepotAccessFailure(lines, new HashSet<uint> { 2347777u }));
        Assert.Equal("Access token was rejected (AccessDenied).", DepotDownloaderOutput.FindAuthenticationFailure(
            ["Access token was rejected (AccessDenied)."]));
        Assert.Equal("No valid depot key for 2347777, unable to download.", DepotDownloaderOutput.FindDepotAccessFailure(
            ["No valid depot key for 2347777, unable to download."], new HashSet<uint>()));
        var summary = DepotDownloaderOutput.FailureSummary(lines, lines[2], maxCharacters: 160);
        Assert.Contains("2347777", summary);
        Assert.True(summary.Length <= 160);
    }

    [Fact]
    public void ManifestParser_NormalizesValveZeroShaPlaceholderToEmptyFileHash()
    {
        var tmp = NewTempDirectory();
        try
        {
            // Real depot 2347779 entry from CS2 1.42.0.1: size 0 with an all-zeros SHA-1 sentinel.
            WriteManifest(tmp, 2347779u, 922971742827464335ul, new[]
            {
                (Path: "game\\csgo\\import_scripts\\utils\\__init__.py", Size: 0L, Sha: "0000000000000000000000000000000000000000", Flags: 0),
                (Path: "game\\csgo\\import_scripts\\bin\\base.fgd", Size: 398843L, Sha: "5ccbe56ddcb35b7e10316f10ab5294742a75b391", Flags: 0),
            });

            var set = DepotManifestParser.Parse(tmp, ["Processing depot 2347779"]);

            var placeholder = set.Files.Single(f => f.RelativePath == "game/csgo/import_scripts/utils/__init__.py");
            Assert.Equal(0, placeholder.Size);
            Assert.Equal("da39a3ee5e6b4b0d3255bfef95601890afd80709", placeholder.Sha1Hex);
            var real = set.Files.Single(f => f.RelativePath == "game/csgo/import_scripts/bin/base.fgd");
            Assert.Equal("5ccbe56ddcb35b7e10316f10ab5294742a75b391", real.Sha1Hex);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void Planner_EmptyPlaceholderFileReusesExactEmptyBaseFileInsteadOfDownloading()
    {
        var tmp = NewTempDirectory();
        try
        {
            var manifestDir = Path.Combine(tmp, "manifests");
            var baseRoot = Path.Combine(tmp, "base");
            WriteManifest(manifestDir, 2347770u, 5924479096069937098ul, new[]
            {
                (Path: "game\\bin\\win64\\cs2.exe", Size: 4L, Sha: Sha1("exe!"), Flags: 0),
                (Path: "game\\csgo\\steam.inf", Size: 4L, Sha: Sha1("inf!"), Flags: 0),
                (Path: "game\\csgo\\cfg\\user_keys_default.vcfg", Size: 4L, Sha: Sha1("key!"), Flags: 0),
                (Path: "game\\csgo\\import_scripts\\utils\\__init__.py", Size: 0L, Sha: "0000000000000000000000000000000000000000", Flags: 0),
            });
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", Bytes("exe!"));
            WriteBase(baseRoot, "game/csgo/steam.inf", Bytes("inf!"));
            WriteBase(baseRoot, "game/csgo/cfg/user_keys_default.vcfg", Bytes("key!"));
            WriteBase(baseRoot, "game/csgo/import_scripts/utils/__init__.py", Array.Empty<byte>());

            var manifests = DepotManifestParser.Parse(manifestDir, ["Processing depot 2347770"]);
            var plan = DeltaAcquisitionPlanner.CreatePlan(manifests, "1.42.0.1", 14201,
                Build("live_14202", 14202, canDelete: true, source: "snapshot"), baseRoot);

            var placeholder = plan.Files.Single(f => f.ManifestFile.RelativePath == "game/csgo/import_scripts/utils/__init__.py");
            Assert.True(placeholder.IsUnchanged);
            Assert.NotEqual(DeltaReuseKind.Download, placeholder.ReuseKind);
            Assert.Equal(0, plan.MissingFileCount);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    internal static DepotManifestSet ManifestSet(IReadOnlyDictionary<string, byte[]> contents)
    {
        const uint depotId = 2347770;
        const ulong manifestId = 999999;
        return new DepotManifestSet
        {
            Depots = [new DepotManifestDescriptor(depotId, manifestId)],
            Files = contents.Select(kvp => new DepotManifestFile(
                kvp.Key, kvp.Value.Length, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(kvp.Value)).ToLowerInvariant(),
                ManifestFlags(kvp.Key), depotId, manifestId)).OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private static int ManifestFlags(string relativePath) =>
        relativePath.Equals("game/csgo/cfg/config.cfg", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("game/csgo/user.setting", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    internal static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    internal static string Sha1(string value) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Bytes(value))).ToLowerInvariant();

    private static CasPoolManager.ArchivedBuildInfo Build(string id, int protocol, bool canDelete, string source) =>
        new(id, "csgo", "1.41.6.7", protocol, null, canDelete, source);

    private static (string Path, long Size, string Sha, int Flags) Entry(string path, string content, int flags = 0) =>
        (path, Bytes(content).Length, Sha1(content), flags);

    private static void WriteManifest(string directory, uint depotId, ulong manifestId, IEnumerable<(string Path, long Size, string Sha, int Flags)> entries)
    {
        Directory.CreateDirectory(directory);
        var lines = new List<string>
        {
            $"Content Manifest for Depot {depotId} ",
            "",
            $"Manifest ID / date     : {manifestId} / 2026-01-01 ",
            "",
            "          Size Chunks File SHA                                 Flags Name",
        };
        lines.AddRange(entries.Select(e => $"{e.Size,14:d} {1,6:d} {e.Sha} {e.Flags,5:x} {e.Path}"));
        File.WriteAllLines(Path.Combine(directory, $"manifest_{depotId}_{manifestId}.txt"), lines);
    }

    private static void WriteBase(string root, string relative, byte[] content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    internal static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cs2delta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void DeleteTempDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
