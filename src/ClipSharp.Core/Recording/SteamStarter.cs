using System.Diagnostics;
using ClipSharp.Core.Win32;
using Microsoft.Win32;

namespace ClipSharp.Core.Recording;

/// <summary>CS2 stops with a fatal error when Steam is closed, so rendering starts Steam first.</summary>
public static class SteamStarter
{
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromSeconds(90);

    public static Task EnsureReadyAsync(Action<string>? log, CancellationToken ct) =>
        EnsureReadyAsync(SteamEnvironment.IsSteamRunning, IsSignedIn, Start, log, SignInTimeout, TimeSpan.FromMilliseconds(500), ct);

    internal static async Task EnsureReadyAsync(
        Func<bool> isRunning, Func<bool> isSignedIn, Action start, Action<string>? log, TimeSpan timeout, TimeSpan poll, CancellationToken ct)
    {
        bool wasRunning = isRunning();
        if (wasRunning && isSignedIn()) return;
        if (!wasRunning)
        {
            log?.Invoke("Starting Steam, CS2 needs it...");
            start();
        }

        var clock = Stopwatch.StartNew();
        while (!isRunning() || !isSignedIn())
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > timeout)
                throw new InvalidOperationException("Steam isn't signed in. Open Steam, sign in, then render again.");
            await Task.Delay(poll, ct).ConfigureAwait(false);
        }
        // Signed in is written a moment before Steam accepts games.
        if (!wasRunning) await Task.Delay(poll * 6, ct).ConfigureAwait(false);
    }

    private static bool IsSignedIn()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
        return key?.GetValue("ActiveUser") is int user && user != 0;
    }

    private static void Start()
    {
        var dir = SteamEnvironment.FindSteamPath();
        if (OperatingSystem.IsWindows())
        {
            var exe = dir == null ? null : Path.Combine(dir, "steam.exe");
            if (exe == null || !File.Exists(exe))
                throw new InvalidOperationException("Steam isn't running. Start Steam, then render again.");
            using var p = Process.Start(new ProcessStartInfo(exe, "-silent") { UseShellExecute = false, WorkingDirectory = dir });
            return;
        }

        var steamSh = dir == null ? null : Path.Combine(dir, "steam.sh");
        var cmd = steamSh != null && File.Exists(steamSh) ? steamSh : "steam";
        var psi = new ProcessStartInfo(cmd, "-silent") { UseShellExecute = false };
        if (dir != null && Directory.Exists(dir)) psi.WorkingDirectory = dir;
        using var lp = Process.Start(psi);
    }
}
