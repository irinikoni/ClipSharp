using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ClipSharp.App;

/// <summary>
/// Minimal Native-AOT-safe raw COM wrapper around WebView2Loader.dll.
/// Uses exact IIDs and 0-based vtable slots verified directly from WebView2.h (1.0.4402.50).
/// </summary>
public sealed unsafe class WebView2Host : IDisposable
{
    private const int COREWEBVIEW2_HOST_RESOURCE_ACCESS_KIND_ALLOW = 1;
    private const int COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC = 0;

    private static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidEnvCompleted = new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
    private static readonly Guid IidCtrlCompleted = new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
    private static readonly Guid IidWebMsgReceived = new("57213f19-00e6-49fa-8e07-898ea01ecbd2");
    private static readonly Guid IidWebView2_3 = new("A0D6DF20-3B92-416D-AA0C-437A9C727857");
    private static readonly Guid IidWebView2_19 = new("6921f954-79b0-437f-a997-c85811897c68");
    private static readonly Guid IidWebMsgArgs2 = new("06fc7ab7-c90c-4297-9389-33ca01cf6d5e");

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComHandlerObject
    {
        public IntPtr Vtbl;
        public int RefCount;
        public IntPtr ContextHandle; // Monotonic instance ID in _instances
        public Guid ExpectedIid;
    }

    private static readonly ConcurrentDictionary<long, WebView2Host> _instances = new();
    private static long _nextInstanceId;

    [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateCoreWebView2EnvironmentWithOptions(
        string? browserExecutableFolder,
        string? userDataFolder,
        IntPtr environmentOptions,
        IntPtr environmentCreatedHandler);

    private static readonly IntPtr EnvHandlerVtbl = AllocVtbl((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)&OnEnvCompletedInvoke);
    private static readonly IntPtr CtrlHandlerVtbl = AllocVtbl((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)&OnCtrlCompletedInvoke);
    private static readonly IntPtr MsgHandlerVtbl = AllocVtbl((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&OnWebMessageInvoke);

    private IntPtr _hwnd;
    private IntPtr _env;
    private IntPtr _controller;
    private IntPtr _webView;
    private long _instanceId;
    private IntPtr _envHandlerPtr;
    private IntPtr _ctrlHandlerPtr;
    private IntPtr _msgHandlerPtr;
    private Action<string, string, string[]>? _onMessage;
    private Action? _onReady;
    private Action<string>? _onError;
    private bool _disposed;
    private bool _lowMemory;

    public bool IsReady => _webView != IntPtr.Zero;

    public void Initialize(
        IntPtr hwnd,
        string userDataFolder,
        Action<string, string, string[]> onWebMessage,
        Action onReady,
        Action<string> onError)
    {
        _hwnd = hwnd;
        _onMessage = onWebMessage;
        _onReady = onReady;
        _onError = onError;
        try
        {
            _instanceId = Interlocked.Increment(ref _nextInstanceId);
            _instances[_instanceId] = this;

            _envHandlerPtr = AllocHandler(EnvHandlerVtbl, new IntPtr(_instanceId), IidEnvCompleted);
            Directory.CreateDirectory(userDataFolder);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
            {
                Environment.SetEnvironmentVariable(
                    "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                    "--disable-extensions --disable-background-networking --disable-sync --disable-component-update --disable-default-apps --disable-domain-reliability --disable-spell-checking --js-flags=--max-old-space-size=128");
            }
            int hr = CreateCoreWebView2EnvironmentWithOptions(null, userDataFolder, IntPtr.Zero, _envHandlerPtr);
            if (hr < 0)
            {
                _instances.TryRemove(_instanceId, out _);
                if (_envHandlerPtr != IntPtr.Zero) { Release(_envHandlerPtr); _envHandlerPtr = IntPtr.Zero; }
                onError($"WebView2 Runtime initialization failed (HRESULT 0x{hr:X8}).");
            }
        }
        catch (Exception ex)
        {
            _instances.TryRemove(_instanceId, out _);
            if (_envHandlerPtr != IntPtr.Zero) { Release(_envHandlerPtr); _envHandlerPtr = IntPtr.Zero; }
            SafeLog.Error("WebView2 Initialize failed", ex);
            try { onError($"WebView2 initialization failed: {ex.Message}"); }
            catch (Exception callbackEx) { SafeLog.Error("WebView2 onError callback failed", callbackEx); }
        }
    }

    public void ConfigureSettings(bool allowDevToolsAndMenus)
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        var vtbl = *(void***)_webView;
        var getSettings = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtbl[3];
        if (getSettings(_webView, out var settings) == 0 && settings != IntPtr.Zero)
        {
            var sVtbl = *(void***)settings;
            var putDevTools = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[12];
            var putCtxMenu = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[14];
            int flag = allowDevToolsAndMenus ? 1 : 0;
            putDevTools(settings, flag);
            putCtxMenu(settings, flag);
            Release(settings);
        }
    }

    /// <summary>
    /// Switches WebView2 between Normal (0) and Low (1) memory target via ICoreWebView2_19
    /// (put_MemoryUsageTargetLevel, verified slot 120 in WebView2.h 1.0.4402.50).
    /// </summary>
    public void SetLowMemoryUsage(bool low)
    {
        if (_disposed || _webView == IntPtr.Zero || _lowMemory == low) return;
        _lowMemory = low;
        var wv19 = QueryInterface(_webView, IidWebView2_19);
        if (wv19 == IntPtr.Zero) return;
        try
        {
            var vtbl = *(void***)wv19;
            var putLevel = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[120];
            putLevel(wv19, low ? 1 : 0);
        }
        catch { }
        finally
        {
            Release(wv19);
        }
    }

    /// <summary>
    /// Tells WebView2 whether its content can be seen (put_IsVisible, controller slot 4). While hidden
    /// it stops rendering and drops its drawing surfaces; scripts and messages keep working.
    /// </summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _controller == IntPtr.Zero) return;
        var vtbl = *(void***)_controller;
        var putVisible = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[4];
        putVisible(_controller, visible ? 1 : 0);
    }

    public void SetVirtualHostNameToFolderMapping(string hostName, string folderPath)
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        var wv3 = QueryInterface(_webView, IidWebView2_3);
        if (wv3 == IntPtr.Zero) return;
        try
        {
            var vtbl = *(void***)wv3;
            var map = (delegate* unmanaged[Stdcall]<IntPtr, char*, char*, int, int>)vtbl[71];
            fixed (char* pHost = hostName)
            fixed (char* pFolder = folderPath)
            {
                map(wv3, pHost, pFolder, COREWEBVIEW2_HOST_RESOURCE_ACCESS_KIND_ALLOW);
            }
        }
        finally
        {
            Release(wv3);
        }
    }

    public void Navigate(string url)
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        var vtbl = *(void***)_webView;
        var nav = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtbl[5];
        fixed (char* pUrl = url)
        {
            nav(_webView, pUrl);
        }
    }

    public void PostWebMessageAsJson(string json)
    {
        if (_webView == IntPtr.Zero || _disposed) return;
        var vtbl = *(void***)_webView;
        var post = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtbl[32];
        fixed (char* pJson = json)
        {
            post(_webView, pJson);
        }
    }

    public void Resize(int width, int height)
    {
        if (_disposed || _controller == IntPtr.Zero) return;
        var vtbl = *(void***)_controller;
        var putBounds = (delegate* unmanaged[Stdcall]<IntPtr, RECT, int>)vtbl[6];
        putBounds(_controller, new RECT { Left = 0, Top = 0, Right = Math.Max(1, width), Bottom = Math.Max(1, height) });
    }

    /// <summary>
    /// Moves keyboard focus into the WebView2 content via ICoreWebView2Controller.MoveFocus
    /// (controller vtable slot 12, verified against WebView2.h 1.0.4402.50 — same header the
    /// other slots in this file were verified from) with reason PROGRAMMATIC (0).
    /// </summary>
    public void FocusContent()
    {
        if (_controller == IntPtr.Zero || _disposed) return;
        var vtbl = *(void***)_controller;
        var moveFocus = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[12];
        moveFocus(_controller, COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
    }

    private void OnEnvironmentCreated(int hr, IntPtr env)
    {
        if (hr < 0 || env == IntPtr.Zero)
        {
            _onError?.Invoke($"WebView2 environment error (0x{hr:X8}).");
            return;
        }
        AddRef(env);
        _env = env;
        _ctrlHandlerPtr = AllocHandler(CtrlHandlerVtbl, new IntPtr(_instanceId), IidCtrlCompleted);
        var vtbl = *(void***)_env;
        var createCtrl = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtbl[3];
        int chr = createCtrl(_env, _hwnd, _ctrlHandlerPtr);
        if (chr < 0)
            _onError?.Invoke($"CreateCoreWebView2Controller failed (0x{chr:X8}).");
    }

    private void OnControllerCreated(int hr, IntPtr controller)
    {
        if (hr < 0 || controller == IntPtr.Zero)
        {
            _onError?.Invoke($"WebView2 controller error (0x{hr:X8}).");
            return;
        }
        AddRef(controller);
        _controller = controller;

        var cVtbl = *(void***)_controller;
        var getWv = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)cVtbl[25];
        if (getWv(_controller, out var wv) < 0 || wv == IntPtr.Zero)
        {
            _onError?.Invoke("get_CoreWebView2 failed.");
            return;
        }
        _webView = wv;

        _msgHandlerPtr = AllocHandler(MsgHandlerVtbl, new IntPtr(_instanceId), IidWebMsgReceived);
        var wVtbl = *(void***)_webView;
        var addMsg = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out long, int>)wVtbl[34];
        addMsg(_webView, _msgHandlerPtr, out _);

        var putVisible = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)cVtbl[4];
        putVisible(_controller, 1);

        _onReady?.Invoke();
    }

    private void OnWebMessageReceived(IntPtr args)
    {
        if (args == IntPtr.Zero || _disposed) return;
        var aVtbl = *(void***)args;
        var getSource = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)aVtbl[3];
        var getJson = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)aVtbl[4];

        string source = "";
        if (getSource(args, out var pSrc) == 0 && pSrc != IntPtr.Zero)
        {
            source = Marshal.PtrToStringUni(pSrc) ?? "";
            Marshal.FreeCoTaskMem(pSrc);
        }

        string json = "";
        if (getJson(args, out var pJson) == 0 && pJson != IntPtr.Zero)
        {
            json = Marshal.PtrToStringUni(pJson) ?? "";
            Marshal.FreeCoTaskMem(pJson);
        }

        string[] droppedFiles = [];
        var args2 = QueryInterface(args, IidWebMsgArgs2);
        if (args2 != IntPtr.Zero)
        {
            try
            {
                var a2Vtbl = *(void***)args2;
                var getAdd = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)a2Vtbl[6];
                if (getAdd(args2, out var col) == 0 && col != IntPtr.Zero)
                {
                    try
                    {
                        var colVtbl = *(void***)col;
                        var getCount = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)colVtbl[3];
                        var getItem = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)colVtbl[4];
                        if (getCount(col, out var count) == 0 && count > 0)
                        {
                            var paths = new List<string>((int)count);
                            for (uint i = 0; i < count; i++)
                            {
                                if (getItem(col, i, out var item) == 0 && item != IntPtr.Zero)
                                {
                                    try
                                    {
                                        var fIid = new Guid("f2c19559-6bc1-4583-a757-90021be9afec");
                                        var fileObj = QueryInterface(item, fIid);
                                        if (fileObj != IntPtr.Zero)
                                        {
                                            try
                                            {
                                                var fVtbl = *(void***)fileObj;
                                                var getPath = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)fVtbl[3];
                                                if (getPath(fileObj, out var pPath) == 0 && pPath != IntPtr.Zero)
                                                {
                                                    var fp = Marshal.PtrToStringUni(pPath);
                                                    Marshal.FreeCoTaskMem(pPath);
                                                    if (!string.IsNullOrEmpty(fp)) paths.Add(fp);
                                                }
                                            }
                                            finally { Release(fileObj); }
                                        }
                                    }
                                    finally { Release(item); }
                                }
                            }
                            droppedFiles = [.. paths];
                        }
                    }
                    finally { Release(col); }
                }
            }
            finally { Release(args2); }
        }

        _onMessage?.Invoke(source, json, droppedFiles);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_instanceId != 0)
            _instances.TryRemove(_instanceId, out _);
        if (_controller != IntPtr.Zero)
        {
            var cVtbl = *(void***)_controller;
            var close = (delegate* unmanaged[Stdcall]<IntPtr, int>)cVtbl[24];
            close(_controller);
            Release(_controller);
            _controller = IntPtr.Zero;
        }
        if (_webView != IntPtr.Zero) { Release(_webView); _webView = IntPtr.Zero; }
        if (_env != IntPtr.Zero) { Release(_env); _env = IntPtr.Zero; }
        if (_msgHandlerPtr != IntPtr.Zero) { Release(_msgHandlerPtr); _msgHandlerPtr = IntPtr.Zero; }
        if (_ctrlHandlerPtr != IntPtr.Zero) { Release(_ctrlHandlerPtr); _ctrlHandlerPtr = IntPtr.Zero; }
        if (_envHandlerPtr != IntPtr.Zero) { Release(_envHandlerPtr); _envHandlerPtr = IntPtr.Zero; }
    }

    private static IntPtr AllocVtbl(void* invokeFn)
    {
        var vtbl = (IntPtr*)NativeMemory.Alloc(4, (nuint)sizeof(IntPtr));
        vtbl[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&HandlerQueryInterface;
        vtbl[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&HandlerAddRef;
        vtbl[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&HandlerRelease;
        vtbl[3] = (IntPtr)invokeFn;
        return (IntPtr)vtbl;
    }

    private static IntPtr AllocHandler(IntPtr vtbl, IntPtr contextHandle, Guid expectedIid)
    {
        var obj = (ComHandlerObject*)NativeMemory.AllocZeroed((nuint)sizeof(ComHandlerObject));
        obj->Vtbl = vtbl;
        obj->RefCount = 1;
        obj->ContextHandle = contextHandle;
        obj->ExpectedIid = expectedIid;
        return (IntPtr)obj;
    }

    // Every method below is a native callback boundary (reverse P/Invoke). A managed exception
    // escaping into the WebView2 runtime is a process-killing failfast under Native AOT with
    // nothing logged, so each one is guarded and returns a safe HRESULT/value.

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerQueryInterface(IntPtr self, Guid* riid, IntPtr* ppv)
    {
        try
        {
            if (ppv == null) return unchecked((int)0x80004003);
            var obj = (ComHandlerObject*)self;
            var g = *riid;
            if (g == IidUnknown || g == obj->ExpectedIid)
            {
                *ppv = self;
                Interlocked.Increment(ref obj->RefCount);
                return 0;
            }
            *ppv = IntPtr.Zero;
            return unchecked((int)0x80004002);
        }
        catch (Exception ex)
        {
            SafeLog.Error("WebView2 handler QueryInterface failed", ex);
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerAddRef(IntPtr self)
    {
        try
        {
            var obj = (ComHandlerObject*)self;
            return (uint)Interlocked.Increment(ref obj->RefCount);
        }
        catch (Exception ex)
        {
            SafeLog.Error("WebView2 handler AddRef failed", ex);
            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerRelease(IntPtr self)
    {
        try
        {
            var obj = (ComHandlerObject*)self;
            int rc = Interlocked.Decrement(ref obj->RefCount);
            if (rc == 0)
                NativeMemory.Free(obj);
            return (uint)rc;
        }
        catch (Exception ex)
        {
            // Report "still alive" rather than risk a use-after-free in the native caller.
            SafeLog.Error("WebView2 handler Release failed", ex);
            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnEnvCompletedInvoke(IntPtr self, int hr, IntPtr env)
    {
        try
        {
            var obj = (ComHandlerObject*)self;
            if (_instances.TryGetValue(obj->ContextHandle.ToInt64(), out var host) && !host._disposed)
                host.OnEnvironmentCreated(hr, env);
            return 0;
        }
        catch (Exception ex)
        {
            SafeLog.Error("WebView2 environment-completed callback failed", ex);
            return 0; // S_OK: WebView2 ignores handler return values; details are in app.log.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnCtrlCompletedInvoke(IntPtr self, int hr, IntPtr ctrl)
    {
        try
        {
            var obj = (ComHandlerObject*)self;
            if (_instances.TryGetValue(obj->ContextHandle.ToInt64(), out var host) && !host._disposed)
                host.OnControllerCreated(hr, ctrl);
            else if (hr >= 0 && ctrl != IntPtr.Zero)
            {
                var cVtbl = *(void***)ctrl;
                var close = (delegate* unmanaged[Stdcall]<IntPtr, int>)cVtbl[24];
                close(ctrl);
            }
            return 0;
        }
        catch (Exception ex)
        {
            SafeLog.Error("WebView2 controller-completed callback failed", ex);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnWebMessageInvoke(IntPtr self, IntPtr sender, IntPtr args)
    {
        try
        {
            var obj = (ComHandlerObject*)self;
            if (_instances.TryGetValue(obj->ContextHandle.ToInt64(), out var host) && !host._disposed)
                host.OnWebMessageReceived(args);
            return 0;
        }
        catch (Exception ex)
        {
            SafeLog.Error("WebView2 web-message callback failed", ex);
            return 0;
        }
    }

    private static IntPtr QueryInterface(IntPtr unk, Guid iid)
    {
        var vtbl = *(void***)unk;
        var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0];
        IntPtr outPtr = IntPtr.Zero;
        return qi(unk, &iid, &outPtr) == 0 ? outPtr : IntPtr.Zero;
    }

    private static void AddRef(IntPtr unk)
    {
        var vtbl = *(void***)unk;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[1];
        fn(unk);
    }

    private static void Release(IntPtr unk)
    {
        var vtbl = *(void***)unk;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
        fn(unk);
    }
}
