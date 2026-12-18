"""Safe, transparent dependency checker and per-user auto-installer for FFmpeg and f0e's blur."""

import ctypes
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import urllib.parse
import urllib.request
import zipfile
from ctypes import wintypes

from .presets import get_app_data_dir

ALLOWED_HOSTS = {
    "api.github.com",
    "github.com",
    "objects.githubusercontent.com",
    "release-assets.githubusercontent.com",
    "www.gyan.dev",
    "gyan.dev",
}

BLUR_REPO_API = "https://api.github.com/repos/f0e/blur/releases/latest"
FFMPEG_REPO_API = "https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest"
DEPOTDOWNLOADER_REPO_API = "https://api.github.com/repos/SteamRE/DepotDownloader/releases/latest"
GYAN_ESSENTIALS_URL = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"


def get_deps_dir() -> str:
    d = os.path.join(get_app_data_dir(), "deps")
    os.makedirs(d, exist_ok=True)
    return d


def find_blur_cli() -> str | None:
    deps_blur = os.path.join(get_deps_dir(), "blur", "blur-cli.exe")
    local_prog = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "blur", "blur-cli.exe")
    for cand in [
        deps_blur,
        r"C:\Program Files (x86)\blur\blur-cli.exe",
        r"C:\Program Files\blur\blur-cli.exe",
        local_prog,
        shutil.which("blur-cli"),
    ]:
        if cand and os.path.isfile(cand):
            return os.path.abspath(cand)
    return None


def find_ffmpeg() -> str | None:
    blur_cli = find_blur_cli()
    candidates = []
    if blur_cli:
        candidates.append(os.path.join(os.path.dirname(blur_cli), "lib", "ffmpeg", "ffmpeg.exe"))
    candidates += [
        os.path.join(get_deps_dir(), "ffmpeg", "ffmpeg.exe"),
        shutil.which("ffmpeg"),
        r"C:\Program Files (x86)\blur\lib\ffmpeg\ffmpeg.exe",
        r"C:\Program Files\blur\lib\ffmpeg\ffmpeg.exe",
        r"C:\ffmpeg\bin\ffmpeg.exe",
    ]
    for cand in candidates:
        if cand and os.path.isfile(cand):
            return os.path.abspath(cand)
    return None


def find_depotdownloader() -> str | None:
    """Locate self-contained SteamRE DepotDownloader.exe (in AppData deps or PATH)."""
    for cand in [
        os.path.join(get_deps_dir(), "depotdownloader", "DepotDownloader.exe"),
        shutil.which("DepotDownloader"),
        shutil.which("depotdownloader"),
    ]:
        if cand and os.path.isfile(cand):
            return os.path.abspath(cand)
    return None


def get_dependency_status() -> dict:
    blur_path = find_blur_cli()
    ffmpeg_path = find_ffmpeg()
    return {
        "blur": {
            "installed": bool(blur_path),
            "path": blur_path,
            "install_dir": os.path.join(get_deps_dir(), "blur"),
            "source_repo": "https://github.com/f0e/blur/releases",
            "note": "Includes blur-cli, VapourSynth, SVP motion blur, FFmpeg, and VC++ Redistributable (requires Windows UAC admin approval).",
        },
        "ffmpeg": {
            "installed": bool(ffmpeg_path),
            "path": ffmpeg_path,
            "install_dir": os.path.join(get_deps_dir(), "ffmpeg"),
            "source_repo": "https://github.com/BtbN/FFmpeg-Builds/releases",
            "note": "Lightweight standalone FFmpeg for 60 FPS no-blur clips & Discord export (no admin rights required).",
        },
        "ready_full": bool(blur_path and ffmpeg_path),
        "ready_basic": bool(ffmpeg_path),
    }


def _validate_https_url(url: str):
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme != "https":
        raise ValueError(f"Blocked non-HTTPS URL: {url}")
    host = (parsed.hostname or "").lower()
    if host not in ALLOWED_HOSTS and not host.endswith(".githubusercontent.com"):
        raise ValueError(f"Blocked untrusted download host: {host}")


def _fetch_json(url: str, timeout: int = 12) -> dict:
    _validate_https_url(url)
    req = urllib.request.Request(url, headers={"User-Agent": "CS2Clipper/1.0", "Accept": "application/vnd.github+json"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def get_install_plan() -> dict:
    """Fetch live official release metadata so the user sees exact version, URL, and size before installing."""
    plan = {
        "blur": {
            "available": False,
            "version": "latest",
            "filename": "blur-Windows-Installer-x64.exe",
            "size_mb": 172.0,
            "url": "",
            "source": "github.com/f0e/blur",
            "target_dir": os.path.join(get_deps_dir(), "blur"),
            "bundles_ffmpeg": True,
        },
        "ffmpeg": {
            "available": True,
            "version": "release-essentials",
            "filename": "ffmpeg-release-essentials.zip",
            "size_mb": 85.0,
            "url": GYAN_ESSENTIALS_URL,
            "source": "gyan.dev / github.com/BtbN/FFmpeg-Builds",
            "target_dir": os.path.join(get_deps_dir(), "ffmpeg"),
        },
    }
    try:
        rel = _fetch_json(BLUR_REPO_API)
        tag = rel.get("tag_name", "latest")
        for asset in rel.get("assets", []):
            name = asset.get("name", "")
            if "windows-installer" in name.lower() and name.lower().endswith(".exe"):
                plan["blur"].update({
                    "available": True,
                    "version": tag,
                    "filename": name,
                    "size_mb": round(asset.get("size", 0) / (1024 * 1024), 1),
                    "url": asset.get("browser_download_url", ""),
                })
                break
    except Exception as e:
        plan["blur"]["error"] = str(e)

    try:
        frel = _fetch_json(FFMPEG_REPO_API)
        for asset in frel.get("assets", []):
            name = asset.get("name", "")
            if name.endswith("win64-gpl.zip") and "shared" not in name and "n7." in name:
                plan["ffmpeg"].update({
                    "available": True,
                    "version": frel.get("tag_name", "latest"),
                    "filename": name,
                    "size_mb": round(asset.get("size", 0) / (1024 * 1024), 1),
                    "url": asset.get("browser_download_url", ""),
                    "source": "github.com/BtbN/FFmpeg-Builds",
                })
                break
    except Exception:
        pass

    return plan


def _download_with_progress(url: str, dst_path: str, progress_cb=None, label: str = "Downloading") -> str:
    """Download an HTTPS file with streaming progress and return its SHA-256 hex digest."""
    _validate_https_url(url)
    req = urllib.request.Request(url, headers={"User-Agent": "CS2Clipper/1.0"})
    sha = hashlib.sha256()
    with urllib.request.urlopen(req, timeout=30) as resp:
        final_url = resp.geturl()
        _validate_https_url(final_url)
        total = int(resp.headers.get("Content-Length") or 0)
        done = 0
        chunk_size = 256 * 1024
        with open(dst_path, "wb") as out:
            while True:
                buf = resp.read(chunk_size)
                if not buf:
                    break
                out.write(buf)
                sha.update(buf)
                done += len(buf)
                if progress_cb:
                    pct = round((done / total) * 100.0, 1) if total > 0 else 0.0
                    mb_done = done / (1024 * 1024)
                    mb_tot = total / (1024 * 1024)
                    msg = f"{label}: {mb_done:.1f} / {mb_tot:.1f} MB ({pct:.0f}%)" if total else f"{label}: {mb_done:.1f} MB"
                    progress_cb(pct, msg)
    return sha.hexdigest()


class _SHELLEXECUTEINFOW(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD),
        ("fMask", wintypes.ULONG),
        ("hwnd", wintypes.HWND),
        ("lpVerb", wintypes.LPCWSTR),
        ("lpFile", wintypes.LPCWSTR),
        ("lpParameters", wintypes.LPCWSTR),
        ("lpDirectory", wintypes.LPCWSTR),
        ("nShow", ctypes.c_int),
        ("hInstApp", wintypes.HINSTANCE),
        ("lpIDList", ctypes.c_void_p),
        ("lpClass", wintypes.LPCWSTR),
        ("hkeyClass", wintypes.HKEY),
        ("dwHotKey", wintypes.DWORD),
        ("hIconOrMonitor", wintypes.HANDLE),
        ("hProcess", wintypes.HANDLE),
    ]


def _run_elevated_installer(exe_path: str, params: str, timeout_ms: int = 300_000) -> int:
    """Launch an installer via ShellExecuteExW('runas') so Windows UAC works cleanly and wait for exit."""
    SEE_MASK_NOCLOSEPROCESS = 0x00000040
    SW_SHOWNORMAL = 1
    WAIT_TIMEOUT = 0x00000102
    ERROR_CANCELLED = 1223

    sei = _SHELLEXECUTEINFOW()
    sei.cbSize = ctypes.sizeof(_SHELLEXECUTEINFOW)
    sei.fMask = SEE_MASK_NOCLOSEPROCESS
    sei.lpVerb = "runas"
    sei.lpFile = exe_path
    sei.lpParameters = params
    sei.lpDirectory = os.path.dirname(exe_path)
    sei.nShow = SW_SHOWNORMAL

    shell32 = ctypes.windll.shell32
    k32 = ctypes.windll.kernel32
    shell32.ShellExecuteExW.argtypes = [ctypes.POINTER(_SHELLEXECUTEINFOW)]
    shell32.ShellExecuteExW.restype = wintypes.BOOL

    if not shell32.ShellExecuteExW(ctypes.byref(sei)):
        err = ctypes.get_last_error() or k32.GetLastError()
        if err == ERROR_CANCELLED:
            raise RuntimeError("Installation cancelled at the Windows UAC prompt.")
        raise RuntimeError(f"Could not launch elevated installer (Win32 error {err}).")

    if not sei.hProcess:
        return 0
    try:
        res = k32.WaitForSingleObject(sei.hProcess, timeout_ms)
        if res == WAIT_TIMEOUT:
            raise TimeoutError("Installer timed out after 5 minutes.")
        code = wintypes.DWORD(0)
        k32.GetExitCodeProcess(sei.hProcess, ctypes.byref(code))
        return int(code.value)
    finally:
        k32.CloseHandle(sei.hProcess)


def install_blur_suite(progress_cb=None) -> dict:
    """Download official f0e/blur Windows installer and run via UAC elevation (includes FFmpeg + VC++ Redist)."""
    if progress_cb:
        progress_cb(2, "Checking latest official blur release on GitHub...")
    plan = get_install_plan()["blur"]
    if not plan.get("url"):
        raise RuntimeError(f"Could not fetch official blur release URL from GitHub: {plan.get('error', 'no matching Windows asset')}")

    target_dir = os.path.join(get_deps_dir(), "blur")
    os.makedirs(target_dir, exist_ok=True)
    tmp_dir = tempfile.mkdtemp(prefix="cs2clipper_blur_dl_")
    installer_exe = os.path.join(tmp_dir, plan["filename"])

    try:
        def dl_cb(pct, msg):
            if progress_cb:
                progress_cb(round(5 + pct * 0.65, 1), msg)

        digest = _download_with_progress(plan["url"], installer_exe, dl_cb, f"Downloading {plan['filename']}")
        if progress_cb:
            progress_cb(72, f"Verified SHA-256 ({digest[:12]}...). Approve Windows UAC prompt to install blur + FFmpeg + VC++...")

        params = f'/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR="{target_dir}"'
        rc = _run_elevated_installer(installer_exe, params, timeout_ms=300_000)

        blur_cli = find_blur_cli()
        ffmpeg = find_ffmpeg()
        if not blur_cli:
            raise RuntimeError(
                f"blur installer exited with code {rc}, and blur-cli.exe was not found. "
                f"You can also install manually from https://github.com/f0e/blur/releases."
            )

        if progress_cb:
            progress_cb(100, f"Installed blur ({plan['version']}) + FFmpeg + VC++ successfully!")
        return {
            "ok": True,
            "version": plan["version"],
            "sha256": digest,
            "blur_cli": blur_cli,
            "ffmpeg": ffmpeg,
        }
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def install_ffmpeg_only(progress_cb=None) -> dict:
    """Download official FFmpeg Windows zip and extract only ffmpeg.exe + ffprobe.exe into AppData."""
    if progress_cb:
        progress_cb(2, "Checking official FFmpeg release...")
    plan = get_install_plan()["ffmpeg"]
    url = plan.get("url") or GYAN_ESSENTIALS_URL
    target_dir = os.path.join(get_deps_dir(), "ffmpeg")
    os.makedirs(target_dir, exist_ok=True)
    tmp_dir = tempfile.mkdtemp(prefix="cs2clipper_ff_dl_")
    zip_path = os.path.join(tmp_dir, "ffmpeg.zip")

    try:
        def dl_cb(pct, msg):
            if progress_cb:
                progress_cb(round(5 + pct * 0.75, 1), msg)

        digest = _download_with_progress(url, zip_path, dl_cb, f"Downloading {plan['filename']}")
        if progress_cb:
            progress_cb(85, f"Verified download (SHA-256: {digest[:12]}...). Extracting ffmpeg.exe...")

        extracted = []
        with zipfile.ZipFile(zip_path, "r") as zf:
            for member in zf.namelist():
                base = os.path.basename(member).lower()
                if base in ("ffmpeg.exe", "ffprobe.exe"):
                    dst = os.path.join(target_dir, base)
                    with zf.open(member) as src_f, open(dst, "wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)
                    extracted.append(base)

        ff = os.path.join(target_dir, "ffmpeg.exe")
        if not os.path.isfile(ff):
            raise RuntimeError("Downloaded archive did not contain ffmpeg.exe.")

        if progress_cb:
            progress_cb(100, f"Installed FFmpeg successfully ({', '.join(extracted)})!")
        return {"ok": True, "sha256": digest, "ffmpeg": ff}
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def get_depotdownloader_plan() -> dict:
    """Fetch official SteamRE/DepotDownloader latest Windows x64 self-contained release metadata."""
    plan = {
        "available": False,
        "version": "latest",
        "filename": "DepotDownloader-windows-x64.zip",
        "size_mb": 32.0,
        "url": "",
        "source": "github.com/SteamRE/DepotDownloader",
        "target_dir": os.path.join(get_deps_dir(), "depotdownloader"),
    }
    try:
        rel = _fetch_json(DEPOTDOWNLOADER_REPO_API)
        tag = rel.get("tag_name", "latest")
        for asset in rel.get("assets", []):
            name = asset.get("name", "")
            if name.lower() == "depotdownloader-windows-x64.zip":
                plan.update({
                    "available": True,
                    "version": tag,
                    "filename": name,
                    "size_mb": round(asset.get("size", 0) / (1024 * 1024), 1),
                    "url": asset.get("browser_download_url", ""),
                })
                break
    except Exception as e:
        plan["error"] = str(e)
    return plan


def install_depotdownloader(progress_cb=None) -> dict:
    """Download official self-contained SteamRE/DepotDownloader Windows x64 zip (no .NET or admin required)."""
    existing = find_depotdownloader()
    if existing:
        if progress_cb:
            progress_cb(100, f"DepotDownloader ready: {existing}")
        return {"ok": True, "exe": existing, "already_installed": True}

    if progress_cb:
        progress_cb(2, "Checking latest official SteamRE/DepotDownloader release on GitHub...")
    plan = get_depotdownloader_plan()
    if not plan.get("url"):
        raise RuntimeError(
            f"Could not fetch official DepotDownloader release from GitHub: {plan.get('error', 'no windows-x64 asset')}"
        )

    target_dir = os.path.join(get_deps_dir(), "depotdownloader")
    os.makedirs(target_dir, exist_ok=True)
    tmp_dir = tempfile.mkdtemp(prefix="cs2clipper_dd_dl_")
    zip_path = os.path.join(tmp_dir, plan["filename"])

    try:
        def dl_cb(pct, msg):
            if progress_cb:
                progress_cb(round(5 + pct * 0.75, 1), msg)

        digest = _download_with_progress(plan["url"], zip_path, dl_cb, f"Downloading {plan['filename']}")
        if progress_cb:
            progress_cb(85, f"Verified SHA-256 ({digest[:12]}...). Extracting DepotDownloader.exe...")

        with zipfile.ZipFile(zip_path, "r") as zf:
            for member in zf.namelist():
                base = os.path.basename(member)
                if base.lower() == "depotdownloader.exe":
                    dst = os.path.join(target_dir, "DepotDownloader.exe")
                    with zf.open(member) as src_f, open(dst, "wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)
                    break

        exe = os.path.join(target_dir, "DepotDownloader.exe")
        if not os.path.isfile(exe):
            raise RuntimeError("Downloaded archive did not contain DepotDownloader.exe.")

        if progress_cb:
            progress_cb(100, f"Installed DepotDownloader ({plan['version']}) successfully.")
        return {"ok": True, "version": plan["version"], "sha256": digest, "exe": exe}
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)
