using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

public sealed partial class MainWindow
{
    private void UpdateTaskbar()
    {
        var snap = _bridge.GetRenderSnapshot();
        if (snap.Running && snap.TotalJobs > 0)
        {
            int done = snap.Jobs.Count(j => j.Status is "done" or "failed" or "cancelled");
            int pct = Math.Min(100, (int)(((done + 0.35) / snap.TotalJobs) * 100));
            bool hasErr = snap.Jobs.Any(j => j.Status == "failed");
            TaskbarProgress.SetProgress(_hwnd, pct, hasErr);
        }
        else
        {
            TaskbarProgress.Clear(_hwnd);
        }
    }

    private void SaveWindowBounds()
    {
        try
        {
            var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(_hwnd, ref wp))
            {
                int w = wp.rcNormalPosition.right - wp.rcNormalPosition.left;
                int h = wp.rcNormalPosition.bottom - wp.rcNormalPosition.top;
                if (w >= 900 && h >= 550)
                    _bridge.SaveWindowBounds(wp.rcNormalPosition.left, wp.rcNormalPosition.top, w, h);
            }
        }
        catch { }
    }

    private unsafe void AddTrayIcon()
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = _iconSmall,
        };
        CopyFixed("ClipSharp", nid.szTip, 128);
        _trayAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void ShowNotification(string title, string body)
    {
        PostUi(() => ShowNotificationOnUi(title, body));
    }

    private unsafe void ShowNotificationOnUi(string title, string body)
    {
        if (!_trayAdded) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_INFO,
            dwInfoFlags = NIIF_INFO,
            uTimeoutOrVersion = 5000,
        };
        CopyFixed(title, nid.szInfoTitle, 64);
        CopyFixed(body, nid.szInfo, 256);
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        var nid = new NOTIFYICONDATAW { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = _hwnd, uID = 1 };
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        _trayAdded = false;
    }

    private static unsafe void CopyFixed(string src, char* dst, int maxChars)
    {
        int n = Math.Min(src.Length, maxChars - 1);
        for (int i = 0; i < n; i++) dst[i] = src[i];
        dst[n] = '\0';
    }

    public static IEnumerable<(string Name, string Json)> LoadEmbeddedBlueprints()
    {
        var asm = typeof(MainWindow).Assembly;
        foreach (var resName in asm.GetManifestResourceNames())
        {
            var norm = resName.Replace('\\', '/');
            if (!norm.StartsWith("blueprints/", StringComparison.OrdinalIgnoreCase) || !norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;
            using var s = asm.GetManifestResourceStream(resName);
            if (s == null) continue;
            using var sr = new StreamReader(s);
            yield return (Path.GetFileName(norm), sr.ReadToEnd());
        }
    }

    private static string ResolveWwwrootDir()
    {
        var dstDir = Path.Combine(SteamEnvironment.GetAppDataDir(), "wwwroot");
        var stampPath = Path.Combine(dstDir, ".stamp");

        try
        {
            var asm = typeof(MainWindow).Assembly;
            var resNames = asm.GetManifestResourceNames()
                .Where(n => n.Replace('\\', '/').StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var payloads = new List<(string Rel, byte[] Bytes)>(resNames.Count);
            foreach (var resName in resNames)
            {
                var norm = resName.Replace('\\', '/');
                var rel = norm["wwwroot/".Length..].Replace('/', Path.DirectorySeparatorChar);
                using var s = asm.GetManifestResourceStream(resName);
                if (s == null) continue;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var b = ms.ToArray();
                sha.AppendData(Encoding.UTF8.GetBytes(rel));
                sha.AppendData(b);
                payloads.Add((rel, b));
            }
            var stamp = Convert.ToHexString(sha.GetHashAndReset());

            if (File.Exists(stampPath) && File.ReadAllText(stampPath).Trim() == stamp &&
                File.Exists(Path.Combine(dstDir, "index.html")))
                return dstDir;

            Directory.CreateDirectory(dstDir);
            foreach (var (rel, b) in payloads)
            {
                var outPath = Path.Combine(dstDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, b);
            }
            File.WriteAllText(stampPath, stamp);
        }
        catch (Exception ex)
        {
            AppLog.Error("Failed to extract embedded wwwroot resources", ex);
        }
        return dstDir;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _uiShutdownCts.Cancel(); } catch { }
        try { _showWaitHandle?.Unregister(null); } catch { }
        _showWaitHandle = null;
        try { _actionReadyWaitHandle?.Unregister(null); } catch { }
        _actionReadyWaitHandle = null;
        SuiteBridge.DeletePointerIfOwned();
        try { RemoveTrayIcon(); }
        catch (Exception ex) { SafeLog.Error("Tray disposal failed", ex); }
        DisposeWebView();
        try
        {
            // A confirmed force close must not reintroduce a synchronous wait for the very
            // worker that was stuck. Normal close has already awaited the same disposal task.
            if (_forceCloseConfirmed) _ = _bridge.DisposeAsync();
            else _bridge.Dispose();
        }
        catch (Exception ex) { SafeLog.Error("Bridge disposal failed", ex); }
        finally
        {
            try { _uiShutdownCts.Dispose(); } catch { }
            _active = null;
        }
    }
}
