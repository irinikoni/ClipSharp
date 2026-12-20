using System.Runtime.InteropServices;

namespace CS2Clipper.App;

/// <summary>
/// Native-AOT-safe Win32 ITaskbarList3 wrapper using CoCreateInstance + direct vtable calls.
/// </summary>
public static unsafe class TaskbarProgress
{
    private const int TBPF_NOPROGRESS = 0x0;
    private const int TBPF_NORMAL = 0x2;
    private const int TBPF_ERROR = 0x4;
    private const uint CLSCTX_INPROC_SERVER = 0x1;

    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    private static IntPtr _instance;
    private static bool _initFailed;

    private static IntPtr Instance
    {
        get
        {
            if (_initFailed) return IntPtr.Zero;
            if (_instance != IntPtr.Zero) return _instance;
            try
            {
                var clsid = ClsidTaskbarList;
                var iid = IidTaskbarList3;
                if (CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out var ptr) != 0 || ptr == IntPtr.Zero)
                {
                    _initFailed = true;
                    return IntPtr.Zero;
                }
                var vtbl = *(void***)ptr;
                var hrInit = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[3];
                hrInit(ptr);
                _instance = ptr;
                return _instance;
            }
            catch
            {
                _initFailed = true;
                return IntPtr.Zero;
            }
        }
    }

    public static void SetProgress(IntPtr hwnd, int pct, bool isError = false)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var ptr = Instance;
            if (ptr == IntPtr.Zero) return;
            var vtbl = *(void***)ptr;
            var setState = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)vtbl[10];
            var setVal = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ulong, ulong, int>)vtbl[9];
            setState(ptr, hwnd, isError ? TBPF_ERROR : TBPF_NORMAL);
            setVal(ptr, hwnd, (ulong)Math.Clamp(pct, 0, 100), 100);
        }
        catch { }
    }

    public static void Clear(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var ptr = Instance;
            if (ptr == IntPtr.Zero) return;
            var vtbl = *(void***)ptr;
            var setState = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)vtbl[10];
            setState(ptr, hwnd, TBPF_NOPROGRESS);
        }
        catch { }
    }
}
