using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.App;

/// <summary>
/// Extracts embedded native DLLs (WebView2Loader.dll, e_sqlite3.dll) into %LOCALAPPDATA%\CS2Clipper\native\
/// and preloads them before SQLite or WebView2 runs — enabling a true 1-file Native AOT executable.
/// </summary>
internal static class NativeBootstrap
{
    private static bool _initialized;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    public static void Init()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            var nativeDir = Path.Combine(SteamEnvironment.GetAppDataDir(), "native");
            Directory.CreateDirectory(nativeDir);

            var asm = typeof(NativeBootstrap).Assembly;
            foreach (var fileName in new[] { "WebView2Loader.dll", "e_sqlite3.dll" })
            {
                var resName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.Replace('\\', '/').Equals($"native/{fileName}", StringComparison.OrdinalIgnoreCase));
                if (resName == null) continue;

                using var s = asm.GetManifestResourceStream(resName);
                if (s == null) continue;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var bytes = ms.ToArray();

                var dstPath = Path.Combine(nativeDir, fileName);
                var stampPath = dstPath + ".sha";
                var sha = Convert.ToHexString(SHA256.HashData(bytes));
                bool needWrite = !File.Exists(dstPath) ||
                                 new FileInfo(dstPath).Length != bytes.Length ||
                                 !File.Exists(stampPath) ||
                                 File.ReadAllText(stampPath).Trim() != sha;
                if (needWrite)
                {
                    try
                    {
                        File.WriteAllBytes(dstPath, bytes);
                        File.WriteAllText(stampPath, sha);
                    }
                    catch (Exception ex) { SafeLog.Warn($"NativeBootstrap: failed to write {fileName}: {ex.Message}"); }
                }

                try { NativeLibrary.Load(dstPath); }
                catch (Exception ex) { SafeLog.Warn($"NativeBootstrap: preload of {fileName} failed: {ex.Message}"); }
            }

            SetDllDirectoryW(nativeDir);
        }
        catch (Exception ex)
        {
            // Bootstrap runs before the window exists; a failure here must be logged and
            // degrade gracefully (WebView2 init reports its own error UI) rather than
            // escaping Main as an unhandled exception.
            SafeLog.Error("NativeBootstrap.Init failed", ex);
        }
    }
}
