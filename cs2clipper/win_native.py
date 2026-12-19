"""Pure-ctypes native Windows file/folder dialogs, CF_HDROP clipboard copy, and demo archive extraction.

Replaces tkinter.filedialog (saving ~2.8 MB compressed / ~7 MB unpacked in PyInstaller builds)
and adds zero-dependency FACEIT/HLTV compressed demo extraction (.dem.gz, .dem.bz2, .zip)
plus Windows Explorer/Discord file clipboard copy (CF_HDROP).
"""

import bz2
import ctypes
import gzip
import hashlib
import os
import re
import struct
import threading
import time
import zipfile
from ctypes import wintypes

from .presets import get_app_data_dir

# ==================== WIN32 CONSTANTS & GUID ====================

COINIT_APARTMENTTHREADED = 0x2
COINIT_DISABLE_OLE1DDE = 0x4
CLSCTX_INPROC_SERVER = 0x1

FOS_PICKFOLDERS = 0x00000020
FOS_FORCEFILESYSTEM = 0x00000040
FOS_PATHMUSTEXIST = 0x00000800
FOS_NOCHANGEDIR = 0x00000008

SIGDN_FILESYSPATH = 0x80058000
HRESULT_CANCELLED = -2147023673  # 0x800704C7

OFN_ALLOWMULTISELECT = 0x00000200
OFN_PATHMUSTEXIST = 0x00000800
OFN_FILEMUSTEXIST = 0x00001000
OFN_NOCHANGEDIR = 0x00000008
OFN_EXPLORER = 0x00080000

CF_HDROP = 15
GMEM_MOVEABLE = 0x0002
GMEM_ZEROINIT = 0x0040


class GUID(ctypes.Structure):
    _fields_ = [
        ("Data1", wintypes.DWORD),
        ("Data2", wintypes.WORD),
        ("Data3", wintypes.WORD),
        ("Data4", ctypes.c_ubyte * 8),
    ]

    @classmethod
    def from_str(cls, s: str) -> "GUID":
        cleaned = s.strip("{}").replace("-", "")
        d1 = int(cleaned[0:8], 16)
        d2 = int(cleaned[8:12], 16)
        d3 = int(cleaned[12:16], 16)
        d4 = (ctypes.c_ubyte * 8)(*[int(cleaned[16 + i * 2:18 + i * 2], 16) for i in range(8)])
        return cls(d1, d2, d3, d4)


CLSID_FileOpenDialog = GUID.from_str("{DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7}")
IID_IFileOpenDialog = GUID.from_str("{D57C7288-D4AD-4768-BE02-9D969532D960}")
IID_IShellItem = GUID.from_str("{43826D1E-E718-42EE-BC55-A1E261C37BFE}")


class OPENFILENAMEW(ctypes.Structure):
    _fields_ = [
        ("lStructSize", wintypes.DWORD),
        ("hwndOwner", wintypes.HWND),
        ("hInstance", wintypes.HINSTANCE),
        ("lpstrFilter", ctypes.c_void_p),
        ("lpstrCustomFilter", ctypes.c_void_p),
        ("nMaxCustFilter", wintypes.DWORD),
        ("nFilterIndex", wintypes.DWORD),
        ("lpstrFile", ctypes.c_void_p),
        ("nMaxFile", wintypes.DWORD),
        ("lpstrFileTitle", ctypes.c_void_p),
        ("nMaxFileTitle", wintypes.DWORD),
        ("lpstrInitialDir", wintypes.LPCWSTR),
        ("lpstrTitle", wintypes.LPCWSTR),
        ("Flags", wintypes.DWORD),
        ("nFileOffset", wintypes.WORD),
        ("nFileExtension", wintypes.WORD),
        ("lpstrDefExt", wintypes.LPCWSTR),
        ("lCustData", wintypes.LPARAM),
        ("lpfnHook", ctypes.c_void_p),
        ("lpTemplateName", wintypes.LPCWSTR),
        ("pvReserved", ctypes.c_void_p),
        ("dwReserved", wintypes.DWORD),
        ("FlagsEx", wintypes.DWORD),
    ]


class BROWSEINFOW(ctypes.Structure):
    _fields_ = [
        ("hwndOwner", wintypes.HWND),
        ("pidlRoot", ctypes.c_void_p),
        ("pszDisplayName", ctypes.c_void_p),
        ("lpszTitle", wintypes.LPCWSTR),
        ("ulFlags", wintypes.UINT),
        ("lpfn", ctypes.c_void_p),
        ("lParam", wintypes.LPARAM),
        ("iImage", ctypes.c_int),
    ]


# ==================== COM VTABLE HELPER ====================

def _vtable_fn(obj_ptr: ctypes.c_void_p, index: int, restype, *argtypes):
    """Bind a COM interface method at vtable slot `index`."""
    vtable_ptr = ctypes.cast(obj_ptr, ctypes.POINTER(ctypes.c_void_p))[0]
    fn_addr = ctypes.cast(vtable_ptr, ctypes.POINTER(ctypes.c_void_p))[index]
    proto = ctypes.WINFUNCTYPE(restype, ctypes.c_void_p, *argtypes)
    return proto(fn_addr)


def _com_release(obj_ptr: ctypes.c_void_p):
    if obj_ptr and obj_ptr.value:
        try:
            release = _vtable_fn(obj_ptr, 2, wintypes.ULONG)
            release(obj_ptr)
        except Exception:
            pass


# ==================== NATIVE FOLDER PICKER ====================

def _pick_folder_fallback(title: str) -> str | None:
    """Fallback folder picker via SHBrowseForFolderW if COM IFileOpenDialog is unavailable."""
    shell32 = ctypes.windll.shell32
    ole32 = ctypes.windll.ole32
    shell32.SHBrowseForFolderW.argtypes = [ctypes.POINTER(BROWSEINFOW)]
    shell32.SHBrowseForFolderW.restype = ctypes.c_void_p
    shell32.SHGetPathFromIDListW.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    shell32.SHGetPathFromIDListW.restype = wintypes.BOOL
    ole32.CoTaskMemFree.argtypes = [ctypes.c_void_p]
    ole32.CoTaskMemFree.restype = None

    display_buf = ctypes.create_unicode_buffer(32768)
    bi = BROWSEINFOW()
    bi.hwndOwner = None
    bi.pszDisplayName = ctypes.cast(display_buf, ctypes.c_void_p)
    bi.lpszTitle = title
    bi.ulFlags = 0x00000041  # BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE

    pidl = shell32.SHBrowseForFolderW(ctypes.byref(bi))
    if not pidl:
        return None
    try:
        path_buf = ctypes.create_unicode_buffer(32768)
        if shell32.SHGetPathFromIDListW(pidl, ctypes.cast(path_buf, ctypes.c_void_p)):
            return path_buf.value or None
        return None
    finally:
        ole32.CoTaskMemFree(pidl)


def pick_folder(title: str = "Select Folder", initial_dir: str = "") -> str | None:
    """Open the modern Windows Explorer folder picker via COM IFileOpenDialog (no tkinter)."""
    ole32 = ctypes.windll.ole32
    shell32 = ctypes.windll.shell32

    ole32.CoInitializeEx.argtypes = [ctypes.c_void_p, wintypes.DWORD]
    ole32.CoInitializeEx.restype = ctypes.c_long
    ole32.CoUninitialize.argtypes = []
    ole32.CoUninitialize.restype = None
    ole32.CoCreateInstance.argtypes = [
        ctypes.POINTER(GUID), ctypes.c_void_p, wintypes.DWORD,
        ctypes.POINTER(GUID), ctypes.POINTER(ctypes.c_void_p),
    ]
    ole32.CoCreateInstance.restype = ctypes.c_long
    ole32.CoTaskMemFree.argtypes = [ctypes.c_void_p]
    ole32.CoTaskMemFree.restype = None

    shell32.SHCreateItemFromParsingName.argtypes = [
        wintypes.LPCWSTR, ctypes.c_void_p, ctypes.POINTER(GUID), ctypes.POINTER(ctypes.c_void_p),
    ]
    shell32.SHCreateItemFromParsingName.restype = ctypes.c_long

    hr_init = ole32.CoInitializeEx(None, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE)
    need_uninit = hr_init in (0, 1)  # S_OK or S_FALSE

    dlg = ctypes.c_void_p()
    psi_init = ctypes.c_void_p()
    psi_res = ctypes.c_void_p()
    try:
        hr = ole32.CoCreateInstance(
            ctypes.byref(CLSID_FileOpenDialog),
            None,
            CLSCTX_INPROC_SERVER,
            ctypes.byref(IID_IFileOpenDialog),
            ctypes.byref(dlg),
        )
        if hr != 0 or not dlg.value:
            return _pick_folder_fallback(title)

        get_options = _vtable_fn(dlg, 10, ctypes.c_long, ctypes.POINTER(wintypes.DWORD))
        set_options = _vtable_fn(dlg, 9, ctypes.c_long, wintypes.DWORD)
        set_title = _vtable_fn(dlg, 17, ctypes.c_long, wintypes.LPCWSTR)
        set_folder = _vtable_fn(dlg, 12, ctypes.c_long, ctypes.c_void_p)
        show_dlg = _vtable_fn(dlg, 3, ctypes.c_long, wintypes.HWND)
        get_result = _vtable_fn(dlg, 20, ctypes.c_long, ctypes.POINTER(ctypes.c_void_p))

        opts = wintypes.DWORD(0)
        if get_options(dlg, ctypes.byref(opts)) == 0:
            set_options(dlg, opts.value | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR)
        else:
            set_options(dlg, FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR)

        if title:
            set_title(dlg, title)

        if initial_dir and os.path.isdir(initial_dir):
            norm_init = os.path.normpath(os.path.abspath(initial_dir))
            if shell32.SHCreateItemFromParsingName(norm_init, None, ctypes.byref(IID_IShellItem), ctypes.byref(psi_init)) == 0:
                set_folder(dlg, psi_init)

        hr_show = show_dlg(dlg, None)
        if hr_show == HRESULT_CANCELLED:
            return None
        if hr_show != 0:
            return None

        if get_result(dlg, ctypes.byref(psi_res)) != 0 or not psi_res.value:
            return None

        get_display_name = _vtable_fn(psi_res, 5, ctypes.c_long, wintypes.DWORD, ctypes.POINTER(ctypes.c_void_p))
        name_ptr = ctypes.c_void_p()
        if get_display_name(psi_res, SIGDN_FILESYSPATH, ctypes.byref(name_ptr)) != 0 or not name_ptr.value:
            return None
        try:
            return ctypes.wstring_at(name_ptr.value)
        finally:
            ole32.CoTaskMemFree(name_ptr)
    finally:
        _com_release(psi_res)
        _com_release(psi_init)
        _com_release(dlg)
        if need_uninit:
            ole32.CoUninitialize()


# ==================== NATIVE MULTI-FILE DEMO PICKER ====================

def pick_demo_files(
    title: str = "Select CS2 Demo File(s) (.dem, .dem.gz, .dem.bz2, .zip)",
    initial_dir: str = "",
) -> list[str]:
    """Open native Windows multi-file chooser via comdlg32.GetOpenFileNameW (no tkinter)."""
    comdlg32 = ctypes.windll.comdlg32
    comdlg32.GetOpenFileNameW.argtypes = [ctypes.POINTER(OPENFILENAMEW)]
    comdlg32.GetOpenFileNameW.restype = wintypes.BOOL

    buf_chars = 65536
    file_buf = ctypes.create_unicode_buffer(buf_chars)
    flt_str = "CS2 Demos (*.dem;*.dem.gz;*.dem.bz2;*.zip)\0*.dem;*.dem.gz;*.dem.bz2;*.zip\0All Files (*.*)\0*.*\0\0"
    flt_buf = ctypes.create_unicode_buffer(flt_str)

    ofn = OPENFILENAMEW()
    ofn.lStructSize = ctypes.sizeof(OPENFILENAMEW)
    ofn.hwndOwner = None
    ofn.lpstrFilter = ctypes.cast(flt_buf, ctypes.c_void_p)
    ofn.nFilterIndex = 1
    ofn.lpstrFile = ctypes.cast(file_buf, ctypes.c_void_p)
    ofn.nMaxFile = buf_chars
    ofn.lpstrInitialDir = os.path.normpath(initial_dir) if initial_dir and os.path.isdir(initial_dir) else None
    ofn.lpstrTitle = title
    ofn.Flags = OFN_EXPLORER | OFN_ALLOWMULTISELECT | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR

    ok = comdlg32.GetOpenFileNameW(ctypes.byref(ofn))
    if not ok:
        return []

    # Parse double-NUL-terminated buffer without truncating at the first NUL
    raw = file_buf[:]
    dbl = raw.find("\x00\x00")
    if dbl == 0:
        return []
    parts = [p for p in (raw[:dbl] if dbl > 0 else raw).split("\x00") if p]
    if not parts:
        return []
    if len(parts) == 1:
        return [os.path.normpath(parts[0])]
    folder = parts[0]
    return [os.path.normpath(os.path.join(folder, name)) for name in parts[1:]]


# ==================== WINDOWS CLIPBOARD FILE COPY (CF_HDROP) ====================

def copy_file_to_clipboard(file_path: str) -> None:
    """Place a file onto the Windows clipboard as CF_HDROP so Ctrl+V pastes it directly into Discord or Explorer."""
    abs_path = os.path.normpath(os.path.abspath(file_path))
    if not os.path.isfile(abs_path):
        raise FileNotFoundError(f"File not found: {abs_path}")

    kernel32 = ctypes.windll.kernel32
    user32 = ctypes.windll.user32

    kernel32.GlobalAlloc.argtypes = [wintypes.UINT, ctypes.c_size_t]
    kernel32.GlobalAlloc.restype = ctypes.c_void_p
    kernel32.GlobalLock.argtypes = [ctypes.c_void_p]
    kernel32.GlobalLock.restype = ctypes.c_void_p
    kernel32.GlobalUnlock.argtypes = [ctypes.c_void_p]
    kernel32.GlobalUnlock.restype = wintypes.BOOL
    kernel32.GlobalFree.argtypes = [ctypes.c_void_p]
    kernel32.GlobalFree.restype = ctypes.c_void_p

    user32.OpenClipboard.argtypes = [wintypes.HWND]
    user32.OpenClipboard.restype = wintypes.BOOL
    user32.EmptyClipboard.argtypes = []
    user32.EmptyClipboard.restype = wintypes.BOOL
    user32.SetClipboardData.argtypes = [wintypes.UINT, ctypes.c_void_p]
    user32.SetClipboardData.restype = ctypes.c_void_p
    user32.CloseClipboard.argtypes = []
    user32.CloseClipboard.restype = wintypes.BOOL

    # DROPFILES struct (20 bytes): pFiles=20, pt=(0,0), fNC=0, fWide=1 (UTF-16LE)
    header = struct.pack("<IiiII", 20, 0, 0, 0, 1)
    payload = header + (abs_path + "\x00\x00").encode("utf-16-le")

    hglobal = kernel32.GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, len(payload))
    if not hglobal:
        raise RuntimeError("GlobalAlloc failed while copying file to clipboard.")

    ptr = kernel32.GlobalLock(hglobal)
    if not ptr:
        kernel32.GlobalFree(hglobal)
        raise RuntimeError("GlobalLock failed while copying file to clipboard.")
    try:
        ctypes.memmove(ptr, payload, len(payload))
    finally:
        kernel32.GlobalUnlock(hglobal)

    opened = False
    for _ in range(6):
        if user32.OpenClipboard(None):
            opened = True
            break
        time.sleep(0.03)
    if not opened:
        kernel32.GlobalFree(hglobal)
        raise RuntimeError("Could not open Windows clipboard (in use by another app).")

    try:
        user32.EmptyClipboard()
        res = user32.SetClipboardData(CF_HDROP, hglobal)
        if not res:
            kernel32.GlobalFree(hglobal)
            raise RuntimeError("SetClipboardData(CF_HDROP) failed.")
        # On success, Windows owns hglobal — do not call GlobalFree.
    finally:
        user32.CloseClipboard()


# ==================== COMPRESSED DEMO AUTO-EXTRACTION ====================

def _extracted_demos_dir() -> str:
    d = os.path.join(get_app_data_dir(), "extracted_demos")
    os.makedirs(d, exist_ok=True)
    return d


def _safe_demo_stem(name: str) -> str:
    base = os.path.basename(name)
    for suf in (".dem.gz", ".dem.bz2", ".dem", ".gz", ".bz2", ".zip"):
        if base.lower().endswith(suf):
            base = base[:-len(suf)]
            break
    cleaned = re.sub(r"[^a-zA-Z0-9._-]+", "_", base).strip("._-")
    return cleaned or "demo"


def _source_tag(path: str) -> str:
    st = os.stat(path)
    raw = f"{os.path.abspath(path)}|{st.st_size}|{int(st.st_mtime)}".encode("utf-8")
    return hashlib.sha1(raw).hexdigest()[:8]


def _extract_stream_to_dem(stream_factory, out_path: str):
    """Stream-extract a compressed demo to a temp file, validate PBDEMS2 header, and atomically rename."""
    if os.path.isfile(out_path) and os.path.getsize(out_path) > 16:
        with open(out_path, "rb") as chk:
            if chk.read(8) == b"PBDEMS2\x00":
                return
    tmp_path = out_path + ".part"
    try:
        with stream_factory() as src, open(tmp_path, "wb") as dst:
            first = src.read(1024 * 1024)
            if len(first) < 8 or first[:8] != b"PBDEMS2\x00":
                raise ValueError("Archive does not contain a valid CS2 Source 2 (.dem) replay.")
            dst.write(first)
            while True:
                chunk = src.read(1024 * 1024)
                if not chunk:
                    break
                dst.write(chunk)
        os.replace(tmp_path, out_path)
    except Exception:
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass
        raise


def extract_demo_if_compressed(path: str) -> list[str]:
    """Return usable .dem path(s) from a raw .dem or a compressed .dem.gz / .dem.bz2 / .zip archive.

    Extracted files are cached cleanly under %LOCALAPPDATA%\\CS2Clipper\\extracted_demos\\.
    """
    abs_p = os.path.normpath(os.path.abspath(path))
    if not os.path.isfile(abs_p):
        raise FileNotFoundError(f"Demo file not found: {abs_p}")

    low = abs_p.lower()
    if low.endswith(".dem"):
        return [abs_p]

    out_dir = _extracted_demos_dir()
    tag = _source_tag(abs_p)
    stem = _safe_demo_stem(abs_p)

    if low.endswith(".gz"):
        out_path = os.path.join(out_dir, f"{stem}_{tag}.dem")
        _extract_stream_to_dem(lambda: gzip.open(abs_p, "rb"), out_path)
        return [out_path]

    if low.endswith(".bz2"):
        out_path = os.path.join(out_dir, f"{stem}_{tag}.dem")
        _extract_stream_to_dem(lambda: bz2.open(abs_p, "rb"), out_path)
        return [out_path]

    if low.endswith(".zip"):
        extracted = []
        with zipfile.ZipFile(abs_p, "r") as zf:
            members = [m for m in zf.infolist() if not m.is_dir() and m.filename.lower().endswith(".dem")]
            if not members:
                raise ValueError(f"No .dem files found inside {os.path.basename(abs_p)}.")
            for idx, m in enumerate(members):
                m_stem = _safe_demo_stem(os.path.basename(m.filename))
                suffix = f"_{idx}" if len(members) > 1 else ""
                out_path = os.path.join(out_dir, f"{m_stem}_{tag}{suffix}.dem")
                _extract_stream_to_dem(lambda info=m: zf.open(info, "r"), out_path)
                extracted.append(out_path)
        return extracted

    raise ValueError(f"Unsupported demo file format: {os.path.basename(abs_p)} (use .dem, .dem.gz, .dem.bz2, or .zip)")


# ==================== WINDOW FOCUS & DESKTOP NOTIFICATIONS ====================

def focus_existing_window(title_substr: str = "CS2 Clipper") -> bool:
    """Find a visible top-level window matching title_substr, restore if minimized, and bring it to foreground."""
    try:
        user32 = ctypes.windll.user32
        user32.IsWindowVisible.argtypes = [wintypes.HWND]
        user32.IsWindowVisible.restype = wintypes.BOOL
        user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
        user32.GetWindowTextLengthW.restype = ctypes.c_int
        user32.GetWindowTextW.argtypes = [wintypes.HWND, ctypes.c_void_p, ctypes.c_int]
        user32.GetWindowTextW.restype = ctypes.c_int
        user32.IsIconic.argtypes = [wintypes.HWND]
        user32.IsIconic.restype = wintypes.BOOL
        user32.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
        user32.ShowWindow.restype = wintypes.BOOL
        user32.SetForegroundWindow.argtypes = [wintypes.HWND]
        user32.SetForegroundWindow.restype = wintypes.BOOL
        user32.BringWindowToTop.argtypes = [wintypes.HWND]
        user32.BringWindowToTop.restype = wintypes.BOOL

        needle = title_substr.lower()
        found_hwnd = None

        @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
        def _enum_cb(hwnd, _lp):
            nonlocal found_hwnd
            if not user32.IsWindowVisible(hwnd):
                return True
            n = user32.GetWindowTextLengthW(hwnd)
            if n <= 0 or n > 512:
                return True
            buf = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(hwnd, buf, n + 1)
            if needle in buf.value.lower():
                found_hwnd = hwnd
                return False
            return True

        user32.EnumWindows(_enum_cb, 0)
        if not found_hwnd:
            return False
        if user32.IsIconic(found_hwnd):
            user32.ShowWindow(found_hwnd, 9)  # SW_RESTORE
        user32.BringWindowToTop(found_hwnd)
        user32.SetForegroundWindow(found_hwnd)
        return True
    except Exception:
        return False


class _NOTIFYICONDATAW(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD),
        ("hWnd", wintypes.HWND),
        ("uID", wintypes.UINT),
        ("uFlags", wintypes.UINT),
        ("uCallbackMessage", wintypes.UINT),
        ("hIcon", wintypes.HICON),
        ("szTip", wintypes.WCHAR * 128),
        ("dwState", wintypes.DWORD),
        ("dwStateMask", wintypes.DWORD),
        ("szInfo", wintypes.WCHAR * 256),
        ("uVersion", wintypes.UINT),
        ("szInfoTitle", wintypes.WCHAR * 64),
        ("dwInfoFlags", wintypes.DWORD),
        ("guidItem", GUID),
        ("hBalloonIcon", wintypes.HICON),
    ]


def notify_windows(title: str, message: str, duration_s: float = 5.5) -> None:
    """Show a non-blocking Windows desktop notification balloon via Win32 Shell_NotifyIconW (zero dependencies)."""

    def _worker():
        user32 = ctypes.windll.user32
        shell32 = ctypes.windll.shell32
        user32.CreateWindowExW.argtypes = [
            wintypes.DWORD, wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD,
            ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
            wintypes.HWND, wintypes.HMENU, wintypes.HINSTANCE, ctypes.c_void_p,
        ]
        user32.CreateWindowExW.restype = wintypes.HWND
        user32.DestroyWindow.argtypes = [wintypes.HWND]
        user32.DestroyWindow.restype = wintypes.BOOL
        user32.LoadIconW.argtypes = [wintypes.HINSTANCE, ctypes.c_void_p]
        user32.LoadIconW.restype = wintypes.HICON
        shell32.Shell_NotifyIconW.argtypes = [wintypes.DWORD, ctypes.POINTER(_NOTIFYICONDATAW)]
        shell32.Shell_NotifyIconW.restype = wintypes.BOOL

        hwnd = user32.CreateWindowExW(0, "STATIC", "CS2ClipperNotify", 0, 0, 0, 0, 0, None, None, None, None)
        if not hwnd:
            return
        nid = _NOTIFYICONDATAW()
        nid.cbSize = ctypes.sizeof(_NOTIFYICONDATAW)
        nid.hWnd = hwnd
        nid.uID = int(time.time() * 1000) & 0xFFFF
        nid.uFlags = 0x00000002 | 0x00000004 | 0x00000010  # NIF_ICON | NIF_TIP | NIF_INFO
        nid.hIcon = user32.LoadIconW(None, ctypes.c_void_p(32516))  # IDI_INFORMATION
        nid.szTip = "CS2 Clipper"
        nid.szInfoTitle = (title or "CS2 Clipper")[:63]
        nid.szInfo = (message or "")[:255]
        nid.dwInfoFlags = 0x00000001  # NIIF_INFO
        try:
            if shell32.Shell_NotifyIconW(0, ctypes.byref(nid)):  # NIM_ADD
                time.sleep(max(1.5, min(10.0, duration_s)))
                shell32.Shell_NotifyIconW(2, ctypes.byref(nid))  # NIM_DELETE
        except Exception:
            pass
        finally:
            user32.DestroyWindow(hwnd)

    threading.Thread(target=_worker, daemon=True).start()


# ==================== WINDOWS DPAPI SECRET STORAGE ====================

CRYPTPROTECT_UI_FORBIDDEN = 0x1
_DPAPI_ENTROPY = b"CS2Clipper.SteamSync.v1"


class _DATA_BLOB(ctypes.Structure):
    _fields_ = [
        ("cbData", wintypes.DWORD),
        ("pbData", ctypes.POINTER(ctypes.c_ubyte)),
    ]


def _make_blob(raw: bytes) -> tuple[_DATA_BLOB, ctypes.Array]:
    buf = (ctypes.c_ubyte * len(raw)).from_buffer_copy(raw) if raw else (ctypes.c_ubyte * 1)()
    blob = _DATA_BLOB(len(raw), ctypes.cast(buf, ctypes.POINTER(ctypes.c_ubyte)))
    return blob, buf


def dpapi_encrypt(plaintext: bytes, entropy: bytes = _DPAPI_ENTROPY) -> bytes:
    """Encrypt bytes using Windows DPAPI (CryptProtectData) tied to the current Windows user."""
    crypt32 = ctypes.windll.crypt32
    kernel32 = ctypes.windll.kernel32
    crypt32.CryptProtectData.argtypes = [
        ctypes.POINTER(_DATA_BLOB), wintypes.LPCWSTR, ctypes.POINTER(_DATA_BLOB),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(_DATA_BLOB),
    ]
    crypt32.CryptProtectData.restype = wintypes.BOOL
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p

    in_blob, _in_buf = _make_blob(plaintext)
    ent_blob, _ent_buf = _make_blob(entropy)
    out_blob = _DATA_BLOB()

    ok = crypt32.CryptProtectData(
        ctypes.byref(in_blob),
        "CS2Clipper",
        ctypes.byref(ent_blob) if entropy else None,
        None,
        None,
        CRYPTPROTECT_UI_FORBIDDEN,
        ctypes.byref(out_blob),
    )
    if not ok:
        raise RuntimeError("Windows DPAPI CryptProtectData failed.")
    try:
        return ctypes.string_at(out_blob.pbData, out_blob.cbData)
    finally:
        if out_blob.pbData:
            kernel32.LocalFree(out_blob.pbData)


def dpapi_decrypt(ciphertext: bytes, entropy: bytes = _DPAPI_ENTROPY) -> bytes:
    """Decrypt bytes previously encrypted with dpapi_encrypt for the current Windows user."""
    if not ciphertext:
        raise ValueError("Empty encrypted payload.")
    crypt32 = ctypes.windll.crypt32
    kernel32 = ctypes.windll.kernel32
    crypt32.CryptUnprotectData.argtypes = [
        ctypes.POINTER(_DATA_BLOB), ctypes.c_void_p, ctypes.POINTER(_DATA_BLOB),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(_DATA_BLOB),
    ]
    crypt32.CryptUnprotectData.restype = wintypes.BOOL
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p

    in_blob, _in_buf = _make_blob(ciphertext)
    ent_blob, _ent_buf = _make_blob(entropy)
    out_blob = _DATA_BLOB()

    ok = crypt32.CryptUnprotectData(
        ctypes.byref(in_blob),
        None,
        ctypes.byref(ent_blob) if entropy else None,
        None,
        None,
        CRYPTPROTECT_UI_FORBIDDEN,
        ctypes.byref(out_blob),
    )
    if not ok:
        raise RuntimeError("Windows DPAPI CryptUnprotectData failed (wrong user or corrupted token).")
    try:
        return ctypes.string_at(out_blob.pbData, out_blob.cbData)
    finally:
        if out_blob.pbData:
            kernel32.LocalFree(out_blob.pbData)


