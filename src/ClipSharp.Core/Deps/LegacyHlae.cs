using System.IO.Compression;
using System.Text.RegularExpressions;

namespace ClipSharp.Core.Deps;

/// <summary>
/// HLAE only works with the CS2 it was built for, so each saved CS2 version keeps its own copy,
/// under <c>deps/hlae-builds/&lt;version&gt;</c>.
/// </summary>
public static class LegacyHlae
{
    public sealed record Release(string Url, string Sha256);

    private const string Base = "https://github.com/advancedfx/advancedfx/releases/download/";

    // Versions saved before ClipSharp kept HLAE itself. Pinned: these are injected into the game.
    public static Release? For(string? patchVersion) => patchVersion switch
    {
        "1.41.4.1" => new(Base + "v2.189.7/hlae_2_189_7.zip", "69ad01f1e0f51816a6359d44ffce6bcedf268f3a103ac8579a91583c4bb630bd"),
        "1.41.6.7" => new(Base + "v2.190.2/hlae_2_190_2.zip", "2594d7cfb452ad0cec250f3c5e60c3d7209276de297efd0df2fa7ec0e8c874fa"),
        "1.42.0.1" => new(Base + "v2.193.2/hlae_2_193_2.zip", "44eec643c4abbe2965b17a0b5e0a9afce5cb77f437b1907a5dd359c021e0dd86"),
        _ => null,
    };
}

public sealed partial class DependencyService
{
    private string? BuildHlaeDir(string? patchVersion) =>
        patchVersion is not null && PatchVersionRegex().IsMatch(patchVersion)
            ? Path.Combine(DepsRoot, "hlae-builds", patchVersion)
            : null;

    [GeneratedRegex(@"^\d+\.\d+\.\d+\.\d+$")]
    private static partial Regex PatchVersionRegex();

    /// <summary>HLAE.exe kept for that CS2 version, or null.</summary>
    public string? FindHlaeForBuild(string? patchVersion)
    {
        if (BuildHlaeDir(patchVersion) is not { } dir) return null;
        var exe = Path.Combine(dir, "HLAE.exe");
        return IsUsableHlae(exe) ? exe : null;
    }

    /// <summary>Keeps a copy of the installed HLAE, which just worked with this CS2 version.</summary>
    public void KeepHlaeFor(string? patchVersion)
    {
        if (BuildHlaeDir(patchVersion) is not { } dir || FindHlaeForBuild(patchVersion) != null) return;
        if (FindHlae() is not { } installed) return;
        var source = Path.GetDirectoryName(installed)!;
        try
        {
            var staging = dir + ".new";
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(staging, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(staging, dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The HLAE for a saved CS2 version, downloading its pinned release the first time.</summary>
    public async Task<string?> GetHlaeForBuildAsync(string? patchVersion, Action<string>? log, CancellationToken ct = default)
    {
        if (FindHlaeForBuild(patchVersion) is { } kept) return kept;
        if (LegacyHlae.For(patchVersion) is not { } release || BuildHlaeDir(patchVersion) is not { } dir) return null;

        var staging = dir + ".new";
        var zip = dir + ".zip";
        try
        {
            log?.Invoke($"Downloading the HLAE release for CS2 {patchVersion}...");
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            var bytes = await Http.GetByteArrayAsync(release.Url, ct);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!sha.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The download doesn't match its pinned SHA-256, so it wasn't installed.");
            await File.WriteAllBytesAsync(zip, bytes, ct);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            ZipFile.ExtractToDirectory(zip, staging);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(staging, dir);
            return FindHlaeForBuild(patchVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException
                                      or UnauthorizedAccessException or InvalidDataException)
        {
            // A clip without the extras beats no clip.
            log?.Invoke($"Couldn't get HLAE for CS2 {patchVersion}: {ex.Message}");
            return null;
        }
        finally
        {
            try { if (File.Exists(zip)) File.Delete(zip); } catch (IOException) { }
        }
    }
}
