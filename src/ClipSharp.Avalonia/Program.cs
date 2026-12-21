using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using ClipSharp.Core.Data;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

internal static class Program
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
            BootstrapNativeDlls();

        if (args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelftest();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
#if AV_WIN32_ONLY
            .UseWin32()
            .UseSkia()
#else
            .UsePlatformDetect()
#endif
            .LogToTrace();

    private static void BootstrapNativeDlls()
    {
        try
        {
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var nativeDir = Path.Combine(localApp, "CSharpSuite", "native", "win-x64");
            Directory.CreateDirectory(nativeDir);
            var asm = typeof(Program).Assembly;
            string[] dlls = ["e_sqlite3.dll", "libHarfBuzzSharp.dll", "libSkiaSharp.dll", "av_libglesv2.dll"];
            var verStampPath = Path.Combine(nativeDir, ".clipsharp.ver");
            var verStamp = typeof(Program).Assembly.ManifestModule.ModuleVersionId.ToString("N");
            bool allPresent = File.Exists(verStampPath) &&
                              File.ReadAllText(verStampPath).Trim() == verStamp &&
                              dlls.All(f => File.Exists(Path.Combine(nativeDir, f)));
            if (allPresent)
            {
                File.WriteAllText(verStampPath, verStamp);
            SetDllDirectoryW(nativeDir);
                return;
            }
            foreach (var fileName in dlls)
            {
                var resName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.Replace('\\', '/').Equals($"native/{fileName}.br", StringComparison.OrdinalIgnoreCase));
                if (resName == null) continue;
                using var res = asm.GetManifestResourceStream(resName);
                if (res == null) continue;
                using var br = new BrotliStream(res, CompressionMode.Decompress);
                using var ms = new MemoryStream();
                br.CopyTo(ms);
                var bytes = ms.ToArray();
                var dst = Path.Combine(nativeDir, fileName);
                var stamp = dst + ".sha";
                var sha = Convert.ToHexString(SHA256.HashData(bytes));
                bool needWrite = !File.Exists(dst) ||
                                 new FileInfo(dst).Length != bytes.Length ||
                                 !File.Exists(stamp) ||
                                 File.ReadAllText(stamp).Trim() != sha;
                if (needWrite)
                {
                    var tmp = dst + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, bytes);
                        File.Move(tmp, dst, overwrite: true);
                        File.WriteAllText(stamp, sha);
                    }
                    catch { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
                }
                try { NativeLibrary.Load(dst); } catch { }
            }
            File.WriteAllText(verStampPath, verStamp);
            SetDllDirectoryW(nativeDir);
        }
        catch { }
    }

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
