using System.Globalization;
using System.Text.RegularExpressions;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

/// <summary>Parses the text manifests emitted by DepotDownloader's -manifest-only mode.</summary>
public static partial class DepotManifestParser
{
    private const int DirectoryFlag = 64;

    /// <summary>Valve's all-zeros SHA-1 sentinel for size-0 placeholder entries.</summary>
    private const string ZeroSha1Sentinel = "0000000000000000000000000000000000000000";

    /// <summary>Canonical SHA-1 of empty content; the real hash a size-0 file must verify against.</summary>
    private const string EmptyFileSha1 = "da39a3ee5e6b4b0d3255bfef95601890afd80709";

    public static DepotManifestSet Parse(string manifestDirectory, IEnumerable<string>? outputLines = null)
    {
        var root = PathSafety.FullPath(manifestDirectory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Depot manifest directory not found: {root}");

        var manifests = new Dictionary<uint, (ulong ManifestId, string Path)>();
        foreach (var path in Directory.EnumerateFiles(root, "manifest_*.txt", SearchOption.TopDirectoryOnly))
        {
            var match = ManifestFileNameRegex().Match(Path.GetFileName(path));
            if (!match.Success ||
                !uint.TryParse(match.Groups["depot"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var depotId) ||
                !ulong.TryParse(match.Groups["manifest"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var manifestId))
                continue;
            manifests[depotId] = (manifestId, path);
        }

        if (manifests.Count == 0)
            throw new InvalidDataException("DepotDownloader did not produce any readable manifest_*.txt files.");

        var orderedIds = ParseDepotOrder(outputLines ?? [])
            .Where(manifests.ContainsKey)
            .Distinct()
            .ToList();
        orderedIds.AddRange(manifests.Keys.Where(id => !orderedIds.Contains(id)).Order());

        var depots = orderedIds.Select(id => new DepotManifestDescriptor(id, manifests[id].ManifestId)).ToList();
        var filesByPath = new Dictionary<string, DepotManifestFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var depot in depots)
        {
            // DepotDownloader uses last-depot-wins when several depots claim one path in a
            // shared -dir. Preserve that exact rule rather than silently choosing a winner.
            foreach (var file in ParseFile(manifests[depot.DepotId].Path, depot))
                filesByPath[file.RelativePath] = file;
        }

        if (filesByPath.Count == 0)
            throw new InvalidDataException("The downloaded depot manifests contained no files.");

        return new DepotManifestSet
        {
            Depots = depots,
            Files = filesByPath.Values.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    public static IEnumerable<uint> ParseDepotOrder(IEnumerable<string> outputLines)
    {
        foreach (var line in outputLines)
        {
            var match = ProcessingDepotRegex().Match(line);
            if (match.Success && uint.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                yield return id;
        }
    }

    private static IEnumerable<DepotManifestFile> ParseFile(string path, DepotManifestDescriptor depot)
    {
        foreach (var rawLine in File.ReadLines(path))
        {
            var match = ManifestEntryRegex().Match(rawLine);
            if (!match.Success) continue;

            if (!long.TryParse(match.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0)
                throw new InvalidDataException($"Invalid file size in depot manifest '{path}'.");
            var flags = int.Parse(match.Groups["flags"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if ((flags & DirectoryFlag) != 0) continue;

            var relative = match.Groups["name"].Value.Replace('\\', '/');
            PathSafety.EnsureSafeRelativePath(relative);
            var sha = match.Groups["sha"].Value.ToLowerInvariant();
            // Valve emits size-0 placeholder entries (e.g. game/csgo/import_scripts/utils/__init__.py
            // in depot 2347779) with an all-zeros SHA-1 sentinel instead of the real empty-file hash.
            // No content can ever hash to all zeros, so normalize the sentinel to the canonical
            // empty-file SHA-1; a corrupt non-empty entry still fails verification fail-closed.
            if (size == 0 && sha == ZeroSha1Sentinel)
                sha = EmptyFileSha1;
            yield return new DepotManifestFile(relative, size, sha, flags, depot.DepotId, depot.ManifestId);
        }
    }

    [GeneratedRegex(@"^manifest_(?<depot>[0-9]+)_(?<manifest>[0-9]+)\.txt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ManifestFileNameRegex();

    [GeneratedRegex(@"^Processing depot (?<depot>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProcessingDepotRegex();

    [GeneratedRegex(@"^\s*(?<size>[0-9]+)\s+(?<chunks>[0-9]+)\s+(?<sha>[0-9a-fA-F]{40})\s+(?<flags>[0-9a-fA-F]+)\s+(?<name>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestEntryRegex();
}
