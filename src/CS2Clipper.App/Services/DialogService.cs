using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Diagnostics;

namespace CS2Clipper.App;

/// <summary>Owns native folder/demo pickers and drag-drop demo intake.</summary>
internal sealed class DialogService
{
    private readonly ScanService _scan;
    private readonly Func<IntPtr> _getHwnd;
    private readonly Func<Func<string?>, string?> _invokeUiString;

    internal DialogService(
        ScanService scan,
        Func<IntPtr> getHwnd,
        Func<Func<string?>, string?> invokeUiString)
    {
        _scan = scan;
        _getHwnd = getHwnd;
        _invokeUiString = invokeUiString;
    }

    internal async Task<JsonObject> BrowseAsync(JsonElement args)
    {
        var mode = args.TryGetProperty("mode", out var m) ? m.GetString() ?? "folder" : "folder";
        var initial = args.TryGetProperty("initial_dir", out var d) ? d.GetString() : null;

        if (mode == "demo")
        {
            var joined = _invokeUiString(() =>
            {
                var files = NativeDialogs.PickDemoFiles(_getHwnd());
                return files.Length > 0 ? string.Join("\n", files) : null;
            });
            var added = new List<string>();
            int skipped = 0;
            if (!string.IsNullOrEmpty(joined))
            {
                foreach (var raw in joined.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    try { added.AddRange(await DemoTriageService.ExtractDemoIfCompressedAsync(raw)); }
                    catch (Exception ex) { skipped++; AppLog.Warn($"Skipped selected demo '{raw}': {ex.Message}"); }
                }
            }
            if (added.Count > 0)
            {
                added = _scan.AddExtraDemos(added);
                _scan.StartScan(default);
            }
            var arr = new JsonArray();
            foreach (var p in added) IpcJson.AddStr(arr, p);
            return new JsonObject { ["result"] = arr, ["skipped"] = skipped };
        }

        var folder = _invokeUiString(() =>
        {
            if (mode == "csgo")
            {
                var picked = NativeDialogs.PickFolder(_getHwnd(), initial, "Select CS2 game/csgo folder");
                if (string.IsNullOrWhiteSpace(picked)) return null;
                // Return the canonical game/csgo directory when the pick is recognizable
                // (CS2 root, game folder, or csgo folder) so the csgo_dir_override saved by
                // the UI resolves cleanly; fall back to the raw pick otherwise.
                return CasPoolManager.ResolveCs2CsgoDir(picked)
                    ?? CasPoolManager.ResolveCs2CsgoDir(Path.Combine(picked, "csgo"))
                    ?? picked;
            }
            if (mode == "archive")
                return NativeDialogs.PickFolder(_getHwnd(), initial, "Select Archive Root Folder (Same NTFS Drive as CS2)");
            return NativeDialogs.PickFolder(_getHwnd(), initial, "Select Output Folder");
        });

        return new JsonObject { ["result"] = folder };
    }

    internal async Task<string> HandleDroppedFilesAsync(string[] paths)
    {
        try
        {
            var added = new List<string>();
            int skipped = 0;
            foreach (var raw in paths)
            {
                if (!File.Exists(raw)) continue;
                try
                {
                    var extracted = await DemoTriageService.ExtractDemoIfCompressedAsync(raw);
                    added.AddRange(extracted);
                }
                catch (Exception ex) { skipped++; AppLog.Warn($"Skipped dropped file '{raw}': {ex.Message}"); }
            }

            if (added.Count > 0)
            {
                added = _scan.AddExtraDemos(added);
                _scan.StartScan(default);
            }
            return new JsonObject { ["event_type"] = "files_dropped", ["added"] = added.Count, ["skipped"] = skipped }.ToJsonString();
        }
        catch (Exception ex)
        {
            AppLog.Error("Drag-drop failed", ex);
            return new JsonObject { ["event_type"] = "files_dropped", ["added"] = 0, ["error"] = ex.Message }.ToJsonString();
        }
    }
}
