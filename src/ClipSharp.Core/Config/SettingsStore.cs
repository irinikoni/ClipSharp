using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Config;

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private AppSettings _current;

    public bool IsFirstRun { get; }

    /// <summary>True when settings.json could not be read. The original is kept as settings.json.bad.</summary>
    public bool RecoveredFromCorruptFile { get; private set; }

    public AppSettings Current
    {
        get { lock (_gate) return _current; }
    }

    public SettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(SteamEnvironment.GetAppDataDir(), "settings.json");
        IsFirstRun = !File.Exists(_path);
        _current = LoadCore();
    }

    public AppSettings Load()
    {
        lock (_gate)
            return LoadCore();
    }

    // Caller must hold _gate. Reads are serialized with saves so a read never observes a
    // half-written file (writes go to a unique temp file + atomic rename anyway).
    private AppSettings LoadCore()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(_path), CoreJsonContext.Default.AppSettings);
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OutputDir))
                        loaded.OutputDir = AppSettings.DefaultOutputDir();
                    return loaded;
                }
            }
        }
        catch (JsonException)
        {
            // The next save would overwrite the file, so keep a copy the user can repair.
            RecoveredFromCorruptFile = true;
            try { File.Copy(_path, _path + ".bad", overwrite: true); } catch { }
        }
        catch { }
        return new AppSettings();
    }

    public AppSettings Save(AppSettings updated)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(updated.OutputDir))
                updated.OutputDir = AppSettings.DefaultOutputDir();

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            // Unique temp file per save: concurrent callers can never share or interleave one
            // temp target. The final same-volume rename is atomic, so readers only ever see
            // the previous or the new complete file, and serialized saves never lose an update.
            var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(updated, CoreJsonIndentedContext.Default.AppSettings));
                File.Move(tmp, _path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }

            _current = updated.Clone();
            return _current;
        }
    }

    public AppSettings Reset(bool preservePaths = true)
    {
        lock (_gate)
        {
            var fresh = new AppSettings();
            if (preservePaths)
            {
                var cur = _current;
                fresh.OutputDir = cur.OutputDir;
                fresh.CsgoDirOverride = cur.CsgoDirOverride;
                fresh.ArchiveRoot = cur.ArchiveRoot;
                fresh.ExtraArchivedBuilds = cur.ExtraArchivedBuilds.ToList();
                fresh.ProxyUrl = cur.ProxyUrl;
                fresh.BlueprintRemoteBaseUrl = cur.BlueprintRemoteBaseUrl;
                fresh.HighlightNudges = new(cur.HighlightNudges, StringComparer.OrdinalIgnoreCase);
                fresh.WindowLeft = cur.WindowLeft;
                fresh.WindowTop = cur.WindowTop;
                fresh.WindowWidth = cur.WindowWidth;
                fresh.WindowHeight = cur.WindowHeight;
            }
            return Save(fresh); // lock is re-entrant for this thread
        }
    }

    public static AppSettings MergeJson(AppSettings current, JsonElement patch)
    {
        var node = JsonSerializer.SerializeToNode(current, CoreJsonContext.Default.AppSettings)!.AsObject();
        if (patch.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in patch.EnumerateObject())
                node[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }
        return JsonSerializer.Deserialize(node.ToJsonString(), CoreJsonContext.Default.AppSettings) ?? current.Clone();
    }
}
