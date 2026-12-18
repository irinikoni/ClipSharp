"""Automated multi-build CS2 archiver with SHA-256 NTFS hardlink deduplication & DepotDownloader support."""

import copy
import ctypes
import hashlib
import json
import os
import re
import shutil
import subprocess
import threading
import time

from .cs2_env import (
    detect_cs2_beta_branches,
    find_csgo_dir,
    find_steam_path,
    inspect_cs2_builds,
    is_process_running,
    read_cs2_patch_info,
    read_steam_app_state,
)
from .dependencies import find_depotdownloader, install_depotdownloader

# Static immutable files >= 1 MB can be safely NTFS-hardlinked across sibling archived builds.
# Small files and mutable directories (cfg, replays, save, logs, etc.) are ALWAYS independent copies.
HARDLINK_MIN_BYTES = 1 * 1024 * 1024  # 1 MB
COPY_CHUNK_BYTES = 4 * 1024 * 1024    # 4 MB

_SKIP_DIR_NAMES = {
    "replays",
    "movie_ace_tmp",
    "screenshots",
    "csgo_community_addons",
    "rpt",
    ".depotdownloader",
}

_SKIP_FILE_NAMES = {
    "console.log",
}

_SKIP_FILE_EXTS = {
    ".mdmp",
    ".dmp",
}

_MUTABLE_REL_PREFIXES = (
    "game/csgo/cfg/",
    "game/csgo/replays/",
    "game/csgo/save/",
    "game/csgo/_iconcache/",
    "game/csgo/movie_ace_tmp/",
    "game/csgo/screenshots/",
    "game/csgo/logs/",
    "game/csgo/rpt/",
)

# Typical clean CS2 build size excluding replays/ & workshop addons (~65.5 GB)
EST_BASE_BUILD_GB = 66.0
EST_DEDUP_EXTRA_GB = 10.0  # Typical delta per additional build with NTFS hardlinks (4–12 GB)


class ArchiveCancelled(Exception):
    pass


def _norm_abs(path: str) -> str:
    return os.path.normcase(os.path.abspath(os.path.normpath(path)))


def _is_inside_dir(path: str, parent: str | None) -> bool:
    if not path or not parent:
        return False
    try:
        p = _norm_abs(path)
        par = _norm_abs(parent)
        return os.path.commonpath([p, par]) == par
    except ValueError:
        return False


def _cs2_root_from_csgo(csgo_dir: str | None) -> str | None:
    """Return the CS2 root folder containing game/ (i.e., parent of game/csgo)."""
    if not csgo_dir:
        return None
    game_dir = os.path.normpath(os.path.join(csgo_dir, ".."))
    if os.path.basename(game_dir).lower() == "game":
        return os.path.normpath(os.path.join(game_dir, ".."))
    return game_dir


def _nearest_existing_dir(path: str) -> str:
    cur = os.path.abspath(os.path.normpath(path))
    while cur and not os.path.exists(cur):
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent
    return cur


def get_volume_info(path: str) -> dict:
    """Return drive letter, filesystem (NTFS/exFAT/etc.), hardlink support, and free/total GB."""
    existing = _nearest_existing_dir(path) if path else os.path.expanduser("~")
    drive, _ = os.path.splitdrive(existing)
    root = (drive + "\\") if drive else existing
    fs_name = "Unknown"
    try:
        fs_buf = ctypes.create_unicode_buffer(64)
        vol_buf = ctypes.create_unicode_buffer(128)
        ok = ctypes.windll.kernel32.GetVolumeInformationW(
            root, vol_buf, len(vol_buf), None, None, None, fs_buf, len(fs_buf)
        )
        if ok and fs_buf.value:
            fs_name = fs_buf.value
    except Exception:
        pass

    free_gb = 0.0
    total_gb = 0.0
    used_gb = 0.0
    try:
        du = shutil.disk_usage(existing)
        free_gb = round(du.free / (1024 ** 3), 1)
        total_gb = round(du.total / (1024 ** 3), 1)
        used_gb = round(du.used / (1024 ** 3), 1)
    except OSError:
        pass

    return {
        "drive": drive.upper() if drive else "",
        "root": root,
        "filesystem": fs_name,
        "supports_hardlinks": fs_name.upper() == "NTFS",
        "free_gb": free_gb,
        "total_gb": total_gb,
        "used_gb": used_gb,
    }


def list_fixed_drives() -> list[dict]:
    """List fixed local drives (DRIVE_FIXED = 3) with free space & filesystem."""
    drives = []
    try:
        k32 = ctypes.windll.kernel32
        bitmask = k32.GetLogicalDrives()
        for i in range(26):
            if not (bitmask & (1 << i)):
                continue
            letter = chr(ord("A") + i)
            root = f"{letter}:\\"
            if k32.GetDriveTypeW(root) == 3:  # DRIVE_FIXED
                drives.append(get_volume_info(root))
    except Exception:
        pass
    drives.sort(key=lambda d: (1 if d["supports_hardlinks"] else 0, d["free_gb"]), reverse=True)
    return drives


def get_default_archive_dir(main_csgo_dir: str | None = None, saved_dir: str = "") -> str:
    """Choose a sensible default archive root (preferring user's saved folder or largest free NTFS drive)."""
    if saved_dir and saved_dir.strip():
        return os.path.normpath(saved_dir.strip())
    drives = list_fixed_drives()
    # Prefer the CS2 drive if it has >= 120 GB free, else pick the fixed NTFS drive with most free space
    if main_csgo_dir:
        cs2_drv = os.path.splitdrive(main_csgo_dir)[0].upper()
        for d in drives:
            if d["drive"] == cs2_drv and d["supports_hardlinks"] and d["free_gb"] >= 120.0:
                return f"{cs2_drv}\\CS2_Builds"
    ntfs = [d for d in drives if d["supports_hardlinks"]]
    if ntfs:
        return f"{ntfs[0]['drive']}\\CS2_Builds"
    if drives:
        return f"{drives[0]['drive']}\\CS2_Builds"
    return r"C:\CS2_Builds"


def scan_archive_root(archive_root: str, main_csgo_dir: str | None = None) -> list[dict]:
    """Find all valid archived CS2 builds directly inside archive_root (ignoring .staging & live CS2)."""
    found = []
    if not archive_root or not os.path.isdir(archive_root):
        return found
    main_root = _cs2_root_from_csgo(main_csgo_dir)
    try:
        entries = sorted(os.scandir(archive_root), key=lambda e: e.name.lower())
    except OSError:
        return found

    for entry in entries:
        if not entry.is_dir():
            continue
        if entry.name.startswith(".") or entry.name.lower().endswith(".staging"):
            continue
        if main_root and _is_inside_dir(entry.path, main_root):
            continue
        resolved = find_csgo_dir(override=entry.path)
        if not resolved:
            continue
        pinfo = read_cs2_patch_info(resolved)
        found.append({
            "folder_name": entry.name,
            "build_dir": os.path.normpath(entry.path),
            "csgo_dir": resolved,
            "patch_version": pinfo["patch_version"] or "unknown",
            "protocol": pinfo["protocol"],
            "version_date": pinfo["version_date"] or "",
        })
    return found


def get_branch_catalog(
    main_csgo_dir: str | None,
    steam_path: str | None,
    extra_builds: list[str] | None,
    archive_root: str,
) -> dict:
    """Return all Valve CS2 beta branches annotated with archive status, disk info, and space estimates."""
    app_st = read_steam_app_state(main_csgo_dir, steam_path)
    branches = detect_cs2_beta_branches(steam_path)
    registered_builds = inspect_cs2_builds(main_csgo_dir, extra_builds or [])
    root_builds = scan_archive_root(archive_root, main_csgo_dir)

    # Index archived builds by patch_version and protocol
    archived_by_ver: dict[str, dict] = {}
    archived_by_proto: dict[int, dict] = {}
    for b in registered_builds:
        if not b["is_main"]:
            if b.get("patch_version"):
                archived_by_ver[b["patch_version"]] = b
            if b.get("protocol"):
                archived_by_proto[b["protocol"]] = b
    for b in root_builds:
        if b.get("patch_version") and b["patch_version"] not in archived_by_ver:
            archived_by_ver[b["patch_version"]] = b
        if b.get("protocol") and b["protocol"] not in archived_by_proto:
            archived_by_proto[b["protocol"]] = b

    live_proto = app_st.get("protocol") or 0
    max_proto = max([live_proto] + [b["protocol"] for b in branches], default=0)
    active_beta = (app_st.get("beta_key") or "").lower()

    items = []
    for b in branches:
        ver = b["name"]
        proto = b["protocol"]
        # Valve's breaking checkpoint eras have a date string or sit strictly >10 protocols behind Live
        is_major = bool(b.get("date")) or (max_proto - proto > 10)
        arch = archived_by_ver.get(ver) or archived_by_proto.get(proto)
        items.append({
            "name": ver,
            "protocol": proto,
            "date": b.get("date") or "",
            "is_major_checkpoint": is_major,
            "covered_by_live": (not is_major) and (not active_beta),
            "already_archived": bool(arch),
            "archived_csgo_dir": arch["csgo_dir"] if arch else None,
            "is_active_in_steam": (active_beta == ver.lower()) or (not active_beta and app_st.get("patch_version") == ver),
        })

    vol = get_volume_info(archive_root)
    return {
        "archive_root": archive_root,
        "volume": vol,
        "drives": list_fixed_drives(),
        "steam_app_state": app_st,
        "existing_in_root": root_builds,
        "existing_in_root_count": len(root_builds),
        "branches": items,
        "depotdownloader_installed": bool(find_depotdownloader()),
        "depotdownloader_path": find_depotdownloader(),
    }


def estimate_archive_space(
    selected_count: int,
    existing_in_root_count: int,
    supports_hardlinks: bool,
    mode: str,
    seed_from_local: bool,
) -> dict:
    """Compute honest final + peak disk space estimates (in GB) before archiving starts."""
    if selected_count <= 0:
        return {"final_extra_gb": 0.0, "peak_extra_gb": 0.0, "naive_gb": 0.0, "saved_gb": 0.0}

    naive_gb = round(selected_count * EST_BASE_BUILD_GB, 1)

    if not supports_hardlinks:
        final_gb = naive_gb
        peak_gb = final_gb
    else:
        if existing_in_root_count > 0:
            final_gb = round(selected_count * EST_DEDUP_EXTRA_GB, 1)
        else:
            final_gb = round(EST_BASE_BUILD_GB + max(0, selected_count - 1) * EST_DEDUP_EXTRA_GB, 1)

        if mode == "depotdownloader":
            # DepotDownloader writes a full standalone copy into .staging BEFORE post-download dedup reclaims ~55 GB.
            # Worst-case peak happens on the last branch: (final_gb - EST_DEDUP_EXTRA_GB) + EST_BASE_BUILD_GB.
            if existing_in_root_count > 0 or selected_count > 1:
                peak_gb = round((final_gb - EST_DEDUP_EXTRA_GB) + EST_BASE_BUILD_GB, 1)
            else:
                peak_gb = EST_BASE_BUILD_GB
        else:
            # Guided Steam Snapshot deduplicates inline during copy -> no temporary 66 GB spike!
            peak_gb = final_gb

    saved_gb = round(max(0.0, naive_gb - final_gb), 1)
    return {
        "final_extra_gb": final_gb,
        "peak_extra_gb": peak_gb,
        "naive_gb": naive_gb,
        "saved_gb": saved_gb,
    }


# ==================== SHA-256 HARDLINK DEDUPLICATION ENGINE ====================

def _sha256_file(path: str, cancel_event: threading.Event | None = None) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            if cancel_event and cancel_event.is_set():
                raise ArchiveCancelled("Cancelled by user.")
            buf = f.read(COPY_CHUNK_BYTES)
            if not buf:
                break
            h.update(buf)
    return h.hexdigest()


def _copy_file_chunked(src: str, dst: str, cancel_event: threading.Event | None = None, on_bytes=None):
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    with open(src, "rb") as fin, open(dst, "wb") as fout:
        while True:
            if cancel_event and cancel_event.is_set():
                raise ArchiveCancelled("Cancelled by user.")
            buf = fin.read(COPY_CHUNK_BYTES)
            if not buf:
                break
            fout.write(buf)
            if on_bytes:
                on_bytes(len(buf))
    try:
        shutil.copystat(src, dst)
    except OSError:
        pass


def _is_hardlink_eligible(rel_posix: str, size: int) -> bool:
    if size < HARDLINK_MIN_BYTES:
        return False
    low = rel_posix.lower()
    for pref in _MUTABLE_REL_PREFIXES:
        if low.startswith(pref):
            return False
    return True


def _load_hash_cache(archive_root: str) -> dict:
    p = os.path.join(archive_root, ".cs2clipper_hashcache.json")
    if os.path.isfile(p):
        try:
            data = json.load(open(p, "r", encoding="utf-8"))
            if isinstance(data, dict):
                return data
        except Exception:
            pass
    return {}


def _save_hash_cache(archive_root: str, cache: dict):
    try:
        os.makedirs(archive_root, exist_ok=True)
        p = os.path.join(archive_root, ".cs2clipper_hashcache.json")
        tmp = p + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(cache, f)
        os.replace(tmp, p)
    except Exception:
        pass


def _get_cached_sha256(path: str, size: int, mtime_ns: int, cache: dict, cancel_event=None) -> str:
    key = f"{_norm_abs(path)}|{size}|{mtime_ns}"
    cached = cache.get(key)
    if cached:
        return cached
    digest = _sha256_file(path, cancel_event=cancel_event)
    cache[key] = digest
    return digest


def _build_sibling_pool(
    archive_root: str,
    exclude_build_dir: str | None,
    main_cs2_root: str | None,
) -> dict[tuple[str, int], list[tuple[str, int]]]:
    """Index all eligible >=1MB static files from COMPLETED sibling builds inside archive_root.

    SAFETY INVARIANT: Never includes Steam's live main_cs2_root or any .staging directory.
    Returns dict[(rel_posix_lower, file_size)] -> list[(abs_path, mtime_ns)].
    """
    pool: dict[tuple[str, int], list[tuple[str, int]]] = {}
    if not archive_root or not os.path.isdir(archive_root):
        return pool
    vol = get_volume_info(archive_root)
    if not vol["supports_hardlinks"]:
        return pool

    try:
        siblings = sorted(os.scandir(archive_root), key=lambda e: e.name.lower())
    except OSError:
        return pool

    for entry in siblings:
        if not entry.is_dir():
            continue
        if entry.name.startswith(".") or entry.name.lower().endswith(".staging"):
            continue
        if exclude_build_dir and _is_inside_dir(entry.path, exclude_build_dir):
            continue
        if main_cs2_root and _is_inside_dir(entry.path, main_cs2_root):
            continue
        game_dir = os.path.join(entry.path, "game")
        if not os.path.isdir(game_dir):
            continue
        for root, dirs, files in os.walk(game_dir):
            dirs[:] = [d for d in dirs if d.lower() not in _SKIP_DIR_NAMES]
            for fn in files:
                fp = os.path.join(root, fn)
                try:
                    st = os.stat(fp)
                except OSError:
                    continue
                rel_posix = os.path.relpath(fp, entry.path).replace("\\", "/")
                if not _is_hardlink_eligible(rel_posix, st.st_size):
                    continue
                k = (rel_posix.lower(), st.st_size)
                pool.setdefault(k, []).append((fp, st.st_mtime_ns))
    return pool


def _collect_game_files(src_root: str) -> tuple[list[tuple[str, str, int]], int]:
    """Enumerate all files under src_root/game skipping replays, addons, crash dumps, and temp folders."""
    game_dir = os.path.join(src_root, "game")
    if not os.path.isdir(game_dir):
        raise FileNotFoundError(f"Expected 'game' directory inside {src_root}")
    items: list[tuple[str, str, int]] = []
    total_bytes = 0
    for root, dirs, files in os.walk(game_dir):
        dirs[:] = [d for d in dirs if d.lower() not in _SKIP_DIR_NAMES]
        for fn in files:
            low = fn.lower()
            if low in _SKIP_FILE_NAMES or os.path.splitext(low)[1] in _SKIP_FILE_EXTS:
                continue
            fp = os.path.join(root, fn)
            try:
                sz = os.path.getsize(fp)
            except OSError:
                continue
            rel = os.path.relpath(fp, src_root).replace("\\", "/")
            items.append((fp, rel, sz))
            total_bytes += sz
    return items, total_bytes


def snapshot_cs2_build(
    src_cs2_root: str,
    dst_build_dir: str,
    archive_root: str,
    main_cs2_root: str | None,
    dedup_hardlinks: bool = True,
    cancel_event: threading.Event | None = None,
    progress_cb=None,
) -> dict:
    """Snapshot src_cs2_root/game into dst_build_dir with optional inline SHA-256 NTFS hardlink deduplication.

    - Stages into dst_build_dir + '.staging' and atomically renames on verified completion.
    - Cleans up '.staging' on cancel or error.
    - NEVER hardlinks to Steam's live main_cs2_root; only hardlinks against completed sibling archives in archive_root.
    """
    os.makedirs(archive_root, exist_ok=True)
    staging_dir = dst_build_dir + ".staging"
    if os.path.exists(staging_dir):
        shutil.rmtree(staging_dir, ignore_errors=True)
    os.makedirs(staging_dir, exist_ok=True)

    vol = get_volume_info(archive_root)
    use_hl = bool(dedup_hardlinks and vol["supports_hardlinks"])

    files, total_bytes = _collect_game_files(src_cs2_root)
    pool = _build_sibling_pool(archive_root, exclude_build_dir=dst_build_dir, main_cs2_root=main_cs2_root) if use_hl else {}
    hash_cache = _load_hash_cache(archive_root) if use_hl else {}

    processed_bytes = 0
    bytes_copied = 0
    bytes_saved = 0
    files_copied = 0
    files_hardlinked = 0
    last_emit = 0.0

    def emit(msg: str, force: bool = False):
        nonlocal last_emit
        now = time.time()
        if not force and (now - last_emit) < 0.25:
            return
        last_emit = now
        if progress_cb:
            pct = round((processed_bytes / total_bytes) * 100.0, 1) if total_bytes > 0 else 100.0
            progress_cb(min(99.5, pct), msg, bytes_copied, bytes_saved)

    try:
        emit(f"Indexing {len(files)} files ({total_bytes / (1024**3):.1f} GB)...", force=True)
        for src_fp, rel_posix, sz in files:
            if cancel_event and cancel_event.is_set():
                raise ArchiveCancelled("Snapshot cancelled by user.")

            dst_fp = os.path.join(staging_dir, rel_posix.replace("/", os.sep))
            os.makedirs(os.path.dirname(dst_fp), exist_ok=True)

            linked = False
            if use_hl and _is_hardlink_eligible(rel_posix, sz):
                cands = pool.get((rel_posix.lower(), sz))
                if cands:
                    src_sha = _sha256_file(src_fp, cancel_event=cancel_event)
                    for ref_fp, ref_mtime in cands:
                        if not os.path.isfile(ref_fp):
                            continue
                        ref_sha = _get_cached_sha256(ref_fp, sz, ref_mtime, hash_cache, cancel_event=cancel_event)
                        if ref_sha == src_sha:
                            try:
                                os.link(ref_fp, dst_fp)
                                linked = True
                                files_hardlinked += 1
                                bytes_saved += sz
                                processed_bytes += sz
                                emit(f"Deduplicated {rel_posix} (saved {bytes_saved / (1024**3):.1f} GB)")
                                break
                            except OSError:
                                linked = False

            if not linked:
                def _on_chunk(n):
                    nonlocal processed_bytes, bytes_copied
                    processed_bytes += n
                    bytes_copied += n
                    emit(f"Copying {rel_posix} ({bytes_copied / (1024**3):.1f} GB written, {bytes_saved / (1024**3):.1f} GB saved)")

                _copy_file_chunked(src_fp, dst_fp, cancel_event=cancel_event, on_bytes=_on_chunk)
                files_copied += 1
                # Record newly copied file hash if large, or let next build hash lazily
                emit(f"Copied {rel_posix}")

        # Verify archived build integrity
        staged_csgo = find_csgo_dir(override=staging_dir)
        if not staged_csgo:
            raise RuntimeError("Archived build is missing game/bin/win64/cs2.exe or game/csgo.")
        pinfo = read_cs2_patch_info(staged_csgo)

        if os.path.exists(dst_build_dir):
            shutil.rmtree(dst_build_dir, ignore_errors=False)
        os.rename(staging_dir, dst_build_dir)
        if use_hl:
            _save_hash_cache(archive_root, hash_cache)

        final_csgo = find_csgo_dir(override=dst_build_dir)
        if progress_cb:
            progress_cb(
                100.0,
                f"Archived {pinfo['patch_version'] or os.path.basename(dst_build_dir)} "
                f"({bytes_copied / (1024**3):.1f} GB written, {bytes_saved / (1024**3):.1f} GB saved via hardlinks)",
                bytes_copied,
                bytes_saved,
            )
        return {
            "ok": True,
            "build_dir": dst_build_dir,
            "csgo_dir": final_csgo,
            "patch_version": pinfo["patch_version"],
            "protocol": pinfo["protocol"],
            "files_copied": files_copied,
            "files_hardlinked": files_hardlinked,
            "bytes_copied": bytes_copied,
            "bytes_saved": bytes_saved,
        }
    except Exception:
        shutil.rmtree(staging_dir, ignore_errors=True)
        raise


def deduplicate_build_against_archive(
    build_dir: str,
    archive_root: str,
    main_cs2_root: str | None,
    cancel_event: threading.Event | None = None,
    progress_cb=None,
) -> dict:
    """Post-download NTFS hardlink deduplication for a completed DepotDownloader build.

    Atomically replaces duplicate >=1MB static files in build_dir with NTFS hardlinks to byte-identical
    files in completed sibling builds inside archive_root (NEVER Steam's live CS2 folder).
    """
    vol = get_volume_info(archive_root)
    if not vol["supports_hardlinks"]:
        return {"files_hardlinked": 0, "bytes_saved": 0, "skipped_reason": f"Filesystem {vol['filesystem']} does not support NTFS hardlinks"}

    pool = _build_sibling_pool(archive_root, exclude_build_dir=build_dir, main_cs2_root=main_cs2_root)
    if not pool:
        return {"files_hardlinked": 0, "bytes_saved": 0}

    hash_cache = _load_hash_cache(archive_root)
    files, _ = _collect_game_files(build_dir)
    candidates = [
        (fp, rel, sz) for fp, rel, sz in files
        if _is_hardlink_eligible(rel, sz) and (rel.lower(), sz) in pool
    ]
    total_cand_bytes = sum(sz for _, _, sz in candidates)
    checked_bytes = 0
    files_hardlinked = 0
    bytes_saved = 0
    last_emit = 0.0

    for dst_fp, rel_posix, sz in candidates:
        if cancel_event and cancel_event.is_set():
            raise ArchiveCancelled("Deduplication cancelled by user.")
        checked_bytes += sz
        cands = pool.get((rel_posix.lower(), sz)) or []
        dst_sha = None
        for ref_fp, ref_mtime in cands:
            if not os.path.isfile(ref_fp):
                continue
            try:
                if os.path.samefile(dst_fp, ref_fp):
                    break  # Already hardlinked
            except OSError:
                continue
            if dst_sha is None:
                dst_sha = _sha256_file(dst_fp, cancel_event=cancel_event)
            ref_sha = _get_cached_sha256(ref_fp, sz, ref_mtime, hash_cache, cancel_event=cancel_event)
            if dst_sha == ref_sha:
                tmp_hl = dst_fp + ".cs2clip_hl"
                try:
                    if os.path.exists(tmp_hl):
                        os.remove(tmp_hl)
                    os.link(ref_fp, tmp_hl)
                    os.replace(tmp_hl, dst_fp)  # Atomic NTFS replacement
                    files_hardlinked += 1
                    bytes_saved += sz
                except OSError:
                    if os.path.exists(tmp_hl):
                        try:
                            os.remove(tmp_hl)
                        except OSError:
                            pass
                break

        now = time.time()
        if progress_cb and (now - last_emit >= 0.25 or checked_bytes >= total_cand_bytes):
            last_emit = now
            pct = round((checked_bytes / total_cand_bytes) * 100.0, 1) if total_cand_bytes > 0 else 100.0
            progress_cb(pct, f"Deduplicating {rel_posix} ({bytes_saved / (1024**3):.1f} GB reclaimed)...", bytes_saved)

    _save_hash_cache(archive_root, hash_cache)
    return {"files_hardlinked": files_hardlinked, "bytes_saved": bytes_saved}


# ==================== DEPOTDOWNLOADER QR & PROGRESS PARSER ====================

def parse_qr_lines_to_matrix(qr_lines: list[str]) -> list[str]:
    """Convert QRCoder AsciiQRCode lines ('██'/'  ' or OEM 2-char modules) into compact '0'/'1' row strings."""
    if not qr_lines:
        return []
    # Find dominant even line length among non-empty lines
    lengths = {}
    for ln in qr_lines:
        if len(ln) >= 20:
            lengths[len(ln)] = lengths.get(len(ln), 0) + 1
    if not lengths:
        return []
    target_len = max(lengths.items(), key=lambda kv: kv[1])[0]
    step = 2 if target_len % 2 == 0 else 1
    rows = []
    for ln in qr_lines:
        if len(ln) < target_len:
            ln = ln + (" " * (target_len - len(ln)))
        elif len(ln) > target_len:
            ln = ln[:target_len]
        bits = []
        for i in range(0, target_len, step):
            cell = ln[i:i + step]
            bits.append("0" if cell.strip() == "" else "1")
        rows.append("".join(bits))
    # Trim leading/trailing all-zero rows beyond a clean 2-module quiet zone? Keep exact rows if square-ish.
    return rows


def _is_probable_qr_line(line: str, expected_len: int | None = None) -> bool:
    if not line or len(line) < 20:
        return False
    if expected_len is not None and len(line) != expected_len:
        return False
    # QR lines only contain spaces and 1-2 dark block characters (e.g. '█', '?', '\xdb', '#')
    non_space = set(line.replace(" ", ""))
    if len(non_space) > 2:
        return False
    # Reject normal English text lines (which have >2 distinct letters)
    if any(ch.isalpha() or ch.isdigit() for ch in non_space):
        return False
    return True


def _decode_console_line(raw: bytes) -> str:
    raw = raw.rstrip(b"\r\n")
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        return raw.decode("cp437", errors="replace")


# ==================== SAFE DELETE HELPER ====================

_PROTECTED_ARCHIVE_SUBDIRS = {"pool", "anchors", "overlays", "staging", "demos", ".staging"}


def delete_archived_build(csgo_dir: str, archive_root: str | None, main_csgo_dir: str | None) -> dict:
    """Safely delete an archived CS2 build folder from disk (strictly refusing Steam's live CS2, archive root,
    protected container folders, or any external folder outside archive_root)."""
    resolved = find_csgo_dir(override=csgo_dir) or os.path.normpath(csgo_dir)
    build_root = _cs2_root_from_csgo(resolved)
    if not build_root or not os.path.isdir(build_root):
        raise FileNotFoundError(f"Build folder not found: {build_root or csgo_dir}")

    main_root = _cs2_root_from_csgo(main_csgo_dir)
    if main_root and (_is_inside_dir(build_root, main_root) or _is_inside_dir(main_root, build_root)):
        raise PermissionError("Refusing to delete your main live Steam CS2 installation.")
    if "steamapps\\common\\counter-strike global offensive" in _norm_abs(build_root):
        raise PermissionError("Refusing to delete a Steam library Counter-Strike Global Offensive folder.")
    if not archive_root or not archive_root.strip():
        raise PermissionError("Configure an Archive Root folder before deleting archived builds from disk.")
    if _norm_abs(build_root) == _norm_abs(archive_root):
        raise PermissionError("Refusing to delete the entire Archive Root folder.")
    if not _is_inside_dir(build_root, archive_root):
        raise PermissionError("For safety, 'Delete Files' only deletes builds inside your configured Archive Root folder (external folders can only be removed from the list).")
    base_name = os.path.basename(os.path.normpath(build_root)).lower()
    if base_name in _PROTECTED_ARCHIVE_SUBDIRS:
        raise PermissionError(f"Refusing to delete protected archive container folder '{base_name}'.")

    shutil.rmtree(build_root)
    return {"ok": True, "deleted": build_root}


# ==================== BUILD ARCHIVE MANAGER ====================

class BuildArchiveManager:
    """Thread-safe manager for guided Steam snapshots and hands-off DepotDownloader multi-build installs."""

    def __init__(self):
        self.lock = threading.Lock()
        self.cancel_event = threading.Event()
        self.skip_event = threading.Event()
        self.active_proc: subprocess.Popen | None = None
        self.worker_thread: threading.Thread | None = None
        self.state = self._idle_state()

    @staticmethod
    def _idle_state() -> dict:
        return {
            "running": False,
            "mode": None,               # "guided" | "current" | "depotdownloader"
            "archive_root": "",
            "current_index": 0,
            "total_branches": 0,
            "current_branch": "",
            "phase": "idle",            # idle | waiting_steam | downloading_dd | qr_login | seeding | snapshotting | deduplicating | restore_steam | done | error | cancelled
            "progress_pct": 0.0,
            "status_line": "Idle",
            "waiting_for_steam": None,
            "qr_matrix": None,          # list[str] of '0'/'1' rows while awaiting Steam Mobile QR scan
            "qr_message": "",
            "bytes_written_gb": 0.0,
            "bytes_saved_gb": 0.0,
            "items": [],                # [{branch, status, csgo_dir, error, written_gb, saved_gb}]
            "logs": [],
            "error": None,
        }

    def get_state(self) -> dict:
        with self.lock:
            return copy.deepcopy(self.state)

    def _log(self, msg: str):
        ts = time.strftime("%H:%M:%S")
        with self.lock:
            self.state["status_line"] = msg
            self.state["logs"].append(f"[{ts}] {msg}")
            if len(self.state["logs"]) > 250:
                self.state["logs"] = self.state["logs"][-250:]

    def cancel(self):
        self.cancel_event.set()
        self.skip_event.set()
        proc = self.active_proc
        if proc and proc.poll() is None:
            try:
                proc.terminate()
            except Exception:
                pass
        self._log("Cancelling multi-build archival...")

    def skip_current(self):
        self.skip_event.set()

    def _check_can_start(self, archive_root: str, branches: list[str], mode: str, seed_from_local: bool):
        with self.lock:
            if self.state["running"]:
                raise RuntimeError("A build archival operation is already running.")
        if not archive_root or not archive_root.strip():
            raise ValueError("Select a destination Archive Folder first.")
        if not branches:
            raise ValueError("Select at least one CS2 branch to install/archive.")

        vol = get_volume_info(archive_root)
        existing_cnt = len(scan_archive_root(archive_root))
        est = estimate_archive_space(len(branches), existing_cnt, vol["supports_hardlinks"], mode, seed_from_local)
        # Guard against obvious disk exhaustion (allow 10% tolerance vs estimate, minimum 12 GB free if deduping or 68 GB for first build)
        min_needed = 68.0 if (existing_cnt == 0 or not vol["supports_hardlinks"] or mode == "depotdownloader") else 12.0
        if vol["free_gb"] < min_needed:
            raise RuntimeError(
                f"Not enough free space on {vol['drive'] or archive_root}: {vol['free_gb']:.1f} GB free, "
                f"need at least ~{min_needed:.0f} GB (estimated peak ~{est['peak_extra_gb']:.0f} GB). "
                f"Pick another drive with more free space."
            )

    def start_archive_current(self, archive_root: str, settings: dict, on_build_registered):
        steam_path = find_steam_path()
        main_csgo = find_csgo_dir(steam_path, settings.get("csgo_dir_override", ""))
        if not main_csgo:
            raise RuntimeError("CS2 installation not found.")
        pinfo = read_cs2_patch_info(main_csgo)
        ver = pinfo.get("patch_version") or "current"
        self._check_can_start(archive_root, [ver], "guided", False)
        self._begin_worker(
            mode="current",
            branches=[ver],
            archive_root=os.path.normpath(archive_root),
            settings=copy.deepcopy(settings),
            seed_from_local=False,
            on_build_registered=on_build_registered,
        )

    def start_guided_archive(self, branches: list[str], archive_root: str, settings: dict, on_build_registered):
        self._check_can_start(archive_root, branches, "guided", False)
        self._begin_worker(
            mode="guided",
            branches=list(branches),
            archive_root=os.path.normpath(archive_root),
            settings=copy.deepcopy(settings),
            seed_from_local=False,
            on_build_registered=on_build_registered,
        )

    def start_depot_archive(
        self,
        branches: list[str],
        archive_root: str,
        settings: dict,
        seed_from_local: bool,
        on_build_registered,
    ):
        self._check_can_start(archive_root, branches, "depotdownloader", seed_from_local)
        self._begin_worker(
            mode="depotdownloader",
            branches=list(branches),
            archive_root=os.path.normpath(archive_root),
            settings=copy.deepcopy(settings),
            seed_from_local=bool(seed_from_local),
            on_build_registered=on_build_registered,
        )

    def _begin_worker(
        self,
        mode: str,
        branches: list[str],
        archive_root: str,
        settings: dict,
        seed_from_local: bool,
        on_build_registered,
    ):
        self.cancel_event.clear()
        self.skip_event.clear()
        items = [
            {"branch": b, "status": "pending", "csgo_dir": None, "error": None, "written_gb": 0.0, "saved_gb": 0.0}
            for b in branches
        ]
        with self.lock:
            self.state = self._idle_state()
            self.state.update({
                "running": True,
                "mode": mode,
                "archive_root": archive_root,
                "total_branches": len(branches),
                "current_branch": branches[0] if branches else "",
                "status_line": "Starting build archiver...",
                "items": items,
            })

        target = self._run_depot_worker if mode == "depotdownloader" else self._run_guided_worker
        self.worker_thread = threading.Thread(
            target=target,
            args=(mode, branches, archive_root, settings, seed_from_local, on_build_registered),
            daemon=True,
        )
        self.worker_thread.start()

    def _wait_steam_branch(
        self,
        target_beta: str,
        main_csgo_dir: str,
        steam_path: str | None,
        is_restore: bool = False,
    ) -> bool:
        self.skip_event.clear()
        display = target_beta if target_beta else "None (Live)"
        with self.lock:
            self.state["phase"] = "restore_steam" if is_restore else "waiting_steam"
        if is_restore:
            self._log(f"All selected builds archived! Switch Steam Beta back to '{display}' (or click Dismiss).")
        else:
            self._log(f"Waiting for Steam CS2 to switch to Beta '{display}'...")

        while not self.cancel_event.is_set() and not self.skip_event.is_set():
            st = read_steam_app_state(main_csgo_dir, steam_path)
            cur_beta = st.get("beta_key", "")
            updating = bool(st.get("updating", False))
            cur_patch = st.get("patch_version") or ""

            if is_restore:
                matched = (cur_beta.lower() == target_beta.lower()) and not updating
            else:
                matched = (
                    not updating
                    and (cur_beta.lower() == target_beta.lower() or cur_patch == target_beta)
                )

            if matched and not is_process_running("cs2.exe"):
                with self.lock:
                    self.state["waiting_for_steam"] = None
                self._log(f"Steam CS2 build {cur_patch or display} is ready!")
                return True

            dl_mb = round(st.get("bytes_downloaded", 0) / (1024 * 1024), 1)
            tot_mb = round(st.get("bytes_to_download", 0) / (1024 * 1024), 1)
            with self.lock:
                self.state["waiting_for_steam"] = {
                    "target_beta": target_beta,
                    "target_display": display,
                    "current_beta": cur_beta or "None (Live)",
                    "current_patch": cur_patch or "?",
                    "steam_updating": updating,
                    "progress_pct": st.get("progress_pct", 0.0) if updating else 0.0,
                    "downloaded_mb": dl_mb,
                    "total_mb": tot_mb,
                    "is_restore_step": is_restore,
                }
            time.sleep(1.0)

        with self.lock:
            self.state["waiting_for_steam"] = None
        return False

    def _run_guided_worker(
        self,
        mode: str,
        branches: list[str],
        archive_root: str,
        settings: dict,
        _seed_from_local: bool,
        on_build_registered,
    ):
        steam_path = find_steam_path()
        main_csgo = find_csgo_dir(steam_path, settings.get("csgo_dir_override", ""))
        main_root = _cs2_root_from_csgo(main_csgo)
        if not main_csgo or not main_root:
            with self.lock:
                self.state["running"] = False
                self.state["phase"] = "error"
                self.state["error"] = "CS2 installation folder could not be found."
            return

        initial_beta = read_steam_app_state(main_csgo, steam_path).get("beta_key", "")
        total_written = 0
        total_saved = 0

        try:
            os.makedirs(archive_root, exist_ok=True)
            vol = get_volume_info(archive_root)
            self._log(
                f"Archive target: {archive_root} ({vol['filesystem']}, {vol['free_gb']} GB free, "
                f"NTFS hardlink dedup: {'ON' if vol['supports_hardlinks'] else 'OFF'})"
            )

            for idx, branch in enumerate(branches):
                if self.cancel_event.is_set():
                    with self.lock:
                        self.state["items"][idx]["status"] = "cancelled"
                    continue

                with self.lock:
                    self.state["current_index"] = idx + 1
                    self.state["current_branch"] = branch
                    self.state["progress_pct"] = 0.0
                    self.state["items"][idx]["status"] = "running"

                if mode == "guided":
                    st = read_steam_app_state(main_csgo, steam_path)
                    already_on = (
                        not st.get("updating")
                        and (st.get("beta_key", "").lower() == branch.lower() or st.get("patch_version") == branch)
                    )
                    if not already_on:
                        ok = self._wait_steam_branch(branch, main_csgo, steam_path, is_restore=False)
                        if not ok:
                            with self.lock:
                                self.state["items"][idx]["status"] = "cancelled"
                                self.state["items"][idx]["error"] = "Skipped" if not self.cancel_event.is_set() else "Cancelled"
                            if self.cancel_event.is_set():
                                break
                            continue

                with self.lock:
                    self.state["phase"] = "snapshotting"
                safe_name = re.sub(r"[^A-Za-z0-9._-]+", "_", branch)
                dst_dir = os.path.join(archive_root, f"CS2_{safe_name}")
                self._log(f"[{idx + 1}/{len(branches)}] Snapshotting CS2 {branch} -> {dst_dir} ...")

                def _cb(pct, msg, b_cop, b_sav):
                    with self.lock:
                        self.state["progress_pct"] = pct
                        self.state["status_line"] = msg
                        self.state["bytes_written_gb"] = round((total_written + b_cop) / (1024 ** 3), 2)
                        self.state["bytes_saved_gb"] = round((total_saved + b_sav) / (1024 ** 3), 2)

                try:
                    res = snapshot_cs2_build(
                        src_cs2_root=main_root,
                        dst_build_dir=dst_dir,
                        archive_root=archive_root,
                        main_cs2_root=main_root,
                        dedup_hardlinks=vol["supports_hardlinks"],
                        cancel_event=self.cancel_event,
                        progress_cb=_cb,
                    )
                    total_written += res["bytes_copied"]
                    total_saved += res["bytes_saved"]
                    if res.get("csgo_dir") and on_build_registered:
                        on_build_registered(res["csgo_dir"])
                    with self.lock:
                        self.state["items"][idx].update({
                            "status": "done",
                            "csgo_dir": res["csgo_dir"],
                            "written_gb": round(res["bytes_copied"] / (1024 ** 3), 2),
                            "saved_gb": round(res["bytes_saved"] / (1024 ** 3), 2),
                        })
                    self._log(
                        f"Registered CS2 {res['patch_version'] or branch} "
                        f"({res['bytes_copied'] / (1024**3):.1f} GB written, {res['bytes_saved'] / (1024**3):.1f} GB saved)."
                    )
                except ArchiveCancelled:
                    with self.lock:
                        self.state["items"][idx]["status"] = "cancelled"
                    break
                except Exception as e:
                    with self.lock:
                        self.state["items"][idx]["status"] = "failed"
                        self.state["items"][idx]["error"] = str(e)
                    self._log(f"ERROR snapshotting {branch}: {e}")

            if mode == "guided" and not self.cancel_event.is_set():
                cur_after = read_steam_app_state(main_csgo, steam_path).get("beta_key", "")
                if cur_after.lower() != initial_beta.lower():
                    self._wait_steam_branch(initial_beta, main_csgo, steam_path, is_restore=True)

        finally:
            with self.lock:
                self.state["running"] = False
                self.state["waiting_for_steam"] = None
                if self.cancel_event.is_set():
                    self.state["phase"] = "cancelled"
                    self.state["status_line"] = "Build archival cancelled."
                else:
                    done_n = sum(1 for it in self.state["items"] if it["status"] == "done")
                    self.state["phase"] = "done"
                    self.state["progress_pct"] = 100.0
                    self.state["status_line"] = (
                        f"Done — {done_n}/{len(branches)} build(s) archived "
                        f"({self.state['bytes_written_gb']:.1f} GB written, {self.state['bytes_saved_gb']:.1f} GB saved)."
                    )

    def _run_depot_worker(
        self,
        _mode: str,
        branches: list[str],
        archive_root: str,
        settings: dict,
        seed_from_local: bool,
        on_build_registered,
    ):
        steam_path = find_steam_path()
        main_csgo = find_csgo_dir(steam_path, settings.get("csgo_dir_override", ""))
        main_root = _cs2_root_from_csgo(main_csgo)
        total_saved = 0
        dd_username: str | None = None

        try:
            os.makedirs(archive_root, exist_ok=True)
            vol = get_volume_info(archive_root)
            self._log(
                f"DepotDownloader target: {archive_root} ({vol['filesystem']}, {vol['free_gb']} GB free, "
                f"NTFS hardlink dedup: {'ON' if vol['supports_hardlinks'] else 'OFF'})"
            )

            # 1. Ensure official SteamRE/DepotDownloader is installed
            dd_exe = find_depotdownloader()
            if not dd_exe:
                with self.lock:
                    self.state["phase"] = "downloading_dd"
                self._log("Installing official SteamRE/DepotDownloader (Windows x64 self-contained)...")

                def _dd_cb(pct, msg):
                    with self.lock:
                        self.state["progress_pct"] = pct
                        self.state["status_line"] = msg

                res_dd = install_depotdownloader(_dd_cb)
                dd_exe = res_dd["exe"]
                self._log(f"DepotDownloader ready: {dd_exe}")

            if self.cancel_event.is_set():
                raise ArchiveCancelled("Cancelled by user.")

            # 2. Download each selected branch back-to-back
            for idx, branch in enumerate(branches):
                if self.cancel_event.is_set():
                    with self.lock:
                        self.state["items"][idx]["status"] = "cancelled"
                    continue

                with self.lock:
                    self.state["current_index"] = idx + 1
                    self.state["current_branch"] = branch
                    self.state["progress_pct"] = 0.0
                    self.state["qr_matrix"] = None
                    self.state["qr_message"] = ""
                    self.state["items"][idx]["status"] = "running"

                safe_name = re.sub(r"[^A-Za-z0-9._-]+", "_", branch)
                dst_dir = os.path.join(archive_root, f"CS2_{safe_name}")
                staging_dir = dst_dir + ".staging"
                if os.path.exists(staging_dir):
                    shutil.rmtree(staging_dir, ignore_errors=True)
                os.makedirs(staging_dir, exist_ok=True)

                try:
                    # Optional local seeding (REAL COPY ONLY — never hardlink before DepotDownloader writes in-place!)
                    cur_vol = get_volume_info(archive_root)
                    seed_src = None
                    if seed_from_local and cur_vol["free_gb"] >= 70.0:
                        existing_archives = scan_archive_root(archive_root, main_csgo)
                        if existing_archives:
                            seed_src = existing_archives[-1]["build_dir"]
                        elif main_root and os.path.isdir(os.path.join(main_root, "game")):
                            seed_src = main_root

                    if seed_src:
                        with self.lock:
                            self.state["phase"] = "seeding"
                        self._log(f"[{idx + 1}/{len(branches)}] Pre-seeding {branch} from local build (real copy so DepotDownloader only downloads deltas)...")
                        files, tot_b = _collect_game_files(seed_src)
                        done_b = 0
                        last_t = 0.0
                        for src_fp, rel_posix, _sz in files:
                            if self.cancel_event.is_set():
                                raise ArchiveCancelled("Cancelled by user.")
                            dst_fp = os.path.join(staging_dir, rel_posix.replace("/", os.sep))

                            def _seed_chunk(n):
                                nonlocal done_b, last_t
                                done_b += n
                                now = time.time()
                                if now - last_t >= 0.25:
                                    last_t = now
                                    pct = round((done_b / tot_b) * 100.0, 1) if tot_b > 0 else 100.0
                                    with self.lock:
                                        self.state["progress_pct"] = pct
                                        self.state["status_line"] = f"Seeding {branch}: {done_b / (1024**3):.1f} / {tot_b / (1024**3):.1f} GB ({pct:.0f}%)"

                            _copy_file_chunked(src_fp, dst_fp, cancel_event=self.cancel_event, on_bytes=_seed_chunk)
                    elif seed_from_local:
                        self._log(f"Skipping local seed for {branch} ({cur_vol['free_gb']:.1f} GB free < 70 GB buffer) — downloading directly.")

                    # Launch DepotDownloader
                    cmd = [
                        dd_exe,
                        "-app", "730",
                        "-branch", branch,
                        "-os", "windows",
                        "-osarch", "64",
                        "-dir", staging_dir,
                        "-max-downloads", "8",
                    ]
                    if dd_username:
                        cmd += ["-username", dd_username, "-remember-password"]
                        with self.lock:
                            self.state["phase"] = "downloading_dd"
                        self._log(f"[{idx + 1}/{len(branches)}] Downloading CS2 {branch} via DepotDownloader (saved session: {dd_username})...")
                    else:
                        cmd += ["-qr", "-remember-password"]
                        with self.lock:
                            self.state["phase"] = "qr_login"
                            self.state["qr_message"] = "Waiting for Steam Mobile App QR code..."
                        self._log(f"[{idx + 1}/{len(branches)}] Starting DepotDownloader for CS2 {branch} — scan QR code with Steam Mobile App once...")

                    proc = subprocess.Popen(
                        cmd,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.STDOUT,
                        cwd=os.path.dirname(dd_exe),
                        creationflags=0x08000000,
                    )
                    self.active_proc = proc

                    collecting_qr = False
                    qr_buf: list[str] = []
                    qr_expected_len: int | None = None
                    recent_lines: list[str] = []
                    logged_in_this_run = bool(dd_username)

                    assert proc.stdout is not None
                    for raw_line in proc.stdout:
                        if self.cancel_event.is_set():
                            proc.terminate()
                            raise ArchiveCancelled("Cancelled by user.")

                        line = _decode_console_line(raw_line)
                        stripped = line.strip()

                        if "Use the Steam Mobile App to sign in with this QR code" in line:
                            collecting_qr = True
                            qr_buf = []
                            qr_expected_len = None
                            with self.lock:
                                self.state["phase"] = "qr_login"
                                self.state["qr_message"] = "Scan this QR code with the Steam Mobile App (only needed once)."
                            continue

                        if collecting_qr:
                            if _is_probable_qr_line(line, qr_expected_len):
                                if qr_expected_len is None and len(line) >= 20:
                                    qr_expected_len = len(line)
                                qr_buf.append(line)
                                # Once we have a complete square grid, publish it immediately!
                                expected_rows = (qr_expected_len // 2) if (qr_expected_len and qr_expected_len % 2 == 0) else 25
                                if len(qr_buf) >= expected_rows:
                                    mat = parse_qr_lines_to_matrix(qr_buf)
                                    with self.lock:
                                        self.state["qr_matrix"] = mat
                                continue
                            else:
                                if qr_buf:
                                    mat = parse_qr_lines_to_matrix(qr_buf)
                                    if mat:
                                        with self.lock:
                                            self.state["qr_matrix"] = mat
                                collecting_qr = False

                        if not stripped:
                            continue

                        recent_lines.append(stripped)
                        if len(recent_lines) > 25:
                            recent_lines.pop(0)

                        # Capture saved Steam account name from DepotDownloader's success line
                        m_user = re.search(r"-username\s+(\S+)\s+-remember-password", stripped)
                        if not m_user:
                            m_user = re.search(r"Logging '([^']+)' into Steam3", stripped)
                        if m_user:
                            dd_username = m_user.group(1)
                            logged_in_this_run = True
                            with self.lock:
                                self.state["qr_matrix"] = None
                                self.state["qr_message"] = ""
                                self.state["phase"] = "downloading_dd"
                            self._log(f"Steam sign-in succeeded ({dd_username}). Remaining branches will run unattended.")
                            continue

                        if "Got session token" in stripped or "Downloading depot" in stripped or "Done!" in stripped:
                            logged_in_this_run = True
                            with self.lock:
                                self.state["qr_matrix"] = None
                                self.state["qr_message"] = ""
                                self.state["phase"] = "downloading_dd"

                        # Parse percentage progress (" 42.15% game\csgo\pak01_001.vpk")
                        m_pct = re.match(r"^\s*(\d+(?:\.\d+)?)%\s+(.+)$", stripped)
                        if m_pct:
                            pct_val = min(100.0, float(m_pct.group(1)))
                            fpath = m_pct.group(2).strip()
                            with self.lock:
                                self.state["progress_pct"] = pct_val
                                self.state["status_line"] = f"[{branch}] {pct_val:.1f}% {fpath}"
                            continue

                        if any(k in stripped for k in ("Downloading depot", "Total downloaded", "Validating", "Error", "Failed", "Disconnected")):
                            self._log(f"[DD] {stripped}")

                    rc = proc.wait()
                    self.active_proc = None
                    if self.cancel_event.is_set():
                        raise ArchiveCancelled("Cancelled by user.")
                    if rc != 0:
                        tail = "\n".join(recent_lines[-6:])
                        raise RuntimeError(f"DepotDownloader exited with code {rc}:\n{tail}")

                    # Remove DepotDownloader metadata folder inside the build
                    dd_meta = os.path.join(staging_dir, ".DepotDownloader")
                    if os.path.isdir(dd_meta):
                        shutil.rmtree(dd_meta, ignore_errors=True)

                    staged_csgo = find_csgo_dir(override=staging_dir)
                    if not staged_csgo:
                        raise RuntimeError(f"Downloaded folder for {branch} is missing game/bin/win64/cs2.exe or game/csgo.")
                    pinfo = read_cs2_patch_info(staged_csgo)

                    # Atomically promote staging -> final build dir
                    if os.path.exists(dst_dir):
                        shutil.rmtree(dst_dir, ignore_errors=False)
                    os.rename(staging_dir, dst_dir)

                    # Post-download NTFS hardlink deduplication against sibling archives (reclaims ~55 GB immediately!)
                    saved_this = 0
                    if vol["supports_hardlinks"]:
                        with self.lock:
                            self.state["phase"] = "deduplicating"
                            self.state["progress_pct"] = 0.0
                        self._log(f"[{idx + 1}/{len(branches)}] Deduplicating {branch} against archived builds via NTFS hardlinks...")

                        def _dedup_cb(pct, msg, b_sav):
                            with self.lock:
                                self.state["progress_pct"] = pct
                                self.state["status_line"] = msg
                                self.state["bytes_saved_gb"] = round((total_saved + b_sav) / (1024 ** 3), 2)

                        dres = deduplicate_build_against_archive(
                            build_dir=dst_dir,
                            archive_root=archive_root,
                            main_cs2_root=main_root,
                            cancel_event=self.cancel_event,
                            progress_cb=_dedup_cb,
                        )
                        saved_this = dres.get("bytes_saved", 0)
                        total_saved += saved_this

                    final_csgo = find_csgo_dir(override=dst_dir)
                    if final_csgo and on_build_registered:
                        on_build_registered(final_csgo)
                    with self.lock:
                        self.state["items"][idx].update({
                            "status": "done",
                            "csgo_dir": final_csgo,
                            "saved_gb": round(saved_this / (1024 ** 3), 2),
                        })
                        self.state["bytes_saved_gb"] = round(total_saved / (1024 ** 3), 2)
                    self._log(
                        f"Installed & registered CS2 {pinfo['patch_version'] or branch} "
                        f"({saved_this / (1024**3):.1f} GB reclaimed via NTFS hardlinks)."
                    )
                except ArchiveCancelled:
                    shutil.rmtree(staging_dir, ignore_errors=True)
                    with self.lock:
                        self.state["items"][idx]["status"] = "cancelled"
                    break
                except Exception as e:
                    shutil.rmtree(staging_dir, ignore_errors=True)
                    with self.lock:
                        self.state["items"][idx]["status"] = "failed"
                        self.state["items"][idx]["error"] = str(e)
                    self._log(f"ERROR downloading {branch}: {e}")
                    # If authentication failed before login on the first branch, stop instead of repeating QR failures
                    if idx == 0 and not logged_in_this_run:
                        break
        except ArchiveCancelled:
            pass
        except Exception as e:
            with self.lock:
                self.state["error"] = str(e)
            self._log(f"ERROR: {e}")
        finally:
            self.active_proc = None
            with self.lock:
                self.state["running"] = False
                self.state["qr_matrix"] = None
                self.state["qr_message"] = ""
                if self.cancel_event.is_set():
                    self.state["phase"] = "cancelled"
                    self.state["status_line"] = "Multi-build download cancelled."
                elif self.state.get("error"):
                    self.state["phase"] = "error"
                else:
                    done_n = sum(1 for it in self.state["items"] if it["status"] == "done")
                    self.state["phase"] = "done"
                    self.state["progress_pct"] = 100.0
                    self.state["status_line"] = (
                        f"Done — {done_n}/{len(branches)} build(s) installed "
                        f"({self.state['bytes_saved_gb']:.1f} GB reclaimed via NTFS hardlinks)."
                    )
