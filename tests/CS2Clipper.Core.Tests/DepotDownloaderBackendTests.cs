using CS2Clipper.Core.Archive;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class DepotDownloaderBackendTests
{
    [Fact]
    public async Task Authentication_TriesAllWindowsAccountsAndPersistsSuccessfulLoginAcrossRestart()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            var attempts = new List<string>();
            Task<DepotProcessResult> Runner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                var kind = AuthKind(authArgs);
                attempts.Add(kind);
                if (kind == "first") throw new DepotAccessException("The first account lacks a required depot.");
                if (kind == "second") return Task.FromResult(new DepotProcessResult(0, ["ok"]));
                throw new InvalidOperationException($"Unexpected authentication attempt: {kind}");
            }

            var backend = new DepotDownloaderBackend(tmp, () => new[] { "first", "second" }, Runner);
            var result = await backend.RunAuthenticatedAsync([], new Progress<DepotBackendProgress>(), CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(["first", "second"], attempts);
            var accountPath = Path.Combine(tmp, "account.name");
            Assert.Equal("second", File.ReadAllText(accountPath));

            // Simulate both an app close and an exe update: a fresh backend sees the same
            // persistent directory and must prefer the proven account without another QR.
            var restartedAttempts = new List<string>();
            Task<DepotProcessResult> RestartedRunner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                var kind = AuthKind(authArgs);
                restartedAttempts.Add(kind);
                if (kind == "second") return Task.FromResult(new DepotProcessResult(0, ["ok"]));
                throw new InvalidOperationException($"Unexpected authentication attempt: {kind}");
            }
            var restarted = new DepotDownloaderBackend(tmp, () => new[] { "first", "second" }, RestartedRunner);
            await restarted.RunAuthenticatedAsync([], new Progress<DepotBackendProgress>(), CancellationToken.None);

            Assert.Equal(["second"], restartedAttempts);
            Assert.Equal("second", File.ReadAllText(accountPath));
        }
        finally { DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp); }
    }

    [Fact]
    public async Task Authentication_UsesQrOnlyAfterEverySavedAccountFails()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            var attempts = new List<string>();
            Task<DepotProcessResult> Runner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                var kind = AuthKind(authArgs);
                attempts.Add(kind);
                if (kind is "first" or "second") throw new DepotAuthenticationException("Token rejected.");
                if (kind == "qr") return Task.FromResult(new DepotProcessResult(0, ["ok"]));
                throw new InvalidOperationException($"Unexpected authentication attempt: {kind}");
            }

            var backend = new DepotDownloaderBackend(tmp, () => new[] { "first", "second" }, Runner);
            await backend.RunAuthenticatedAsync([], new Progress<DepotBackendProgress>(), CancellationToken.None);

            Assert.Equal(["first", "second", "qr"], attempts);
            Assert.False(File.Exists(Path.Combine(tmp, "account.name")));
        }
        finally { DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp); }
    }

    [Fact]
    public async Task Authentication_DepotAccessFailureDoesNotEraseSavedLogin()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            var accountPath = Path.Combine(tmp, "account.name");
            File.WriteAllText(accountPath, "first");
            var attempts = new List<string>();
            Task<DepotProcessResult> Runner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                var kind = AuthKind(authArgs);
                attempts.Add(kind);
                if (kind is "first" or "qr") throw new DepotAccessException("Required depot denied.");
                if (kind == "second") throw new DepotAuthenticationException("No saved token.");
                throw new InvalidOperationException($"Unexpected authentication attempt: {kind}");
            }

            var backend = new DepotDownloaderBackend(tmp, () => new[] { "first", "second" }, Runner);
            await Assert.ThrowsAsync<DepotAccessException>(() =>
                backend.RunAuthenticatedAsync([], new Progress<DepotBackendProgress>(), CancellationToken.None));

            Assert.Equal(["first", "second", "qr"], attempts);
            Assert.Equal("first", File.ReadAllText(accountPath));
        }
        finally { DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp); }
    }

    [Fact]
    public async Task ManifestOnly_OptionalDepotDenialDoesNotDerailAuthentication()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            // Real DepotDownloader 3.4.0 manifest-only output for branch 1.42.0.1: depot 2347777
            // is denied, the tool skips it gracefully, exits zero and fetches 12 manifests.
            var output = new[]
            {
                "Connecting to Steam3... Done!",
                "Logging 'stef13pao' into Steam3...",
                " Done!",
                "Got 768 licenses for account!",
                "Got AppInfo for 730",
                "Using app branch: '1.42.0.1'.",
                "Got depot key for 2347770 result: OK",
                "Depot 2347777 is not available from this account.",
                "Got depot key for 2347779 result: OK",
                "Processing depot 2347770",
                "Downloading depot 2347770 manifest",
                "Manifest 5924479096069937098 (11/23/2026 22:50:55)",
                "Total downloaded: 0 bytes (0 bytes uncompressed) from 12 depots",
                "Disconnected from Steam",
            };
            var attempts = new List<string>();
            Task<DepotProcessResult> Runner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                attempts.Add(AuthKind(authArgs));
                return Task.FromResult(new DepotProcessResult(0, output));
            }

            var backend = new DepotDownloaderBackend(tmp, () => new[] { "stef13pao" }, Runner);
            var args = DepotDownloaderBackend.CommonArguments("1.42.0.1", tmp);
            args.Add("-manifest-only");
            var messages = new List<string>();
            var result = await backend.RunAuthenticatedAsync(args, new SyncProgress(messages), CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(["stef13pao"], attempts); // no second account, no QR fallthrough
            Assert.Equal("stef13pao", File.ReadAllText(Path.Combine(tmp, "account.name")));
            Assert.Contains(messages, m => m.Contains("2347777") && m.Contains("skipped optional depot"));
        }
        finally { DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp); }
    }

    [Fact]
    public async Task Download_PinnedDepotDenialRemainsFatal()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            var output = new[]
            {
                "Logging 'stef13pao' into Steam3...",
                "Depot 2347777 is not available from this account.",
                "Total downloaded: 0 bytes (0 bytes uncompressed) from 1 depots",
            };
            var attempts = new List<string>();
            Task<DepotProcessResult> Runner(
                List<string> args,
                IReadOnlyList<string> authArgs,
                IProgress<DepotBackendProgress> progress,
                CancellationToken ct)
            {
                attempts.Add(AuthKind(authArgs));
                return Task.FromResult(new DepotProcessResult(0, output));
            }

            var backend = new DepotDownloaderBackend(tmp, () => new[] { "stef13pao" }, Runner);
            var args = DepotDownloaderBackend.CommonArguments("1.42.0.1", tmp);
            args.Add("-depot");
            args.Add("2347777");
            args.Add("-manifest");
            args.Add("5924479096069937098");
            args.Add("-filelist");
            args.Add(Path.Combine(tmp, "files.txt"));

            // The saved account is denied a pinned depot; QR is the last resort and is denied too.
            var ex = await Assert.ThrowsAsync<DepotAccessException>(() =>
                backend.RunAuthenticatedAsync(args, new SyncProgress(new List<string>()), CancellationToken.None));
            Assert.Contains("2347777", ex.Message);
            Assert.Equal(["stef13pao", "qr"], attempts);
        }
        finally { DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void ParsePinnedDepots_ReadsOnlyDepotFlagValues()
    {
        var args = DepotDownloaderBackend.CommonArguments("1.42.0.1", @"C:\tmp");
        args.Add("-depot");
        args.Add("2347770");
        args.Add("2347771");
        args.Add("-manifest");
        args.Add("111");
        args.Add("222");
        args.Add("-filelist");
        args.Add(@"C:\tmp\files.txt");

        Assert.Equal(new uint[] { 2347770u, 2347771u }, DepotDownloaderBackend.ParsePinnedDepots(args).Order().ToArray());
        Assert.Empty(DepotDownloaderBackend.ParsePinnedDepots(DepotDownloaderBackend.CommonArguments("1.42.0.1", @"C:\tmp")));
    }

    private sealed class SyncProgress(List<string> messages) : IProgress<DepotBackendProgress>
    {
        public void Report(DepotBackendProgress value)
        {
            lock (messages) messages.Add(value.Message);
        }
    }

    private static string AuthKind(IReadOnlyList<string> authArgs)
    {
        if (authArgs.Count == 0) return "anonymous";
        if (authArgs.Any(arg => string.Equals(arg, "-qr", StringComparison.OrdinalIgnoreCase))) return "qr";
        for (var i = 0; i + 1 < authArgs.Count; i++)
            if (string.Equals(authArgs[i], "-username", StringComparison.OrdinalIgnoreCase))
                return authArgs[i + 1];
        throw new InvalidDataException("Unknown authentication arguments.");
    }
}
