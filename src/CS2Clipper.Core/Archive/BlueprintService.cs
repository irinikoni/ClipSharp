using System.Text.Json;
using CS2Clipper.Core.Config;

namespace CS2Clipper.Core.Archive;

public sealed class BlueprintService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly string _localDir;
    private readonly Func<IEnumerable<(string Name, string Json)>>? _embeddedLoader;

    public BlueprintService(string? localDir = null, Func<IEnumerable<(string Name, string Json)>>? embeddedLoader = null)
    {
        _localDir = localDir ?? Path.Combine(AppContext.BaseDirectory, "blueprints");
        _embeddedLoader = embeddedLoader;
    }

    public List<LegacyPackBlueprint> LoadAll(string archiveRoot)
    {
        var cacheDir = Path.Combine(archiveRoot, "blueprints");
        var byId = new Dictionary<string, LegacyPackBlueprint>(StringComparer.OrdinalIgnoreCase);

        if (_embeddedLoader != null)
        {
            foreach (var (_, json) in _embeddedLoader())
            {
                try
                {
                    var bp = JsonSerializer.Deserialize(json, CoreJsonContext.Default.LegacyPackBlueprint);
                    if (bp != null && !string.IsNullOrWhiteSpace(bp.PackId))
                        byId[bp.PackId] = bp;
                }
                catch { }
            }
        }

        foreach (var dir in new[] { _localDir, cacheDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var fp in Directory.EnumerateFiles(dir, "pack_*.json"))
            {
                try
                {
                    var bp = JsonSerializer.Deserialize(File.ReadAllText(fp), CoreJsonContext.Default.LegacyPackBlueprint);
                    if (bp != null && !string.IsNullOrWhiteSpace(bp.PackId))
                        byId[bp.PackId] = bp;
                }
                catch { }
            }
        }

        return byId.Values.OrderByDescending(b => b.PackId).ToList();
    }

    public async Task<int> RefreshFromRemoteAsync(string remoteBaseUrl, string archiveRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteBaseUrl)) return 0;
        if (!Uri.TryCreate(remoteBaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Remote blueprint base URL must use HTTPS.");

        var cacheDir = Path.Combine(archiveRoot, "blueprints");
        Directory.CreateDirectory(cacheDir);
        int updated = 0;

        foreach (var id in new[] { "2026", "2025", "2024" })
        {
            var url = $"{remoteBaseUrl.TrimEnd('/')}/pack_{id}.json";
            try
            {
                var json = await Http.GetStringAsync(url, ct);
                var bp = JsonSerializer.Deserialize(json, CoreJsonContext.Default.LegacyPackBlueprint);
                if (bp != null && !string.IsNullOrWhiteSpace(bp.PackId))
                {
                    await File.WriteAllTextAsync(Path.Combine(cacheDir, $"pack_{id}.json"), json, ct);
                    updated++;
                }
            }
            catch { }
        }
        return updated;
    }
}
