using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

internal sealed record DepotProcessResult(int ExitCode, IReadOnlyList<string> OutputLines);

internal delegate Task<DepotProcessResult> DepotProcessRunner(
    List<string> args,
    IReadOnlyList<string> authArgs,
    IProgress<DepotBackendProgress> progress,
    CancellationToken ct);

/// <summary>
/// Runs the official, self-contained DepotDownloader 3.4.0 binary. Game data is downloaded
/// only by DownloadAsync after the caller's explicit confirmation. Authentication reuses every
/// saved Windows Steam token before anonymous/QR fallback; passwords are never accepted.
/// </summary>
public sealed class DepotDownloaderBackend : IDepotDeltaBackend
{
    public const string Version = "3.4.0";
    public const string PackageUrl = "https://github.com/SteamRE/DepotDownloader/releases/download/DepotDownloader_3.4.0/DepotDownloader-windows-x64.zip";
    public const string PackageSha256 = "41c9e9f0df54b3ad02e67a11726756e5c73283bd7c2e1b04acfa5ae4c2ed3767";
    public const string ExecutableSha256 = "6281279efce8f1e20db9532a58e42382f81afb9e3827a8b965ffcb43fbe4531f";
    public const long ExecutableSize = 78840739;

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly SemaphoreSlim _toolGate = new(1, 1);
    private readonly string _installDirectory;
    private readonly string _accountPath;
    private readonly object _accountGate = new();
    private readonly HashSet<string> _rejectedAccountCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyList<string>>? _accountCandidateProvider;
    private readonly DepotProcessRunner? _processRunner;
    private string? _verifiedToolPath;

    public DepotDownloaderBackend(string? installDirectory = null)
    {
        _installDirectory = installDirectory ?? Path.Combine(
            SteamEnvironment.GetAppDataDir(), "deps", "DepotDownloader", Version);
        _accountPath = Path.Combine(_installDirectory, "account.name");
    }

    internal DepotDownloaderBackend(
        string installDirectory,
        Func<IReadOnlyList<string>> accountCandidateProvider,
        DepotProcessRunner processRunner) : this(installDirectory)
    {
        _accountCandidateProvider = accountCandidateProvider ?? throw new ArgumentNullException(nameof(accountCandidateProvider));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<DepotManifestSet> FetchManifestsAsync(
        string branchName,
        string manifestDirectory,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(manifestDirectory);
        var args = CommonArguments(branchName, manifestDirectory);
        args.Add("-manifest-only");
        var result = await RunAuthenticatedAsync(args, progress, ct).ConfigureAwait(false);
        return DepotManifestParser.Parse(manifestDirectory, result.OutputLines);
    }

    public async Task<DepotDownloadResult> DownloadAsync(
        DepotManifestSet manifests,
        string branchName,
        string installDirectory,
        string fileListPath,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        var args = BuildDownloadArguments(manifests, branchName, installDirectory, fileListPath);
        var result = await RunAuthenticatedAsync(args, progress, ct).ConfigureAwait(false);
        var (compressed, uncompressed) = DepotDownloaderOutput.ParseTotalDownloaded(result.OutputLines);
        return new DepotDownloadResult(compressed, uncompressed, result.OutputLines);
    }

    public static List<string> CommonArguments(string branchName, string directory)
    {
        if (string.IsNullOrWhiteSpace(branchName)) throw new ArgumentException("A branch name is required.", nameof(branchName));
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("An output directory is required.", nameof(directory));
        return
        [
            "-app", "730",
            "-branch", branchName,
            "-dir", directory,
            "-os", "windows",
            "-osarch", "64",
            "-language", "english",
            "-max-downloads", "4",
        ];
    }

    public static List<string> BuildDownloadArguments(
        DepotManifestSet manifests,
        string branchName,
        string installDirectory,
        string fileListPath)
    {
        var args = CommonArguments(branchName, installDirectory);
        if (manifests.Depots.Count > 0)
        {
            // Program.GetParameterList reads one grouped list per option, not repeated flags.
            // Keep depot and manifest ordering identical for last-depot-wins path deduplication.
            args.Add("-depot");
            foreach (var depot in manifests.Depots)
                args.Add(depot.DepotId.ToString(CultureInfo.InvariantCulture));
            args.Add("-manifest");
            foreach (var depot in manifests.Depots)
                args.Add(depot.ManifestId.ToString(CultureInfo.InvariantCulture));
        }
        args.Add("-filelist");
        args.Add(fileListPath);
        return args;
    }

    internal async Task<DepotProcessResult> RunAuthenticatedAsync(
        List<string> args,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        var savedAccount = ReadSavedAccount();
        var candidates = GetAccountCandidates(savedAccount);
        DepotAccessException? lastAccessFailure = null;

        if (candidates.Count == 0)
        {
            try
            {
                return await InvokeProcessAsync(args, [], progress, ct).ConfigureAwait(false);
            }
            catch (DepotAuthenticationException)
            {
                progress.Report(new DepotBackendProgress("Steam refused anonymous CS2 access. Scan the QR code with the Steam Mobile App to continue; no password is needed."));
            }
            catch (DepotAccessException ex)
            {
                progress.Report(new DepotBackendProgress($"{ex.Message} Starting QR login instead."));
            }
        }
        else
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var accountCandidate = candidates[i];
                var hasAnotherCandidate = i + 1 < candidates.Count;
                try
                {
                    var result = await InvokeProcessAsync(args, ["-username", accountCandidate, "-remember-password"], progress, ct).ConfigureAwait(false);
                    // A successful username/token pass proves which isolated-storage token to reuse.
                    // The small account.name file survives both app closes and CS2Clipper.exe updates.
                    SaveAccount(accountCandidate);
                    return result;
                }
                catch (DepotAuthenticationException)
                {
                    RejectAccountCandidate(accountCandidate,
                        clearSaved: string.Equals(savedAccount, accountCandidate, StringComparison.OrdinalIgnoreCase));
                    if (hasAnotherCandidate)
                        progress.Report(new DepotBackendProgress($"Steam could not reuse the token for '{accountCandidate}'. Trying the next saved Windows Steam login..."));
                }
                catch (DepotAccessException ex)
                {
                    // The token worked, but this account lacks a required depot. Do not clear it;
                    // another saved Windows account may already have the required access.
                    lastAccessFailure = ex;
                    if (hasAnotherCandidate)
                        progress.Report(new DepotBackendProgress($"{ex.Message} Trying the next saved Windows Steam login..."));
                }
            }

            var reason = lastAccessFailure?.Message ?? "No saved DepotDownloader token could be reused.";
            progress.Report(new DepotBackendProgress(
                $"{reason} Starting QR login; scan with the CS2-owning account. No password is needed."));
        }

        using var qrTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        qrTimeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            // ReadOutputAsync saves the account name as soon as DepotDownloader reports it,
            // even if a later depot-access check fails the overall operation. If the tool omits
            // that optional line, the next run tries every Windows account before showing QR.
            return await InvokeProcessAsync(args, ["-qr", "-remember-password"], progress, qrTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DepotAuthenticationException("Steam QR sign-in timed out after five minutes. No game data was downloaded; retry automatic acquisition to scan a new code.", ex);
        }
    }

    private async Task<DepotProcessResult> InvokeProcessAsync(
        List<string> args,
        IReadOnlyList<string> authArgs,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        var raw = _processRunner != null
            ? await _processRunner(args, authArgs, progress, ct).ConfigureAwait(false)
            : await RunProcessAsync(args, authArgs, progress, ct).ConfigureAwait(false);
        // Every invocation — real process or test double — goes through the same output
        // analysis, so a graceful optional-depot skip can never derail authentication.
        return AnalyzeProcessOutput(raw, args, authArgs, progress);
    }

    private async Task<DepotProcessResult> RunProcessAsync(
        List<string> args,
        IReadOnlyList<string> authArgs,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        var tool = await EnsureToolAsync(progress, ct).ConfigureAwait(false);
        var psi = new ProcessStartInfo
        {
            FileName = tool,
            WorkingDirectory = _installDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in args.Concat(authArgs)) psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start()) throw new InvalidOperationException("DepotDownloader could not be started.");
        proc.StandardInput.Close();

        var lines = new ConcurrentQueue<string>();
        var qr = new DepotDownloaderOutput.QrCapture();
        using var stdoutReader = new DepotConsoleReader(proc.StandardOutput.BaseStream);
        using var stderrReader = new DepotConsoleReader(proc.StandardError.BaseStream);
        var readers = new[]
        {
            ReadOutputAsync(stdoutReader, lines, qr, progress, ct),
            ReadOutputAsync(stderrReader, lines, qr, progress, ct),
        };

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(readers).ConfigureAwait(false);
        }
        catch
        {
            TryKill(proc);
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            throw;
        }

        return new DepotProcessResult(proc.ExitCode, lines.ToArray());
    }

    /// <summary>Depot ids explicitly pinned via -depot (download mode); empty for manifest-only runs.</summary>
    internal static HashSet<uint> ParsePinnedDepots(IReadOnlyList<string> args)
    {
        var pinned = new HashSet<uint>();
        for (var i = 0; i < args.Count; i++)
        {
            if (!string.Equals(args[i], "-depot", StringComparison.OrdinalIgnoreCase)) continue;
            for (var j = i + 1; j < args.Count && !args[j].StartsWith('-'); j++)
                if (uint.TryParse(args[j], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    pinned.Add(id);
        }
        return pinned;
    }

    /// <summary>
    /// Applies the console-protocol failure analysis to a finished DepotDownloader invocation.
    /// Optional depots the tool skipped gracefully (denied but never pinned via -depot) are
    /// reported as information, never as fatal access failures; the manifest parser simply never
    /// sees them and the planner/verifier fail closed on any missing required file.
    /// </summary>
    internal static DepotProcessResult AnalyzeProcessOutput(
        DepotProcessResult raw,
        IReadOnlyList<string> args,
        IReadOnlyList<string> authArgs,
        IProgress<DepotBackendProgress>? progress = null)
    {
        var output = raw.OutputLines;
        var text = string.Join(Environment.NewLine, output);
        if (DepotDownloaderOutput.FindAuthenticationFailure(output) is { } authenticationFailure)
        {
            throw new DepotAuthenticationException(
                $"Steam login failed for DepotDownloader. {DepotDownloaderOutput.FailureSummary(output, authenticationFailure)}");
        }

        var pinnedDepots = ParsePinnedDepots(args);
        foreach (var line in output)
        {
            if (DepotDownloaderOutput.TryParseDeniedDepotId(line) is { } skipped && !pinnedDepots.Contains(skipped))
                progress?.Report(new DepotBackendProgress(
                    $"DepotDownloader skipped optional depot {skipped} (not available from this account); it is not part of this account's CS2 installation. Continuing without it."));
        }

        if (DepotDownloaderOutput.FindDepotAccessFailure(output, pinnedDepots) is { } depotAccessFailure)
        {
            string? accountName = null;
            for (var i = 0; i + 1 < authArgs.Count; i++)
            {
                if (!string.Equals(authArgs[i], "-username", StringComparison.OrdinalIgnoreCase)) continue;
                accountName = authArgs[i + 1];
                break;
            }
            accountName ??= output.Select(DepotDownloaderOutput.TryParseSavedAccount)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            var actor = accountName != null
                ? $"Steam account '{accountName}'"
                : authArgs.Any(arg => string.Equals(arg, "-qr", StringComparison.OrdinalIgnoreCase))
                    ? "The scanned Steam account"
                    : "The anonymous Steam account";
            throw new DepotAccessException(
                $"{actor} logged in, but Steam denied required CS2 content: {depotAccessFailure} " +
                "No incomplete snapshot was published. Use the Steam account that owns/runs CS2 on this PC.");
        }
        if (raw.ExitCode != 0)
            throw new InvalidOperationException($"DepotDownloader exited with code {raw.ExitCode}: {DepotDownloaderOutput.ErrorTail(output)}");
        if (text.Contains("missing public subsection or manifest section", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("was not completely downloaded", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Couldn't find any depots", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DepotDownloader could not resolve the pinned CS2 build: {DepotDownloaderOutput.ErrorTail(output)}");

        return raw;
    }

    private async Task ReadOutputAsync(
        DepotConsoleReader reader,
        ConcurrentQueue<string> lines,
        DepotDownloaderOutput.QrCapture qr,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lines.Enqueue(line);
            if (DepotDownloaderOutput.TryParseSavedAccount(line) is { } accountName)
                SaveAccount(accountName);
            string? qrText;
            lock (qr) qrText = qr.Capture(line);
            if (qrText != null)
            {
                progress.Report(new DepotBackendProgress(
                    "Scan this QR code with the Steam Mobile App. DepotDownloader stores its own login token; CS2 Clipper never asks for your password.",
                    QrAscii: qrText));
                continue;
            }

            if (IsProgressLine(line))
                progress.Report(new DepotBackendProgress(line));
        }
    }

    private static bool IsProgressLine(string line) =>
        line.StartsWith("Processing depot", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Downloading depot", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Total downloaded", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Depot ", StringComparison.OrdinalIgnoreCase) && line.Contains("Downloaded", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Success!", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Logging in with QR", StringComparison.OrdinalIgnoreCase);

    private async Task<string> EnsureToolAsync(IProgress<DepotBackendProgress> progress, CancellationToken ct)
    {
        await _toolGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_installDirectory);
            if (_verifiedToolPath != null && File.Exists(_verifiedToolPath)) return _verifiedToolPath;
            var installed = Path.Combine(_installDirectory, "DepotDownloader.exe");
            var explicitPath = Environment.GetEnvironmentVariable("CS2CLIPPER_DEPOTDOWNLOADER");
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                if (!File.Exists(explicitPath)) throw new FileNotFoundException("CS2CLIPPER_DEPOTDOWNLOADER points to a missing file.", explicitPath);
                if (!VerifyExecutable(explicitPath)) throw new InvalidDataException("The explicit DepotDownloader executable does not match the pinned 3.4.0 SHA-256; refusing to run it.");
                return _verifiedToolPath = Path.GetFullPath(explicitPath);
            }
            if (File.Exists(installed) && VerifyExecutable(installed))
                return _verifiedToolPath = installed;

            await InstallToolAsync(progress, ct).ConfigureAwait(false);
            if (!VerifyExecutable(installed)) throw new InvalidDataException("DepotDownloader installation verification failed.");
            return _verifiedToolPath = installed;
        }
        finally
        {
            _toolGate.Release();
        }
    }

    private async Task InstallToolAsync(IProgress<DepotBackendProgress> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(_installDirectory);
        var staging = Path.Combine(_installDirectory, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var zipPath = Path.Combine(staging, "DepotDownloader-windows-x64.zip");
            progress.Report(new DepotBackendProgress($"Downloading the official DepotDownloader {Version} tool (about 32 MB; no game data)...", 0));
            await DownloadPackageAsync(zipPath, progress, ct).ConfigureAwait(false);

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var name in new[] { "DepotDownloader.exe", "LICENSE" })
            {
                var matches = zip.Entries.Where(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count != 1) throw new InvalidDataException($"The official DepotDownloader package must contain exactly one '{name}'.");
                var destination = Path.Combine(staging, name);
                await using var source = matches[0].Open();
                await using var target = File.Create(destination);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            var exe = Path.Combine(staging, "DepotDownloader.exe");
            if (!VerifyExecutable(exe)) throw new InvalidDataException("The extracted DepotDownloader executable failed its pinned SHA-256 check.");
            File.Move(exe, Path.Combine(_installDirectory, "DepotDownloader.exe"), overwrite: true);
            File.Move(Path.Combine(staging, "LICENSE"), Path.Combine(_installDirectory, "LICENSE"), overwrite: true);
            progress.Report(new DepotBackendProgress($"DepotDownloader {Version} verified and installed per-user.", 100));
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    private static async Task DownloadPackageAsync(string destination, IProgress<DepotBackendProgress> progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = File.Create(destination);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long readTotal = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            readTotal += read;
            if (total > 0)
                progress.Report(new DepotBackendProgress(
                    $"Downloading DepotDownloader tool: {readTotal / 1048576.0:0.0}/{total / 1048576.0:0.0} MB (no game data)...",
                    (int)Math.Clamp(100 * readTotal / total, 0, 100)));
        }
        await target.FlushAsync(ct).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!actual.Equals(PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"DepotDownloader package SHA-256 mismatch: expected {PackageSha256}, got {actual}.");
    }

    private static bool VerifyExecutable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length != ExecutableSize) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(ExecutableSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private string? ReadSavedAccount()
    {
        lock (_accountGate)
        {
            if (!File.Exists(_accountPath)) return null;
            var account = File.ReadAllText(_accountPath).Trim();
            if (!IsValidAccountName(account))
                throw new InvalidDataException("The saved DepotDownloader account name is invalid; move account.name aside and retry.");
            return account;
        }
    }

    private IReadOnlyList<string> GetAccountCandidates(string? savedAccount)
    {
        HashSet<string> rejected;
        lock (_accountGate)
            rejected = new HashSet<string>(_rejectedAccountCandidates, StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();

        void Add(string? account)
        {
            if (string.IsNullOrWhiteSpace(account)) return;
            var candidate = account.Trim();
            if (!IsValidAccountName(candidate) || rejected.Contains(candidate) ||
                candidates.Any(existing => string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
                return;
            candidates.Add(candidate);
        }

        // The successfully proven account is always first. Other Windows login names are fallback
        // candidates only; DepotDownloader alone reads its isolated-storage refresh token.
        Add(savedAccount);
        try
        {
            var provided = _accountCandidateProvider?.Invoke() ??
                SteamEnvironment.DetectSteamAccounts(SteamEnvironment.FindSteamPath())
                    .Select(a => a.AccountName ?? "").ToArray();
            foreach (var account in provided) Add(account);
        }
        catch { }
        return candidates;
    }

    private void RejectAccountCandidate(string account, bool clearSaved)
    {
        lock (_accountGate) _rejectedAccountCandidates.Add(account);
        if (clearSaved) ClearSavedAccount();
    }

    private static bool IsValidAccountName(string account) =>
        !string.IsNullOrWhiteSpace(account) && account.Length <= 256 && !account.Any(char.IsControl);

    private void SaveAccount(string account)
    {
        account = account.Trim();
        if (!IsValidAccountName(account))
            throw new InvalidDataException("DepotDownloader returned an invalid Steam account name.");
        lock (_accountGate)
        {
            Directory.CreateDirectory(_installDirectory);
            var tmp = _accountPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, account);
                File.Move(tmp, _accountPath, overwrite: true);
                _rejectedAccountCandidates.Remove(account);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private void ClearSavedAccount()
    {
        lock (_accountGate)
        {
            try { if (File.Exists(_accountPath)) File.Delete(_accountPath); } catch { }
        }
    }

    private static void TryKill(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CS2Clipper/2.1");
        return client;
    }

}
