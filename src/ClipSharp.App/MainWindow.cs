using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// Zero-WinForms, Native-AOT-safe Win32 window host with Shell_NotifyIconW tray notifications,
/// ITaskbarList3 progress, persistent bounds, and WebView2Host virtual-host mapping.
/// </summary>
public sealed partial class MainWindow : IDisposable
{
    private const string WindowClassName = "ClipSharpMainWindow";
    private const string AppHost = "app.clipsharp.local";
    internal const string VideosHost = "videos.clipsharp.local";
    internal const string ThumbsHost = "thumbs.clipsharp.local";

    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_VISIBLE = 0x10000000;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_MINIMIZE = 6;
    private const int SW_MAXIMIZE = 3;
    private const int SW_RESTORE = 9;
    private const int WM_DESTROY = 0x0002;
    private const int WM_SIZE = 0x0005;
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_SETFOCUS = 0x0007;
    private const int WM_CLOSE = 0x0010;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_TIMER = 0x0113;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_APP_DISPATCH = 0x8001;
    private const int WM_APP_FOCUS_WEBVIEW = 0x8002;
    private const int WM_APP_SHOW_UI = 0x8003;
    private const int WM_APP_TRAY = 0x8004;
    private const int HTCAPTION = 2;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);
    private const int COLOR_WINDOW = 5;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private const uint SM_CXVIRTUALSCREEN = 78;
    private const uint SM_CYVIRTUALSCREEN = 79;
    private const uint SM_XVIRTUALSCREEN = 76;
    private const uint SM_YVIRTUALSCREEN = 77;
    private const int IDI_APPLICATION = 32512;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint IDM_TRAY_OPEN = 1001;
    private const uint IDM_TRAY_SYNC = 1002;
    private const uint IDM_TRAY_EXIT = 1003;
    private const uint IDM_TRAY_CLOSE_CS2 = 1004;
    private const int VK_LBUTTON = 0x01;
    private const uint WM_NULL = 0x0000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0;
        public RECT rgrc1;
        public RECT rgrc2;
        public IntPtr lppos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    private static MainWindow? _active;
    private readonly IpcBridge _bridge;
    private readonly bool _startHidden;
    private readonly EventWaitHandle? _showWindowEvent;
    private readonly EventWaitHandle? _actionReadyEvent;
    private RegisteredWaitHandle? _showWaitHandle;
    private RegisteredWaitHandle? _actionReadyWaitHandle;
    private readonly Queue<SuiteActionDto> _pendingSuiteActions = new();
    private readonly object _suiteGate = new();
    private bool _webViewReadyForSuite;
    private WebView2Host? _webView;
    private readonly ConcurrentQueue<Action> _uiQueue = new();
    private readonly CancellationTokenSource _uiShutdownCts = new();
    private readonly int _uiThreadId;
    private IntPtr _hwnd;
    private IntPtr _iconLarge;
    private IntPtr _iconSmall;
    private bool _trayAdded;
    private bool _exitRequested;
    private bool _windowVisible;
    private bool _notifiedBackgroundOnce;
    private string? _mappedOutputDir;
    private bool _disposed;
    private bool _closeInProgress;
    private bool _forceCloseRequested;
    private bool _forceCloseConfirmed;
    private bool _focusMoveInProgress;
    private bool _dpiChangeInProgress;

    public MainWindow(
        bool recoveredConfigWarning,
        bool startHidden = false,
        EventWaitHandle? showWindowEvent = null,
        EventWaitHandle? actionReadyEvent = null,
        SuiteActionDto? initialSuiteAction = null)
    {
        _active = this;
        _startHidden = startHidden;
        _showWindowEvent = showWindowEvent;
        _actionReadyEvent = actionReadyEvent;
        if (initialSuiteAction != null)
            _pendingSuiteActions.Enqueue(initialSuiteAction);
        _uiThreadId = Environment.CurrentManagedThreadId;
        _bridge = new IpcBridge(
            getHwnd: () => _hwnd,
            invokeUiString: InvokeUiString,
            closeWindow: () => PostUi(() => { if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }),
            onOutputDirChanged: dir => PostUi(() => UpdateVideosHostMapping(dir)),
            notify: ShowNotification,
            recoveredConfigWarning: recoveredConfigWarning,
            dragWindow: () => PostUi(BeginDragCaption),
            dragTopEdge: () => PostUi(() => BeginNonClientResize(HTTOP)),
            dragTopLeft: () => PostUi(() => BeginNonClientResize(HTTOPLEFT)),
            dragTopRight: () => PostUi(() => BeginNonClientResize(HTTOPRIGHT)),
            minimizeWindow: () => PostUi(() => { if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_MINIMIZE); }),
            minimizeToTray: () => PostUi(HideToBackground),
            toggleMaximizeWindow: () => PostUi(ToggleMaximize),
            isMaximized: () => _hwnd != IntPtr.Zero && IsZoomed(_hwnd),
            onSuiteReady: () => PostUi(OnWebViewSuiteReady));
    }

    public unsafe int Run()
    {
        var hInst = GetModuleHandleW(null);
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
            ExtractIconExW(exePath, 0, out _iconLarge, out _iconSmall, 1);
        if (_iconLarge == IntPtr.Zero)
            _iconLarge = LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION));
        if (_iconSmall == IntPtr.Zero)
            _iconSmall = _iconLarge;

        fixed (char* pClass = WindowClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = &WndProcStatic,
                hInstance = hInst,
                hIcon = _iconLarge,
                hIconSm = _iconSmall,
                hbrBackground = CreateSolidBrush(0x001F2933), // #33291F BGR
                lpszClassName = pClass,
            };
            RegisterClassExW(ref wc);
        }

        var s = _bridge.CurrentSettings;
        int w = Math.Max(980, s.WindowWidth);
        int h = Math.Max(620, s.WindowHeight);
        int x = CW_USEDEFAULT, y = CW_USEDEFAULT;

        if (s.WindowLeft.HasValue && s.WindowTop.HasValue)
        {
            int vx = GetSystemMetrics((int)SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics((int)SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics((int)SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics((int)SM_CYVIRTUALSCREEN);
            if (s.WindowLeft.Value >= vx - 16 && s.WindowLeft.Value < vx + vw - 100 &&
                s.WindowTop.Value >= vy - 16 && s.WindowTop.Value < vy + vh - 100)
            {
                x = s.WindowLeft.Value;
                y = s.WindowTop.Value;
            }
        }

        uint style = _startHidden ? WS_OVERLAPPEDWINDOW : (WS_OVERLAPPEDWINDOW | WS_VISIBLE);
        _hwnd = CreateWindowExW(0, WindowClassName, "ClipSharp", style,
            x, y, w, h, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            AppLog.Error("CreateWindowExW failed.");
            return 1;
        }

        ApplyDwmChrome(_hwnd);
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

        AddTrayIcon();
        if (!_startHidden)
            SetTimer(_hwnd, new IntPtr(1), 1000, IntPtr.Zero);

        if (_showWindowEvent != null)
        {
            _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                static (state, _) =>
                {
                    var win = (MainWindow)state!;
                    if (win._hwnd != IntPtr.Zero && !win._disposed)
                        PostMessageW(win._hwnd, WM_APP_SHOW_UI, IntPtr.Zero, IntPtr.Zero);
                },
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }

        if (_actionReadyEvent != null)
        {
            _actionReadyWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _actionReadyEvent,
                static (state, _) =>
                {
                    var win = (MainWindow)state!;
                    if (win._hwnd != IntPtr.Zero && !win._disposed)
                        win.PostUi(win.OnActionReadySignaled);
                },
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }

        SuiteBridge.WritePointer();

        if (_startHidden)
        {
            _windowVisible = false;
            AppLog.Info("Started in headless background mode (WebView2 not initialized).");
        }
        else
        {
            _windowVisible = true;
            ShowWindow(_hwnd, SW_SHOW);
            UpdateWindow(_hwnd);
            EnsureWebView();
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        Dispose();
        return 0;
    }

    private static void ApplyDwmChrome(IntPtr hwnd)
    {
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            // COLORREF is 0x00BBGGRR: #4A3C2E border, #281F17 caption
            int border = 0x002E3C4A;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
            int caption = 0x00171F28;
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        }
        catch { }
    }

    private static uint GetWindowDpiSafe(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? dpi : 96u;
        }
        catch { return 96u; }
    }

    private static int GetMetricForWindow(IntPtr hwnd, int index)
    {
        uint dpi = GetWindowDpiSafe(hwnd);
        try { return GetSystemMetricsForDpi(index, dpi); }
        catch { return GetSystemMetrics(index); }
    }

    private void BeginDragCaption()
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0) return;
        GetCursorPos(out var pt);
        var lParam = new IntPtr((pt.y << 16) | (pt.x & 0xFFFF));
        ReleaseCapture();
        SendMessageW(_hwnd, WM_NCLBUTTONDOWN, new IntPtr(HTCAPTION), lParam);
    }

    private void BeginNonClientResize(int hitTest)
    {
        if (_hwnd == IntPtr.Zero || _disposed || IsZoomed(_hwnd)) return;
        if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0) return;
        GetCursorPos(out var pt);
        var lParam = new IntPtr((pt.y << 16) | (pt.x & 0xFFFF));
        ReleaseCapture();
        SendMessageW(_hwnd, WM_NCLBUTTONDOWN, new IntPtr(hitTest), lParam);
    }

    private void ToggleMaximize()
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        ShowWindow(_hwnd, IsZoomed(_hwnd) ? SW_RESTORE : SW_MAXIMIZE);
    }

    private void PostWindowState()
    {
        if (_webView == null || !_webView.IsReady || _hwnd == IntPtr.Zero) return;
        bool max = IsZoomed(_hwnd);
        _webView.PostWebMessageAsJson(max
            ? "{\"event_type\":\"window_state\",\"maximized\":true}"
            : "{\"event_type\":\"window_state\",\"maximized\":false}");
    }

    private void EnsureWebView()
    {
        if (_webView != null || _disposed || _hwnd == IntPtr.Zero) return;
        var host = new WebView2Host();
        _webView = host;
        var profileDir = Path.Combine(SteamEnvironment.GetAppDataDir(), "webview_profile");
        host.Initialize(_hwnd, profileDir, OnWebMessage, OnWebViewReady, err =>
        {
            AppLog.Error($"WebView2 init error: {err}");
            PostUi(() =>
            {
                var answer = NativeDialogs.ShowMessageBox(
                    _hwnd,
                    "ClipSharp needs Microsoft Edge WebView2 to show its window, and it didn't start.\n\n" +
                    $"Open Microsoft's download page now? Install the \"Evergreen Bootstrapper\", then start ClipSharp again.\n\n{err}",
                    "ClipSharp",
                    NativeDialogs.MB_OKCANCEL | NativeDialogs.MB_ICONWARNING);
                if (answer == NativeDialogs.IDOK)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true });
                if (_bridge.CurrentSettings.AutoSyncEnabled || _bridge.CurrentSettings.LaunchOnBoot)
                    HideToBackground();
                else
                {
                    _exitRequested = true;
                    PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
            });
        });
    }

    private void DisposeWebView()
    {
        var wv = _webView;
        _webView = null;
        _mappedOutputDir = null;
        _webViewReadyForSuite = false;
        if (wv != null)
        {
            try { wv.Dispose(); }
            catch (Exception ex) { SafeLog.Error("WebView dispose failed", ex); }
        }
    }

    private void OnActionReadySignaled()
    {
        if (_disposed || _closeInProgress || _hwnd == IntPtr.Zero) return;
        ShowUiWindow();
        if (SuiteBridge.TryConsumePendingAction(out var action) && action != null)
        {
            lock (_suiteGate) _pendingSuiteActions.Enqueue(action);
        }
        FlushPendingSuiteActions();
    }

    private void OnWebViewSuiteReady()
    {
        if (_disposed || _closeInProgress) return;
        _webViewReadyForSuite = true;
        if (SuiteBridge.TryConsumePendingAction(out var action) && action != null)
        {
            lock (_suiteGate) _pendingSuiteActions.Enqueue(action);
        }
        FlushPendingSuiteActions();
    }

    private void FlushPendingSuiteActions()
    {
        if (!_webViewReadyForSuite || _webView is not { IsReady: true }) return;
        while (true)
        {
            SuiteActionDto? action;
            lock (_suiteGate)
            {
                if (_pendingSuiteActions.Count == 0) return;
                action = _pendingSuiteActions.Dequeue();
            }
            DispatchSuiteActionAsync(action);
        }
    }

    private void DispatchSuiteActionAsync(SuiteActionDto action)
    {
        Task.Run(async () =>
        {
            try
            {
                var evt = await _bridge.HandleSuiteActionAsync(
                    action,
                    progress => PostUi(() => { if (_webView is { IsReady: true }) _webView.PostWebMessageAsJson(progress.ToJsonString()); }));
                if (evt != null)
                    PostUi(() => { if (_webView is { IsReady: true }) _webView.PostWebMessageAsJson(evt.ToJsonString()); });
            }
            catch (Exception ex)
            {
                SafeLog.Error("Suite action dispatch failed", ex);
            }
        });
    }

    private void ShowUiWindow()
    {
        if (_disposed || _closeInProgress || _hwnd == IntPtr.Zero) return;
        _windowVisible = true;
        SetTimer(_hwnd, new IntPtr(1), 1000, IntPtr.Zero);
        ShowWindow(_hwnd, IsZoomed(_hwnd) ? SW_MAXIMIZE : SW_SHOW);
        if (GetClientRect(_hwnd, out var rc) && _webView is { IsReady: true })
            _webView.Resize(rc.right - rc.left, rc.bottom - rc.top);
        SetForegroundWindow(_hwnd);
        UpdateWindow(_hwnd);
        EnsureWebView();
        TryFocusWebView();
    }

    private void HideToBackground()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        try { SaveWindowBounds(); } catch { }
        try { TaskbarProgress.Clear(_hwnd); } catch { }
        _windowVisible = false;
        try { KillTimer(_hwnd, new IntPtr(1)); } catch { }
        ShowWindow(_hwnd, SW_HIDE);
        DisposeWebView();
        HardwareAutoTuner.TrimWorkingSet();
        if (!_notifiedBackgroundOnce)
        {
            _notifiedBackgroundOnce = true;
            ShowNotificationOnUi("ClipSharp", "Still running in the tray. Right-click the icon to quit.");
        }
        AppLog.Info("Hidden to background daemon (WebView2 disposed).");
    }

    private void ShowTrayMenu()
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MF_STRING, new UIntPtr(IDM_TRAY_OPEN), "Open ClipSharp");
            AppendMenuW(menu, MF_STRING, new UIntPtr(IDM_TRAY_SYNC), "Get matches now");
            if (_bridge.HasOpenRenderSession)
                AppendMenuW(menu, MF_STRING, new UIntPtr(IDM_TRAY_CLOSE_CS2), "Close CS2");
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, new UIntPtr(IDM_TRAY_EXIT), "Exit");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.x, pt.y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (cmd == IDM_TRAY_OPEN) ShowUiWindow();
            else if (cmd == IDM_TRAY_SYNC) _bridge.TriggerBackgroundSync();
            else if (cmd == IDM_TRAY_CLOSE_CS2) _ = _bridge.CloseRenderSessionAsync();
            else if (cmd == IDM_TRAY_EXIT)
            {
                _exitRequested = true;
                PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void OnWebViewReady()
    {
        var wv = _webView;
        if (wv == null) return;
#if DEBUG
        wv.ConfigureSettings(allowDevToolsAndMenus: true);
#else
        wv.ConfigureSettings(allowDevToolsAndMenus: false);
#endif
        var wwwroot = ResolveWwwrootDir();
        wv.SetVirtualHostNameToFolderMapping(AppHost, wwwroot);
        Directory.CreateDirectory(_bridge.ThumbsDir);
        wv.SetVirtualHostNameToFolderMapping(ThumbsHost, _bridge.ThumbsDir);
        UpdateVideosHostMapping(_bridge.OutputDir);

        if (GetClientRect(_hwnd, out var rc))
            wv.Resize(rc.right - rc.left, rc.bottom - rc.top);

        wv.Navigate($"https://{AppHost}/index.html");
        PostWindowState();

        // If the user is already looking at this window, give the WebView keyboard focus now;
        // if they alt-tabbed away during initialization, TryFocusWebView's foreground check
        // makes this a no-op so startup never steals focus.
        TryFocusWebView();
    }

    private void OnWebMessage(string source, string json, string[] droppedFiles)
    {
        if (string.IsNullOrEmpty(source) || !source.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Warn($"Blocked IPC message from untrusted origin: {source}");
            return;
        }

        if (droppedFiles.Length > 0)
        {
            DispatchDroppedFilesAsync(droppedFiles);
            return;
        }

        DispatchIpcAsync(json);
    }

    private void DispatchDroppedFilesAsync(string[] droppedFiles)
    {
        Task.Run(async () =>
        {
            try
            {
                var resp = await _bridge.HandleDroppedFilesAsync(droppedFiles);
                PostUi(() => { if (_webView is { IsReady: true }) _webView.PostWebMessageAsJson(resp); });
            }
            catch (Exception ex)
            {
                // Fire-and-forget task: without this the failure would be completely silent.
                SafeLog.Error("Dropped-files dispatch failed", ex);
            }
        });
    }

    private void DispatchIpcAsync(string json)
    {
        Task.Run(async () =>
        {
            try
            {
                var resp = await _bridge.HandleMessageAsync(json);
                PostUi(() => { if (_webView is { IsReady: true }) _webView.PostWebMessageAsJson(resp); });
            }
            catch (Exception ex)
            {
                SafeLog.Error("IPC dispatch failed", ex);
            }
        });
    }

    private void UpdateVideosHostMapping(string outputDir)
    {
        if (_webView is not { IsReady: true }) return;
        if (string.Equals(_mappedOutputDir, outputDir, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Directory.CreateDirectory(outputDir);
            _webView.SetVirtualHostNameToFolderMapping(VideosHost, outputDir);
            _mappedOutputDir = outputDir;
        }
        catch (Exception ex)
        {
            SafeLog.Error($"Failed to map videos host folder '{outputDir}'", ex);
        }
    }

    private bool TryPostUi(Action action)
    {
        if (_hwnd == IntPtr.Zero || _disposed) return false;
        _uiQueue.Enqueue(action);
        return PostMessageW(_hwnd, WM_APP_DISPATCH, IntPtr.Zero, IntPtr.Zero);
    }

    private void PostUi(Action action) => _ = TryPostUi(action);

    private string? InvokeUiString(Func<string?> fn)
    {
        if (Environment.CurrentManagedThreadId == _uiThreadId)
            return fn();
        if (_hwnd == IntPtr.Zero || _disposed || _closeInProgress)
            return null;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryPostUi(() =>
            {
                try { tcs.TrySetResult(fn()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }))
            return null;
        try
        {
            return tcs.Task.WaitAsync(_uiShutdownCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private void DrainUiQueue()
    {
        while (_uiQueue.TryDequeue(out var act))
        {
            try { act(); }
            catch (Exception ex) { AppLog.Error("UI dispatch error", ex); }
        }
    }


    /// <summary>
    /// Moves keyboard focus into the WebView2 content, but only when this window is already
    /// the foreground window and itself holds keyboard focus. That way focus is restored
    /// after alt-tab/click without ever stealing focus during startup or while another
    /// application (or one of our own dialogs) is in front, and focus already inside the
    /// WebView child window is left untouched.
    /// </summary>
    private void TryFocusWebView()
    {
        if (_disposed || !_windowVisible || _hwnd == IntPtr.Zero || _webView is not { IsReady: true } || _focusMoveInProgress) return;
        if (GetForegroundWindow() != _hwnd) return;
        if (GetFocus() != _hwnd) return;
        _focusMoveInProgress = true;
        try { _webView.FocusContent(); }
        catch (Exception ex) { SafeLog.Error("WebView2 focus failed", ex); }
        finally { _focusMoveInProgress = false; }
    }

    /// <summary>
    /// app.manifest declares PerMonitorV2, so when the window moves to a monitor with a
    /// different DPI the system sends WM_DPICHANGED (suggested window rect in lParam) and
    /// does NOT resize the window for us. Apply the suggested rect with SetWindowPos — the
    /// resulting WM_SIZE resizes the WebView — then re-sync the WebView bounds explicitly in
    /// case the pixel size did not change. Show state (maximized/restored) is preserved
    /// because SetWindowPos does not alter it; the guard prevents re-entrant resize loops.
    /// </summary>
    private unsafe void OnDpiChanged(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        if (_dpiChangeInProgress) return;
        _dpiChangeInProgress = true;
        try
        {
            int dpiX = (int)(wParam.ToInt64() & 0xFFFF);
            int dpiY = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
            AppLog.Info($"WM_DPICHANGED: new DPI ({dpiX}, {dpiY})");

            if (lParam != IntPtr.Zero)
            {
                var suggested = (RECT*)lParam;
                SetWindowPos(hwnd, IntPtr.Zero,
                    suggested->left, suggested->top,
                    suggested->right - suggested->left, suggested->bottom - suggested->top,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }

            if (_webView is { IsReady: true } && GetClientRect(hwnd, out var rc))
                _webView.Resize(rc.right - rc.left, rc.bottom - rc.top);
        }
        catch (Exception ex)
        {
            SafeLog.Error("WM_DPICHANGED handling failed", ex);
        }
        finally
        {
            _dpiChangeInProgress = false;
        }
    }

    /// <summary>
    /// A second close requests an explicit confirmed force exit. This is deliberately not an
    /// automatic timeout: forcing termination can leave CS2 alive, but pending config backups
    /// are retained for recovery on the next launch.
    /// </summary>
    private void RequestForceClose(IntPtr hwnd)
    {
        if (_forceCloseRequested || _disposed) return;
        _forceCloseRequested = true;
        var result = NativeDialogs.ShowMessageBox(
            hwnd,
            "ClipSharp is still finishing a render or sync. Close anyway?\n\n" +
            "CS2 may stay open. Your settings backup is kept and restored the next time you start ClipSharp.",
            "ClipSharp is still finishing up",
            NativeDialogs.MB_OKCANCEL | NativeDialogs.MB_ICONWARNING);
        if (result != NativeDialogs.IDOK)
        {
            _forceCloseRequested = false;
            return;
        }

        _forceCloseConfirmed = true;
        SafeLog.Warn("User confirmed force close while worker cleanup was still running.");
        DisposeWebView();
        DestroyWindowAndQuit(hwnd);
    }

    private void DestroyWindowAndQuit(IntPtr hwnd)
    {
        try { if (!DestroyWindow(hwnd)) PostQuitMessage(0); }
        catch (Exception ex) { SafeLog.Error("Window destruction failed", ex); PostQuitMessage(0); }
        finally { if (_hwnd == hwnd) _hwnd = IntPtr.Zero; }
    }

    /// <summary>
    /// Starts close cleanup without synchronously joining render/sync workers on the UI thread.
    /// The window is destroyed by a later UI callback, after bridge disposal has finished.
    /// </summary>
    private void BeginClose(IntPtr hwnd)
    {
        if (_disposed) return;
        if (_closeInProgress)
        {
            RequestForceClose(hwnd);
            return;
        }
        _closeInProgress = true;
        try { _uiShutdownCts.Cancel(); } catch { }
        try { KillTimer(hwnd, new IntPtr(1)); } catch (Exception ex) { SafeLog.Error("Close timer cleanup failed", ex); }
        try { SaveWindowBounds(); } catch (Exception ex) { SafeLog.Error("Close settings cleanup failed", ex); }
        try { TaskbarProgress.Clear(hwnd); } catch (Exception ex) { SafeLog.Error("Close taskbar cleanup failed", ex); }
        try { RemoveTrayIcon(); } catch (Exception ex) { SafeLog.Error("Close tray cleanup failed", ex); }

        Task.Run(async () =>
        {
            try { await _bridge.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { SafeLog.Error("Bridge shutdown failed", ex); }
            finally
            {
                PostUi(() =>
                {
                    DisposeWebView();
                    DestroyWindowAndQuit(hwnd);
                });
            }
        });
    }

    private unsafe IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCCALCSIZE:
                if (wParam != IntPtr.Zero && lParam != IntPtr.Zero)
                {
                    var ncp = (NCCALCSIZE_PARAMS*)lParam;
                    int fx = GetMetricForWindow(hwnd, SM_CXSIZEFRAME) + GetMetricForWindow(hwnd, SM_CXPADDEDBORDER);
                    int fy = GetMetricForWindow(hwnd, SM_CYSIZEFRAME) + GetMetricForWindow(hwnd, SM_CXPADDEDBORDER);
                    ncp->rgrc0.left += fx;
                    ncp->rgrc0.right -= fx;
                    ncp->rgrc0.bottom -= fy;
                    if (IsZoomed(hwnd))
                        ncp->rgrc0.top += fy;
                    return IntPtr.Zero;
                }
                break;

            case WM_SIZE:
                if (_webView is { IsReady: true })
                {
                    bool minimized = (wParam.ToInt64() & 0xFFFF) == 1; // SIZE_MINIMIZED
                    _webView.SetVisible(!minimized);
                    _webView.SetLowMemoryUsage(minimized);
                    if (minimized) return IntPtr.Zero; // reported as 0x0; keep the layout for restore
                    int w = (int)(lParam.ToInt64() & 0xFFFF);
                    int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                    _webView.Resize(w, h);
                    PostWindowState();
                }
                return IntPtr.Zero;

            case WM_SETFOCUS:
                // The host window itself received keyboard focus (alt-tab back, click on the
                // frame): push focus into the WebView so shortcuts work without an extra click.
                TryFocusWebView();
                return IntPtr.Zero;

            case WM_ACTIVATE:
                if ((wParam.ToInt64() & 0xFFFF) != 0) // WA_ACTIVE / WA_CLICKACTIVE
                {
                    _webView?.SetLowMemoryUsage(false);
                    PostMessageW(hwnd, WM_APP_FOCUS_WEBVIEW, IntPtr.Zero, IntPtr.Zero); // run after activation settles
                }
                else // WA_INACTIVE
                {
                    _webView?.SetLowMemoryUsage(true);
                }
                break; // fall through to DefWindowProcW for default activation handling

            case WM_APP_FOCUS_WEBVIEW:
                TryFocusWebView();
                return IntPtr.Zero;

            case WM_APP_SHOW_UI:
                ShowUiWindow();
                return IntPtr.Zero;

            case WM_APP_TRAY:
                int trayMsg = (int)(lParam.ToInt64() & 0xFFFF);
                if (trayMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
                    ShowUiWindow();
                else if (trayMsg == WM_RBUTTONUP)
                    ShowTrayMenu();
                return IntPtr.Zero;

            case WM_DPICHANGED:
                OnDpiChanged(hwnd, wParam, lParam);
                return IntPtr.Zero;

            case WM_GETMINMAXINFO:
                if (lParam != IntPtr.Zero)
                {
                    var mmi = (MINMAXINFO*)lParam;
                    double scale = GetWindowDpiSafe(hwnd) / 96.0;
                    mmi->ptMinTrackSize.x = (int)Math.Round(980 * scale);
                    mmi->ptMinTrackSize.y = (int)Math.Round(620 * scale);
                }
                return IntPtr.Zero;

            case WM_TIMER:
                if (_windowVisible) UpdateTaskbar();
                return IntPtr.Zero;

            case WM_APP_DISPATCH:
                DrainUiQueue();
                return IntPtr.Zero;

            case WM_CLOSE:
                if (!_exitRequested && !_closeInProgress)
                {
                    if (_bridge.GetRenderSnapshot().Running)
                    {
                        var confirm = NativeDialogs.ShowMessageBox(
                            hwnd,
                            "A render is running. Cancel it and quit?",
                            "ClipSharp",
                            NativeDialogs.MB_OKCANCEL | NativeDialogs.MB_ICONWARNING);
                        if (confirm != NativeDialogs.IDOK)
                            return IntPtr.Zero;
                    }
                }
                BeginClose(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr WndProcStatic(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Native callback boundary: a managed exception escaping into user32's message
        // dispatch is a process-killing failfast under Native AOT with nothing logged.
        // Guard every message and fall back to the default window proc on failure.
        try
        {
            var self = _active;
            return self != null ? self.WndProc(hwnd, msg, wParam, lParam) : DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            SafeLog.Error($"WndProc exception for message 0x{msg:X4}", ex);
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

}
