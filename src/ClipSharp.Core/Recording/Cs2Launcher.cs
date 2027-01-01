using System.ComponentModel;
using System.Diagnostics;

namespace ClipSharp.Core.Recording;

/// <summary>
/// Starts the render CS2 process, either directly or through HLAE (advancedfx), whose
/// mirv_panorama command restyles HUD panels at runtime without touching any game file.
/// Every launch must carry -insecure: HLAE injects into the process.
/// </summary>
internal static class Cs2Launcher
{
    private static readonly TimeSpan HookedStartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Hides the spectated player's name/weapon bar and avatar (two sibling panels), leaving the
    /// health, ammo and team emblem of the live HUD. Applies only to panels that already exist, so
    /// it has to be sent again after each demo load. Plain CS2 ignores it as an unknown command.
    /// </summary>
    internal static readonly IReadOnlyList<string> HideSpectatorPanelCommands =
    [
        "mirv_panorama panelStyle panelId=jsHudSpecplayer__Bg opacity=0",
        "mirv_panorama panelStyle panelCssClass=HudSpecplayer__Avatar opacity=0",
    ];

    internal static bool IsLiveInstall(string csgoDir) =>
        Path.GetFullPath(csgoDir).Replace('\\', '/').Contains("steamapps/common/counter-strike global offensive", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CS2 animates its interface (end-of-match cards, killfeed, round banners) by the wall clock, while
    /// startmovie writes frames as fast as the PC can render them. At 44 frames a second into a 120 FPS
    /// movie the interface plays 2.7x too fast. HLAE can drive that clock by movie frames instead; it only
    /// does so by itself for its own recorder, so it has to be told the frame rate here.
    /// </summary>
    internal static IEnumerable<string> UiClockCommands(int movieFps) =>
        [FormattableString.Invariant($"mirv_fix time framerate {movieFps}"), "mirv_fix time mode user"];

    /// <summary>
    /// HLAE to launch through for these settings, or null for a plain launch. HLAE only follows the
    /// current game build, so saved older versions always launch plain.
    /// </summary>
    internal static string? ResolveHlae(
        bool hideSpectatorPanel, string csgoDir, string? hlaeExe, Action<string>? log, string? buildHlaeExe = null)
    {
        if (!hideSpectatorPanel) return null;
        if (!IsLiveInstall(csgoDir))
        {
            // A saved CS2 version has its own HLAE, matched to it.
            if (buildHlaeExe != null) return buildHlaeExe;
            log?.Invoke("No HLAE matches this saved CS2 version, so the spectator bar stays visible and no ReShade look is applied.");
            return null;
        }
        if (string.IsNullOrEmpty(hlaeExe))
        {
            log?.Invoke("HLAE isn't installed, so the spectator bar stays visible in this clip. Install HLAE in Setup.");
            return null;
        }
        return hlaeExe;
    }

    internal static ProcessStartInfo BuildStartInfo(
        string cs2Exe, IReadOnlyList<string> args, string? hlaeExe, string? settingsDir = null, string? reShadeDll = null)
    {
        if (!args.Contains("-insecure"))
            throw new InvalidOperationException("Refusing to launch CS2 for recording without -insecure.");

        if (hlaeExe == null)
        {
            var direct = new ProcessStartInfo(cs2Exe)
            {
                WorkingDirectory = Path.GetDirectoryName(cs2Exe)!,
                UseShellExecute = false,
            };
            foreach (var a in args) direct.ArgumentList.Add(a);
            UseSettings(direct, settingsDir);
            return direct;
        }

        var hlaeDir = Path.GetDirectoryName(hlaeExe)!;
        var hooked = new ProcessStartInfo(hlaeExe) { WorkingDirectory = hlaeDir, UseShellExecute = false };
        foreach (var a in new[]
                 {
                     "-customLoader", "-noGui", "-autoStart",
                     "-hookDllPath", Path.Combine(hlaeDir, "x64", "AfxHookSource2.dll"),
                     "-programPath", cs2Exe,
                     "-cmdLine", string.Join(' ', args),
                 })
            hooked.ArgumentList.Add(a);
        if (reShadeDll != null) // injected after the HLAE hook
        {
            var at = hooked.ArgumentList.IndexOf("-programPath");
            hooked.ArgumentList.Insert(at, reShadeDll);
            hooked.ArgumentList.Insert(at, "-hookDllPath");
        }
        hooked.Environment["SteamAppId"] = "730";
        UseSettings(hooked, settingsDir); // cs2.exe inherits it from HLAE
        return hooked;
    }

    private static void UseSettings(ProcessStartInfo psi, string? settingsDir)
    {
        if (settingsDir != null) psi.Environment["USRLOCALCSGO"] = settingsDir;
    }

    internal static async Task<Process> StartAsync(
        string cs2Exe, IReadOnlyList<string> args, string? hlaeExe, CancellationToken ct, string? settingsDir = null,
        string? reShadeDll = null)
    {
        var psi = BuildStartInfo(cs2Exe, args, hlaeExe, settingsDir, reShadeDll);
        if (hlaeExe == null)
            return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cs2.exe.");

        // HLAE starts cs2.exe itself, so adopt the new process running from the exe we asked for.
        var before = FindRunning(cs2Exe, []);
        var known = before.Select(p => p.Id).ToHashSet();
        foreach (var p in before) p.Dispose();

        using var loader = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start HLAE.");
        var deadline = DateTime.UtcNow + HookedStartTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var found = FindRunning(cs2Exe, known);
            if (found.Count > 0)
            {
                foreach (var extra in found.Skip(1)) extra.Dispose();
                return found[0];
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("HLAE didn't start CS2. Update HLAE in Setup.");
    }

    private static List<Process> FindRunning(string cs2Exe, HashSet<int> exclude)
    {
        var target = Path.GetFullPath(cs2Exe);
        var matches = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(cs2Exe)))
        {
            var keep = false;
            try
            {
                // Opening the handle now keeps HasExited/ExitCode readable after CS2 closes.
                keep = !exclude.Contains(p.Id) &&
                       string.Equals(p.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase) &&
                       !p.SafeHandle.IsInvalid;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Still suspended for injection, or already gone; the caller polls again.
            }
            if (keep) matches.Add(p);
            else p.Dispose();
        }
        return matches;
    }
}
