using Avalonia;
using ClipSharp.Core.Data;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This build of ClipSharp is for Linux. Use the Windows app instead.");
            return 1;
        }

        if (args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelftest();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static int RunSelftest()
    {
        try
        {
            var appData = SteamEnvironment.GetAppDataDir(create: false);
            var steam = SteamEnvironment.FindSteamPath();
            using var db = new MatchLedgerStore(Path.Combine(Path.GetTempPath(), $"clipsharp_av_test_{Guid.NewGuid():N}.db"));
            var matches = db.ListMatches(limit: 5);
            Console.WriteLine($"CLIP_AVALONIA_SELFTEST_OK os={(OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsWindows() ? "win" : "other")} steam_found={steam != null} matches={matches.Count} db_dir_exists={Directory.Exists(appData)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CLIP_AVALONIA_SELFTEST_FAIL: {ex}");
            return 1;
        }
    }
}
