"""Cross-PC Steam, CS2, GPU, monitor, and crash-safe config management for Windows."""

import ctypes
import glob
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import threading
import time

from .presets import get_app_data_dir

_APP_LOG_LOCK = threading.Lock()
_APP_LOG_MAX_BYTES = 2 * 1024 * 1024  # 2 MB rolling log


def app_log(msg: str, level: str = "INFO") -> None:
    """Append a timestamped diagnostic line to rolling %LOCALAPPDATA%\\CS2Clipper\\app.log."""
    try:
        log_path = os.path.join(get_app_data_dir(), "app.log")
        ts = time.strftime("%Y-%m-%d %H:%M:%S")
        line = f"[{ts}] [{level}] {msg}\n"
        with _APP_LOG_LOCK:
            if os.path.isfile(log_path) and os.path.getsize(log_path) >= _APP_LOG_MAX_BYTES:
                bak = log_path + ".1"
                try:
                    os.replace(log_path, bak)
                except OSError:
                    pass
            with open(log_path, "a", encoding="utf-8", errors="replace") as f:
                f.write(line)
    except Exception:
        pass

STEAMID64_BASE = 76561197960265728

ES_CONTINUOUS = 0x80000000
ES_SYSTEM_REQUIRED = 0x00000001
ES_DISPLAY_REQUIRED = 0x00000002

CFG_BACKUP_FILES = [
    "cs2_machine_convars.vcfg",
    "cs2_user_convars_0_slot0.vcfg",
    "cs2_video.txt",
]


def get_bundle_root() -> str:
    """Return directory containing package resources (works in dev & PyInstaller builds)."""
    if getattr(sys, "frozen", False) and hasattr(sys, "_MEIPASS"):
        return os.path.join(sys._MEIPASS, "cs2clipper")
    return os.path.dirname(os.path.abspath(__file__))


def get_monitor_resolution() -> tuple[int, int]:
    """Return primary physical monitor resolution (DPI-aware)."""
    try:
        user32 = ctypes.windll.user32
        try:
            ctypes.windll.shcore.SetProcessDpiAwareness(2)  # Per-monitor DPI aware
        except Exception:
            try:
                user32.SetProcessDPIAware()
            except Exception:
                pass
        w = int(user32.GetSystemMetrics(0))
        h = int(user32.GetSystemMetrics(1))
        if w >= 640 and h >= 480:
            return w, h
    except Exception:
        pass
    return 1920, 1080


def find_steam_path() -> str | None:
    """Locate Steam install via HKCU/HKLM registry or common drives."""
    try:
        import winreg
        for root, subkey, valname in [
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
        ]:
            try:
                with winreg.OpenKey(root, subkey) as k:
                    val, _ = winreg.QueryValueEx(k, valname)
                    if val and os.path.isdir(val):
                        return os.path.normpath(val)
            except OSError:
                continue
    except Exception:
        pass

    for drive in ("C", "D", "E", "F", "G"):
        for sub in (r"Program Files (x86)\Steam", r"Program Files\Steam", "Steam"):
            cand = f"{drive}:\\{sub}"
            if os.path.isdir(cand) and os.path.exists(os.path.join(cand, "steam.exe")):
                return cand
    return None


def find_csgo_dir(steam_path: str | None = None, override: str = "") -> str | None:
    """Locate CS2 game/csgo directory across primary & secondary Steam libraries."""
    if override:
        ov = os.path.normpath(override.strip().strip('"'))
        for cand in [
            ov,
            os.path.join(ov, "game", "csgo"),
            os.path.join(ov, "csgo"),
        ]:
            if os.path.isdir(cand) and os.path.isfile(os.path.normpath(os.path.join(cand, r"..\bin\win64\cs2.exe"))):
                return cand

    steam_path = steam_path or find_steam_path()
    candidates = []
    if steam_path:
        candidates.append(os.path.join(steam_path, r"steamapps\common\Counter-Strike Global Offensive\game\csgo"))
        vdf = os.path.join(steam_path, r"steamapps\libraryfolders.vdf")
        if os.path.isfile(vdf):
            try:
                with open(vdf, encoding="utf-8", errors="replace") as f:
                    txt = f.read()
                for m in re.finditer(r'"path"\s+"([^"]+)"', txt):
                    lib = m.group(1).replace("\\\\", "\\").replace("/", "\\")
                    candidates.append(os.path.join(lib, r"steamapps\common\Counter-Strike Global Offensive\game\csgo"))
            except Exception:
                pass

    for drive in ("C", "D", "E", "F", "G"):
        for sub in (
            r"SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\csgo",
            r"Games\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo",
            r"Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo",
        ):
            candidates.append(f"{drive}:\\{sub}")

    seen = set()
    for c in candidates:
        norm = os.path.normpath(c)
        if norm.lower() in seen:
            continue
        seen.add(norm.lower())
        cs2_exe = os.path.normpath(os.path.join(norm, r"..\bin\win64\cs2.exe"))
        if os.path.isdir(norm) and os.path.isfile(cs2_exe):
            return norm
    return None


def detect_steam_accounts(steam_path: str | None = None) -> list[dict]:
    """Return all Steam accounts in loginusers.vdf sorted with most-recent active account first."""
    steam_path = steam_path or find_steam_path()
    if not steam_path:
        return []
    vdf = os.path.join(steam_path, r"config\loginusers.vdf")
    if not os.path.isfile(vdf):
        return []
    try:
        txt = open(vdf, encoding="utf-8", errors="replace").read()
    except Exception:
        return []

    accounts = []
    for m in re.finditer(r'"(7656119\d+)"\s*\{([^}]*)\}', txt, re.DOTALL):
        sid = int(m.group(1))
        body = m.group(2)
        pm = re.search(r'"PersonaName"\s+"([^"]*)"', body)
        tm = re.search(r'"Timestamp"\s+"(\d+)"', body, re.IGNORECASE)
        rm = re.search(r'"MostRecent"\s+"1"', body, re.IGNORECASE)
        aid = sid - STEAMID64_BASE
        cfg_dir = os.path.join(steam_path, "userdata", str(aid), "730", "local", "cfg")
        accounts.append({
            "steamid64": str(sid),
            "accountid": aid,
            "persona": pm.group(1) if pm else f"Steam_{aid}",
            "most_recent": bool(rm),
            "timestamp": int(tm.group(1)) if tm else 0,
            "has_cs2_cfg": os.path.isdir(cfg_dir),
            "cfg_dir": cfg_dir,
        })
    accounts.sort(key=lambda a: (1 if a["most_recent"] else 0, a["timestamp"]), reverse=True)
    return accounts


def detect_active_user_cfg_dir(steam_path: str | None = None, preferred_accountid: int | None = None) -> str | None:
    """Find the active CS2 local cfg directory, even across multi-account Steam installs."""
    steam_path = steam_path or find_steam_path()
    if not steam_path:
        return None
    if preferred_accountid:
        cand = os.path.join(steam_path, "userdata", str(preferred_accountid), "730", "local", "cfg")
        if os.path.isdir(cand):
            return cand

    accounts = detect_steam_accounts(steam_path)
    for acc in accounts:
        if acc["has_cs2_cfg"]:
            return acc["cfg_dir"]

    # Fallback: pick most recently modified userdata/*/730/local/cfg
    pattern = os.path.join(steam_path, "userdata", "*", "730", "local", "cfg")
    dirs = [d for d in glob.glob(pattern) if os.path.isdir(d)]
    if dirs:
        dirs.sort(key=lambda d: os.path.getmtime(d), reverse=True)
        return dirs[0]
    return None


def read_cs2_patch_info(csgo_dir: str | None) -> dict:
    """Read installed CS2 PatchVersion string and numeric protocol from game/csgo/steam.inf."""
    info = {"patch_version": None, "protocol": None, "version_date": None}
    if not csgo_dir:
        return info
    inf = os.path.join(csgo_dir, "steam.inf")
    if not os.path.isfile(inf):
        return info
    try:
        txt = open(inf, encoding="utf-8", errors="replace").read()
        m = re.search(r"PatchVersion\s*=\s*([0-9.]+)", txt)
        if m:
            info["patch_version"] = m.group(1).strip()
            digits = info["patch_version"].replace(".", "")
            if digits.isdigit():
                info["protocol"] = int(digits)
        md = re.search(r"VersionDate\s*=\s*([^\r\n]+)", txt)
        if md:
            info["version_date"] = md.group(1).strip()
    except Exception:
        pass
    return info


def read_cs2_protocol_version(csgo_dir: str | None) -> int | None:
    """Read installed CS2 network protocol integer from game/csgo/steam.inf (e.g. PatchVersion=1.42.0.2 -> 14202)."""
    return read_cs2_patch_info(csgo_dir).get("protocol")


def _file_contains_bytes_chunked(path: str, needle: bytes, chunk_size: int = 1024 * 1024) -> bool:
    """Stream-search a large binary file in 1 MB chunks with overlap (avoids reading 100+ MB DLLs into RAM)."""
    overlap = max(32, len(needle))
    prev = b""
    with open(path, "rb") as f:
        while True:
            buf = f.read(chunk_size)
            if not buf:
                return False
            if needle in (prev + buf):
                return True
            prev = buf[-overlap:]


def cs2_supports_playdemo_range(csgo_dir: str | None) -> bool:
    """Return True if this CS2 build supports 'playdemo <dem> start=<t> end=<t> --startmovie ...'.

    Older Valve beta branches (e.g. 1.40.8.8, 1.41.2.9) predate inline start=/end= flags in playdemo
    and ignore them, causing --startmovie to record from tick 0. Checking engine2.dll detects this
    directly without guessing a version cutoff.
    """
    if not csgo_dir:
        return True
    engine_dll = os.path.normpath(os.path.join(csgo_dir, r"..\bin\win64\engine2.dll"))
    if not os.path.isfile(engine_dll):
        return True
    try:
        if _file_contains_bytes_chunked(engine_dll, b"start="):
            return True
    except OSError:
        return True
    client_dll = os.path.join(csgo_dir, "bin", "win64", "client.dll")
    if os.path.isfile(client_dll):
        try:
            if _file_contains_bytes_chunked(client_dll, b"start="):
                return True
        except OSError:
            pass
    return False


# Fallback public Valve CS2 checkpoint branches if Steam appinfo.vdf cannot be parsed
_FALLBACK_CS2_BETAS = [
    ("1.40.8.8", 14088, "16-Jul-2025"),
    ("1.41.2.9", 14129, "19-Jan-2026"),
    ("1.41.4.1", 14141, "19-Apr-2026"),
    ("1.41.6.7", 14167, "06-Jul-2026"),
    ("1.41.8.1", 14181, "21-Sep-2026"),
    ("1.42.0.0", 14200, ""),
    ("1.42.0.1", 14201, ""),
]


def _scan_appinfo_bytes_for_betas(data: bytes, found: dict[str, dict]):
    """Parse Valve CS2 1.4x+ beta branch names and forward-anchored dates from raw appinfo bytes."""
    for m in re.finditer(rb"\b(1\.[4-9]\d\.\d+\.\d+)\b", data):
        ver = m.group(1).decode("ascii")
        digits = ver.replace(".", "")
        if not digits.isdigit():
            continue
        proto = int(digits)
        # Forward-only match right after the branch string so adjacent branch dates never bleed across entries
        after = data[m.end():m.end() + 36]
        dm = re.match(rb"\s*\((\d{1,2}-[A-Za-z]{3}-\d{4})\)", after)
        date_str = dm.group(1).decode("ascii") if dm else ""
        if ver not in found or (date_str and not found[ver]["date"]):
            found[ver] = {"name": ver, "protocol": proto, "date": date_str}


def detect_cs2_beta_branches(steam_path: str | None = None) -> list[dict]:
    """Read Valve's published CS2 1.4x beta branches from local Steam appcache (legacy appinfo.vdf and 2026 sharded appinfo_*.vdf)."""
    steam_path = steam_path or find_steam_path()
    found: dict[str, dict] = {}
    if steam_path:
        vdf_files = []
        legacy_vdf = os.path.join(steam_path, "appcache", "appinfo.vdf")
        if os.path.isfile(legacy_vdf):
            vdf_files.append(legacy_vdf)
        sharded = sorted(glob.glob(os.path.join(steam_path, "appcache", "appinfo", "appinfo_*.vdf")))
        vdf_files.extend(sharded)

        for vdf in vdf_files:
            try:
                with open(vdf, "rb") as f:
                    data = f.read()
                _scan_appinfo_bytes_for_betas(data, found)
            except Exception:
                continue

    if not found:
        for name, proto, dt in _FALLBACK_CS2_BETAS:
            found[name] = {"name": name, "protocol": proto, "date": dt}

    return sorted(found.values(), key=lambda b: b["protocol"])


def find_appmanifest_730(csgo_dir: str | None, steam_path: str | None = None) -> str | None:
    """Locate steamapps/appmanifest_730.acf for the Steam library holding csgo_dir."""
    candidates = []
    if csgo_dir:
        # .../steamapps/common/Counter-Strike Global Offensive/game/csgo -> climb 4 levels to steamapps
        p = os.path.normpath(os.path.join(csgo_dir, "..", "..", "..", "..", "appmanifest_730.acf"))
        candidates.append(p)
    steam_path = steam_path or find_steam_path()
    if steam_path:
        candidates.append(os.path.join(steam_path, "steamapps", "appmanifest_730.acf"))
    for c in candidates:
        if c and os.path.isfile(c):
            return c
    return None


def read_steam_app_state(csgo_dir: str | None, steam_path: str | None = None) -> dict:
    """Read live CS2 beta branch & download/update state from appmanifest_730.acf (read-only)."""
    info = {
        "beta_key": "",          # "" = Live (None), or branch name e.g. "1.41.2.9"
        "state_flags": 4,        # 4 = Fully installed & ready
        "updating": False,
        "bytes_downloaded": 0,
        "bytes_to_download": 0,
        "progress_pct": 100.0,
        "patch_version": None,
        "protocol": None,
    }
    pinfo = read_cs2_patch_info(csgo_dir)
    info["patch_version"] = pinfo["patch_version"]
    info["protocol"] = pinfo["protocol"]

    acf = find_appmanifest_730(csgo_dir, steam_path)
    if not acf:
        return info
    try:
        txt = open(acf, encoding="utf-8", errors="replace").read()
        mb = re.search(r'"BetaKey"\s+"([^"]*)"', txt, re.IGNORECASE)
        if mb:
            bk = mb.group(1).strip()
            info["beta_key"] = "" if bk.lower() in ("public", "none") else bk
        ms = re.search(r'"StateFlags"\s+"(\d+)"', txt)
        if ms:
            sf = int(ms.group(1))
            info["state_flags"] = sf
            info["updating"] = (sf != 4)
        md = re.search(r'"BytesDownloaded"\s+"(\d+)"', txt)
        mt = re.search(r'"BytesToDownload"\s+"(\d+)"', txt)
        if md and mt:
            dl, tot = int(md.group(1)), int(mt.group(1))
            info["bytes_downloaded"] = dl
            info["bytes_to_download"] = tot
            if tot > 0:
                info["progress_pct"] = round(min(100.0, (dl / tot) * 100.0), 1)
    except Exception:
        pass
    return info


def inspect_cs2_builds(main_csgo_dir: str | None, extra_dirs: list[str] | None = None) -> list[dict]:
    """Inspect main CS2 folder + any user-configured archived CS2 build folders."""
    builds = []
    seen = set()

    def _add(raw_dir: str, is_main: bool):
        if not raw_dir:
            return
        resolved = find_csgo_dir(override=raw_dir)
        if not resolved or resolved.lower() in seen:
            return
        seen.add(resolved.lower())
        pinfo = read_cs2_patch_info(resolved)
        builds.append({
            "csgo_dir": resolved,
            "patch_version": pinfo["patch_version"] or "unknown",
            "protocol": pinfo["protocol"],
            "version_date": pinfo["version_date"] or "",
            "is_main": is_main,
        })

    if main_csgo_dir:
        _add(main_csgo_dir, True)
    for d in extra_dirs or []:
        _add(d, False)
    return builds


def is_protocol_compatible(demo_protocol: int | None, build_protocol: int | None, branches: list[dict]) -> bool:
    """Return True iff build_protocol >= demo_protocol, within 25 protocol steps, and no major breaking checkpoint
    satisfies demo_protocol <= checkpoint < build_protocol."""
    if not demo_protocol or not build_protocol:
        return True
    if demo_protocol > build_protocol:
        return False
    if build_protocol - demo_protocol > 25:
        return False
    # Check published Valve major checkpoint branches (ignore undated minor hotfix branches within 5 of build_protocol,
    # e.g. 1.42.0.0 / 1.42.0.1 vs 1.42.0.2, while strictly respecting every dated major breaking checkpoint!)
    for b in branches:
        bp = b["protocol"]
        is_major = bool(b.get("date")) or (build_protocol - bp > 5)
        if is_major and demo_protocol <= bp < build_protocol:
            return False
    return True


def resolve_demo_build_requirement(
    demo_protocol: int | None,
    main_protocol: int | None,
    active_beta: str,
    branches: list[dict],
    builds: list[dict],
) -> dict:
    """Determine whether a demo plays now, via an archived build folder, or needs a Steam Beta switch."""
    if not demo_protocol:
        return {"compatible_now": True, "archived_csgo_dir": None, "target_beta": None, "label": ""}

    # 1. Check main installed CS2 build first
    if is_protocol_compatible(demo_protocol, main_protocol, branches):
        return {"compatible_now": True, "archived_csgo_dir": None, "target_beta": None, "label": ""}

    # 2. Check extra archived CS2 build folders (zero Steam beta switching needed!)
    for b in builds:
        if not b["is_main"] and is_protocol_compatible(demo_protocol, b["protocol"], branches):
            return {
                "compatible_now": True,
                "archived_csgo_dir": b["csgo_dir"],
                "target_beta": None,
                "label": f"Archived {b['patch_version']}",
            }

    # 3. Otherwise, find the exact Valve Steam Beta branch (smallest branch with protocol >= demo_protocol)
    #    If demo_protocol is newer than all checkpoint branches (or newer than current beta), it needs Live ("None")
    candidates = [b for b in branches if b["protocol"] >= demo_protocol]
    if candidates:
        best = candidates[0]
        # If the best checkpoint is within ~10 of the latest known branch AND we're on an older beta, prefer Live ("None")
        max_branch_proto = max((b["protocol"] for b in branches), default=0)
        if active_beta and best["protocol"] >= max_branch_proto - 5:
            return {
                "compatible_now": False,
                "archived_csgo_dir": None,
                "target_beta": "",  # "" means Live ("None")
                "target_protocol": best["protocol"],
                "label": "Needs Live (None)",
            }
        return {
            "compatible_now": False,
            "archived_csgo_dir": None,
            "target_beta": best["name"],
            "target_protocol": best["protocol"],
            "label": f"Needs Beta {best['name']}",
        }

    # Newer than every archived beta -> needs Live ("None")
    return {
        "compatible_now": False,
        "archived_csgo_dir": None,
        "target_beta": "",
        "target_protocol": demo_protocol,
        "label": "Needs Live (None)",
    }


_ASPECT_MODE_LABELS = {
    "0": "4:3 Normal",
    "1": "16:9 Widescreen",
    "2": "16:10 Widescreen",
}


def aspect_ratio_mode_for_res(width: int, height: int) -> tuple[str, str]:
    """Return CS2 cs2_video.txt setting.aspectratiomode ('0'=4:3 Normal, '1'=16:9, '2'=16:10) and label for width x height.

    Stretched 5:4 (e.g. 1280x1024) and 4:3 (e.g. 1280x960, 1440x1080, 1024x768) resolutions MUST use
    aspectratiomode '0' (Normal 4:3) in CS2 rather than '1' (16:9 Widescreen).
    """
    if width <= 0 or height <= 0:
        return "1", _ASPECT_MODE_LABELS["1"]
    ratio = width / height
    if ratio <= 1.45:
        return "0", _ASPECT_MODE_LABELS["0"]
    if ratio <= 1.66:
        return "2", _ASPECT_MODE_LABELS["2"]
    return "1", _ASPECT_MODE_LABELS["1"]


def read_cs2_video_info(user_cfg_dir: str | None) -> dict:
    """Read current CS2 resolution, aspect ratio, setting.aspectratiomode, and video.txt path safely."""
    info = {
        "width": 1920,
        "height": 1080,
        "aspect": "16:9",
        "aspect_mode": None,
        "aspect_mode_label": None,
        "expected_aspect_mode": "1",
        "expected_aspect_label": _ASPECT_MODE_LABELS["1"],
        "aspect_mismatch": False,
        "video_txt": None,
        "readonly": False,
    }
    if not user_cfg_dir:
        return info
    vtxt = os.path.join(user_cfg_dir, "cs2_video.txt")
    if not os.path.isfile(vtxt):
        return info
    info["video_txt"] = vtxt
    try:
        mode = os.stat(vtxt).st_mode
        info["readonly"] = not bool(mode & stat.S_IWRITE)
        txt = open(vtxt, encoding="utf-8", errors="replace").read()
        mw = re.search(r'"setting\.defaultres"\s+"(\d+)"', txt)
        mh = re.search(r'"setting\.defaultresheight"\s+"(\d+)"', txt)
        ma = re.search(r'"setting\.aspectratiomode"\s+"(\d+)"', txt)
        if ma:
            am = ma.group(1)
            info["aspect_mode"] = am
            info["aspect_mode_label"] = _ASPECT_MODE_LABELS.get(am, f"mode {am}")
        if mw and mh:
            w, h = int(mw.group(1)), int(mh.group(1))
            if w >= 640 and h >= 480:
                info["width"], info["height"] = w, h
                ratio = w / h
                if abs(ratio - 16 / 9) < 0.05:
                    info["aspect"] = "16:9"
                elif abs(ratio - 4 / 3) < 0.05:
                    info["aspect"] = "4:3"
                elif abs(ratio - 5 / 4) < 0.05:
                    info["aspect"] = "5:4"
                elif abs(ratio - 16 / 10) < 0.05:
                    info["aspect"] = "16:10"
                elif ratio > 2.0:
                    info["aspect"] = "21:9"
                else:
                    info["aspect"] = f"{w}:{h}"
                exp_mode, exp_lbl = aspect_ratio_mode_for_res(w, h)
                info["expected_aspect_mode"] = exp_mode
                info["expected_aspect_label"] = exp_lbl
                if info["aspect_mode"] is not None and info["aspect_mode"] != exp_mode:
                    info["aspect_mismatch"] = True
    except Exception:
        pass
    return info


def is_process_running(exe_name: str) -> bool:
    try:
        p = subprocess.run(
            ["tasklist", "/FI", f"IMAGENAME eq {exe_name}"],
            capture_output=True, text=True, creationflags=0x08000000,
        )
        return exe_name.lower() in p.stdout.lower()
    except Exception:
        return False


def close_cs2():
    subprocess.run(["taskkill", "/IM", "cs2.exe"], capture_output=True, creationflags=0x08000000)
    for _ in range(16):
        if not is_process_running("cs2.exe"):
            return True
        time.sleep(0.5)
    subprocess.run(["taskkill", "/F", "/IM", "cs2.exe"], capture_output=True, creationflags=0x08000000)
    time.sleep(1.0)
    return not is_process_running("cs2.exe")


def detect_gpu_names() -> list[str]:
    """Query Windows GPU adapter names without flashing a console window."""
    try:
        p = subprocess.run(
            ["powershell", "-NoProfile", "-Command",
             "(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) -join '|'"],
            capture_output=True, text=True, timeout=6, creationflags=0x08000000,
        )
        if p.returncode == 0 and p.stdout.strip():
            return [g.strip() for g in p.stdout.strip().split("|") if g.strip()]
    except Exception:
        pass
    return []


def probe_gpu_encoder(ffmpeg_path: str | None) -> dict:
    """Live-probe NVIDIA NVENC, AMD AMF, and Intel QSV via a tiny 0.05s FFmpeg encode."""
    if not ffmpeg_path or not os.path.isfile(ffmpeg_path):
        return {"encoder": None, "label": "Unknown (FFmpeg not installed)"}

    for enc, label in [
        ("h264_nvenc", "NVIDIA NVENC (GPU)"),
        ("h264_amf", "AMD AMF (GPU)"),
        ("h264_qsv", "Intel QuickSync (GPU)"),
    ]:
        try:
            p = subprocess.run(
                [ffmpeg_path, "-hide_banner", "-loglevel", "error", "-f", "lavfi",
                 "-i", "color=c=black:s=128x128:r=30:d=0.05", "-c:v", enc, "-f", "null", "NUL"],
                capture_output=True, text=True, timeout=6, creationflags=0x08000000,
            )
            if p.returncode == 0:
                return {"encoder": enc, "label": label}
        except Exception:
            continue
    return {"encoder": None, "label": "CPU libx264 (Software Fallback)"}


def cleanup_stale_temp_files(csgo_dir: str | None = None, max_age_hours: float = 24.0) -> int:
    """Clean orphaned CS2 Clipper temp folders (>24h old) and leftover movie_ace_tmp when CS2 isn't running."""
    import tempfile
    removed = 0
    now = time.time()
    cutoff = now - (max_age_hours * 3600.0)
    tmp_root = tempfile.gettempdir()
    prefixes = ("cs2clipper_batch_", "cs2clipper_blur_dl_", "cs2clipper_ff_dl_", "cs2clipper_dd_dl_")
    try:
        for entry in os.scandir(tmp_root):
            if not entry.is_dir():
                continue
            if not any(entry.name.startswith(pref) for pref in prefixes):
                continue
            try:
                if entry.stat().st_mtime < cutoff:
                    shutil.rmtree(entry.path, ignore_errors=True)
                    removed += 1
            except OSError:
                continue
    except OSError:
        pass

    if csgo_dir and os.path.isdir(csgo_dir) and not is_process_running("cs2.exe"):
        for sub in (
            os.path.join(csgo_dir, "movie_ace_tmp"),
            os.path.join(csgo_dir, "replays", "_clip_tmp_input.dem"),
            os.path.join(csgo_dir, "cfg", "ace_render_tmp.cfg"),
        ):
            if os.path.isdir(sub):
                shutil.rmtree(sub, ignore_errors=True)
                removed += 1
            elif os.path.isfile(sub):
                try:
                    os.remove(sub)
                    removed += 1
                except OSError:
                    pass
    return removed


def _set_writable(path: str):
    if os.path.exists(path):
        try:
            os.chmod(path, os.stat(path).st_mode | stat.S_IWRITE)
        except OSError:
            pass


def _restore_readonly(path: str, was_readonly: bool):
    if os.path.exists(path):
        try:
            mode = os.stat(path).st_mode
            if was_readonly:
                os.chmod(path, mode & ~stat.S_IWRITE)
            else:
                os.chmod(path, mode | stat.S_IWRITE)
        except OSError:
            pass


class SafeConfigGuard:
    """Crash-safe backup & restore for CS2 cfg files, preserving Read-Only attributes."""

    def __init__(self, user_cfg_dir: str | None):
        self.user_cfg_dir = user_cfg_dir
        self.backup_root = os.path.join(get_app_data_dir(), "config_backup")
        self.manifest_path = os.path.join(self.backup_root, "pending_restore.json")
        self.manifest = None

    @classmethod
    def recover_pending_backup(cls) -> bool:
        """If a previous run crashed mid-render (e.g. power loss), restore original CS2 configs on startup."""
        backup_root = os.path.join(get_app_data_dir(), "config_backup")
        manifest_path = os.path.join(backup_root, "pending_restore.json")
        if not os.path.isfile(manifest_path):
            return False
        try:
            with open(manifest_path, "r", encoding="utf-8") as f:
                data = json.load(f)
            cfg_dir = data.get("user_cfg_dir")
            files = data.get("files", {})
            if cfg_dir and os.path.isdir(cfg_dir):
                for fn, meta in files.items():
                    bak = os.path.join(backup_root, fn)
                    dst = os.path.join(cfg_dir, fn)
                    if os.path.isfile(bak):
                        _set_writable(dst)
                        shutil.copy2(bak, dst)
                        _restore_readonly(dst, bool(meta.get("readonly", False)))
            os.remove(manifest_path)
            return True
        except Exception:
            return False

    def backup(self):
        if not self.user_cfg_dir or not os.path.isdir(self.user_cfg_dir):
            return
        os.makedirs(self.backup_root, exist_ok=True)
        files_meta = {}
        for fn in CFG_BACKUP_FILES:
            src = os.path.join(self.user_cfg_dir, fn)
            if os.path.isfile(src):
                was_ro = not bool(os.stat(src).st_mode & stat.S_IWRITE)
                dst = os.path.join(self.backup_root, fn)
                _set_writable(dst)
                shutil.copy2(src, dst)
                files_meta[fn] = {"readonly": was_ro}
        self.manifest = {"user_cfg_dir": self.user_cfg_dir, "files": files_meta, "ts": time.time()}
        with open(self.manifest_path, "w", encoding="utf-8") as f:
            json.dump(self.manifest, f, indent=2)

    def write_video_overrides(self, width: int, height: int, graphics_preset: str):
        if not self.user_cfg_dir:
            return
        vtxt = os.path.join(self.user_cfg_dir, "cs2_video.txt")
        if not os.path.isfile(vtxt):
            return
        _set_writable(vtxt)
        with open(vtxt, encoding="utf-8", errors="replace") as f:
            txt = f.read()
        aspect_mode, _ = aspect_ratio_mode_for_res(width, height)
        # Always enforce matching resolution + aspectratiomode (e.g. '0' = 4:3 Normal for 1280x1024 / 4:3 stretched)
        overrides = {
            "setting.defaultres": str(width),
            "setting.defaultresheight": str(height),
            "setting.aspectratiomode": aspect_mode,
            "setting.fullscreen": "0",
            "setting.nowindowborder": "1",
        }
        if graphics_preset != "user":
            msaa = 4 if graphics_preset == "max-ultra" else 2
            particles = 3 if graphics_preset == "max-ultra" else 2
            overrides.update({
                "setting.mat_vsync": "0",
                "setting.videocfg_shadow_quality": "3",
                "setting.videocfg_dynamic_shadows": "1",
                "setting.videocfg_texture_detail": "2",
                "setting.videocfg_ao_detail": "2",
                "setting.videocfg_particle_detail": str(particles),
                "setting.videocfg_fsr_detail": "0",
                "setting.videocfg_hdr_detail": "3",
                "setting.r_texturefilteringquality": "5",
                "setting.shaderquality": "1",
                "setting.msaa_samples": str(msaa),
                "setting.r_csgo_cmaa_enable": "0" if msaa > 0 else "1",
                "setting.videocfg_parallax_detail": "1",
            })
        for key, val in overrides.items():
            pat = re.compile(rf'("{re.escape(key)}"\s+)"[^"]*"')
            if pat.search(txt):
                txt = pat.sub(rf'\g<1>"{val}"', txt)
            else:
                txt = re.sub(r'\}\s*$', f'\t"{key}"\t\t"{val}"\n}}\n', txt)
        with open(vtxt, "w", encoding="utf-8") as f:
            f.write(txt)

    def restore(self):
        if not self.manifest:
            return
        cfg_dir = self.manifest.get("user_cfg_dir")
        files = self.manifest.get("files", {})
        if cfg_dir and os.path.isdir(cfg_dir):
            for fn, meta in files.items():
                bak = os.path.join(self.backup_root, fn)
                dst = os.path.join(cfg_dir, fn)
                if os.path.isfile(bak):
                    try:
                        _set_writable(dst)
                        shutil.copy2(bak, dst)
                        _restore_readonly(dst, bool(meta.get("readonly", False)))
                    except OSError:
                        pass
        try:
            if os.path.isfile(self.manifest_path):
                os.remove(self.manifest_path)
        except OSError:
            pass
        self.manifest = None


class _REASON_CONTEXT(ctypes.Structure):
    _fields_ = [
        ("Version", ctypes.c_ulong),
        ("Flags", ctypes.c_ulong),
        ("SimpleReasonString", ctypes.c_wchar_p),
    ]


class DisplayKeepAwake:
    """Prevents Windows display sleep & HDMI/DP audio device reset crashes during CS2 rendering."""

    def __init__(self, reason="CS2 Clipper Recording"):
        self.reason = reason
        self.handle = None

    def __enter__(self):
        k32 = ctypes.windll.kernel32
        k32.SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)
        try:
            k32.PowerCreateRequest.argtypes = [ctypes.POINTER(_REASON_CONTEXT)]
            k32.PowerCreateRequest.restype = ctypes.c_void_p
            k32.PowerSetRequest.argtypes = [ctypes.c_void_p, ctypes.c_int]
            k32.PowerSetRequest.restype = ctypes.c_int
            ctx = _REASON_CONTEXT(0, 1, self.reason)
            h = k32.PowerCreateRequest(ctypes.byref(ctx))
            if h and h != -1:
                k32.PowerSetRequest(h, 0)  # PowerRequestDisplayRequired
                k32.PowerSetRequest(h, 1)  # PowerRequestSystemRequired
                self.handle = h
        except Exception:
            self.handle = None
        return self

    def pulse(self):
        try:
            ctypes.windll.kernel32.SetThreadExecutionState(ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)
        except Exception:
            pass

    def __exit__(self, exc_type, exc_val, exc_tb):
        k32 = ctypes.windll.kernel32
        if self.handle:
            try:
                k32.PowerClearRequest.argtypes = [ctypes.c_void_p, ctypes.c_int]
                k32.PowerClearRequest.restype = ctypes.c_int
                k32.CloseHandle.argtypes = [ctypes.c_void_p]
                k32.PowerClearRequest(self.handle, 0)
                k32.PowerClearRequest(self.handle, 1)
                k32.CloseHandle(self.handle)
            except Exception:
                pass
            self.handle = None
        k32.SetThreadExecutionState(ES_CONTINUOUS)
