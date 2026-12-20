using System.Runtime.InteropServices;

namespace CS2Clipper.App;

/// <summary>
/// Zero-WinForms, Native-AOT-safe Win32 dialogs, clipboard, and message box helpers.
/// </summary>
public static class NativeDialogs
{
    public const uint MB_OK = 0x00000000;
    public const uint MB_OKCANCEL = 0x00000001;
    public const uint MB_ICONINFORMATION = 0x00000040;
    public const uint MB_ICONERROR = 0x00000010;
    public const uint MB_ICONWARNING = 0x00000030;
    public const int IDOK = 1;

    private const uint OFN_ALLOWMULTISELECT = 0x00000200;
    private const uint OFN_EXPLORER = 0x00080000;
    private const uint OFN_FILEMUSTEXIST = 0x00001000;
    private const uint OFN_PATHMUSTEXIST = 0x00000800;
    private const uint OFN_NOCHANGEDIR = 0x00000008;

    private const uint BIF_RETURNONLYFSDIRS = 0x0001;
    private const uint BIF_NEWDIALOGSTYLE = 0x0040;
    private const int BFFM_INITIALIZED = 1;
    private const int BFFM_SETSELECTIONW = 0x0400 + 103;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string? lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public uint Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    private delegate int BrowseCallbackProc(IntPtr hwnd, int uMsg, IntPtr lParam, IntPtr lpData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BROWSEINFOW
    {
        public IntPtr hwndOwner;
        public IntPtr pidlRoot;
        public IntPtr pszDisplayName;
        public string? lpszTitle;
        public uint ulFlags;
        public BrowseCallbackProc? lpfn;
        public IntPtr lParam;
        public int iImage;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHBrowseForFolderW(ref BROWSEINFOW lpbi);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, IntPtr pszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private static string? _pendingBrowseInitDir;

    private static int OnBrowseCallback(IntPtr hwnd, int uMsg, IntPtr lParam, IntPtr lpData)
    {
        if (uMsg == BFFM_INITIALIZED && !string.IsNullOrEmpty(_pendingBrowseInitDir))
        {
            var ptr = Marshal.StringToHGlobalUni(_pendingBrowseInitDir);
            try { SendMessageW(hwnd, BFFM_SETSELECTIONW, new IntPtr(1), ptr); }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        return 0;
    }

    public static string? PickFolder(IntPtr owner, string? initialDir = null, string title = "Select Folder")
    {
        const int maxPathChars = 1024;
        var displayBuf = Marshal.AllocHGlobal(maxPathChars * 2);
        var pathBuf = Marshal.AllocHGlobal(maxPathChars * 2);
        IntPtr pidl = IntPtr.Zero;
        _pendingBrowseInitDir = (!string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir)) ? initialDir : null;

        try
        {
            var bi = new BROWSEINFOW
            {
                hwndOwner = owner,
                pszDisplayName = displayBuf,
                lpszTitle = title,
                ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE,
                lpfn = OnBrowseCallback,
            };
            pidl = SHBrowseForFolderW(ref bi);
            if (pidl == IntPtr.Zero) return null;
            if (!SHGetPathFromIDListW(pidl, pathBuf)) return null;
            return Marshal.PtrToStringUni(pathBuf);
        }
        finally
        {
            _pendingBrowseInitDir = null;
            if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            Marshal.FreeHGlobal(displayBuf);
            Marshal.FreeHGlobal(pathBuf);
        }
    }

    public static string[] PickDemoFiles(IntPtr owner)
    {
        const int bufChars = 32768;
        var fileBuf = Marshal.AllocHGlobal(bufChars * 2);
        Marshal.WriteInt16(fileBuf, 0);

        try
        {
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = owner,
                lpstrFilter = "CS2 Demos (*.dem;*.dem.gz;*.dem.bz2;*.zip)\0*.dem;*.dem.gz;*.dem.bz2;*.zip\0All Files (*.*)\0*.*\0\0",
                nFilterIndex = 1,
                lpstrFile = fileBuf,
                nMaxFile = bufChars,
                lpstrTitle = "Add CS2 Demo(s)",
                Flags = OFN_EXPLORER | OFN_ALLOWMULTISELECT | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR,
            };

            if (!GetOpenFileNameW(ref ofn)) return [];

            var parts = new List<string>();
            int offset = 0;
            while (offset < bufChars)
            {
                var s = Marshal.PtrToStringUni(fileBuf + offset * 2);
                if (string.IsNullOrEmpty(s)) break;
                parts.Add(s);
                offset += s.Length + 1;
            }

            if (parts.Count == 0) return [];
            if (parts.Count == 1) return [parts[0]];

            var dir = parts[0];
            return parts.Skip(1).Select(name => Path.Combine(dir, name)).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuf);
        }
    }

    private static bool TryOpenClipboard(IntPtr owner)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    public static string? GetClipboardText()
    {
        if (!TryOpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var hData = GetClipboardData(CF_UNICODETEXT);
            if (hData == IntPtr.Zero) return null;
            var ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(hData); }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool CopyFileToClipboard(IntPtr owner, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        var full = Path.GetFullPath(filePath);
        // DROPFILES header (20 bytes): pFiles=20, pt=(0,0), fNC=0, fWide=1
        // followed by UTF-16LE null-terminated path + final UTF-16LE null terminator.
        var pathBytes = System.Text.Encoding.Unicode.GetBytes(full + "\0\0");
        int totalBytes = 20 + pathBytes.Length;

        var hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)totalBytes);
        if (hGlobal == IntPtr.Zero) return false;

        bool transferred = false;
        try
        {
            var ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.WriteInt32(ptr, 0, 20); // pFiles
                Marshal.WriteInt32(ptr, 16, 1); // fWide = TRUE
                Marshal.Copy(pathBytes, 0, ptr + 20, pathBytes.Length);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (!TryOpenClipboard(owner)) return false;
            try
            {
                EmptyClipboard();
                if (SetClipboardData(CF_HDROP, hGlobal) != IntPtr.Zero)
                {
                    transferred = true; // OS now owns hGlobal
                    return true;
                }
                return false;
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            if (!transferred) GlobalFree(hGlobal);
        }
    }

    public static int ShowMessageBox(IntPtr owner, string text, string caption, uint flags = MB_OK | MB_ICONINFORMATION) =>
        MessageBoxW(owner, text, caption, flags);
}
