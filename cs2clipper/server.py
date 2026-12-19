"""Localhost HTTP API server + RFC Range video streaming + native Windows dialogs for CS2 Clipper."""

import glob
import hashlib
import json
import mimetypes
import os
import re
import secrets
import subprocess
import threading
import time
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from . import APP_NAME, __version__
from .build_archiver import (
    BuildArchiveManager,
    delete_archived_build,
    estimate_archive_space,
    get_branch_catalog,
    get_default_archive_dir,
    scan_archive_root,
)
from .cs2_env import (
    SafeConfigGuard,
    app_log,
    cleanup_stale_temp_files,
    detect_active_user_cfg_dir,
    detect_cs2_beta_branches,
    detect_gpu_names,
    detect_steam_accounts,
    find_csgo_dir,
    find_steam_path,
    get_bundle_root,
    get_monitor_resolution,
    inspect_cs2_builds,
    is_process_running,
    probe_gpu_encoder,
    read_cs2_protocol_version,
    read_cs2_video_info,
    read_steam_app_state,
    resolve_demo_build_requirement,
)
from .demo_scanner import extract_highlights, list_replay_files, normalize_name, scan_demos
from .dependencies import (
    find_ffmpeg,
    get_dependency_status,
    get_install_plan,
    install_blur_suite,
    install_ffmpeg_only,
)
from .presets import (
    DEFAULT_SETTINGS,
    VARIANT_DEFINITIONS,
    get_app_data_dir,
    load_settings,
    reset_settings,
    save_settings,
)
from .recorder import (
    RenderManager,
    build_render_plan,
    create_discord_copy,
    generate_clip_thumbnail,
    lossless_trim_clip,
)
from .steam_sync import SteamSyncManager, collect_existing_demo_names
from .win_native import (
    copy_file_to_clipboard,
    extract_demo_if_compressed,
    pick_demo_files,
    pick_folder,
)


def _parse_clip_variant_group(filename: str) -> tuple[str, str]:
    """Extract (group_stem, display_tag) from an exported clip filename for sibling A/B switching."""
    stem = os.path.splitext(filename)[0]
    tags = []
    # Peel trailing modifiers (Discord size, trim, timestamp)
    m_disc = re.search(r"_discord(\d+)mb$", stem, re.IGNORECASE)
    if m_disc:
        tags.append(f"{m_disc.group(1)} MB")
        stem = stem[:m_disc.start()]
    m_trim = re.search(r"_trim(?:_\d{6})?$", stem, re.IGNORECASE)
    if m_trim:
        tags.append("Trim")
        stem = stem[:m_trim.start()]
    stem = re.sub(r"_\d{6}$", "", stem)

    var_labels = [
        ("_lowflash_xray", "LowFlash"),
        ("_fragmovie", "Frag"),
        ("_cinematic", "Cine"),
        ("_slowmo", "0.5x"),
        ("_tight", "Tight"),
        ("_xray", "X-Ray"),
        ("_live", "Live"),
    ]
    base_tag = ""
    low = stem.lower()
    for suf, lbl in var_labels:
        if low.endswith(suf):
            base_tag = lbl
            stem = stem[:-len(suf)]
            break
    if base_tag and tags:
        label = f"{base_tag} {' '.join(reversed(tags))}"
    elif base_tag:
        label = base_tag
    elif tags:
        label = " ".join(reversed(tags))
    else:
        label = "Clip"
    return stem.lower(), label


def _highlight_matches_rendered(hl: dict, existing_files: list[str]) -> list[str]:
    """Match a highlight against already-rendered MP4 files in output_dir for the Rendered badge."""
    if not existing_files:
        return []
    map_clean = hl["map"].replace("de_", "").replace("cs_", "").lower()
    prefix = f"{map_clean}_r{hl['round']}_{hl['label'].lower()}_"
    p_tag = re.sub(r"[^a-zA-Z0-9._-]+", "_", (hl.get("player_name") or "").lower()).strip("_")[:16]
    matches = []
    for fn in existing_files:
        low = fn.lower()
        if not low.startswith(prefix):
            continue
        if p_tag and f"_{p_tag}_" not in low:
            # Allow legacy clips without player tag only if no other player tag sits in between
            # (strictly match when p_tag is present in filename, or fallback if player matches weapon start)
            wep = re.sub(r"[^a-zA-Z0-9._-]+", "_", (hl["weapons"][0].lower() if hl.get("weapons") else "")).strip("_")
            if not (wep and low.startswith(prefix + wep + "_")):
                continue
        matches.append(fn)
    # Prefer full master clips over discord copies first
    matches.sort(key=lambda fn: (1 if "_discord" in fn.lower() else 0, fn.lower()))
    return matches


def _safe_clip_path(output_dir: str, name: str) -> str:
    """Resolve a clip filename strictly inside output_dir (blocks path traversal)."""
    base = os.path.basename((name or "").strip())
    if not base or base in (".", "..") or not base.lower().endswith(".mp4"):
        raise ValueError("Invalid clip filename.")
    root = os.path.realpath(output_dir)
    fp = os.path.realpath(os.path.join(root, base))
    if not fp.lower().startswith(root.lower() + os.sep):
        raise ValueError("Invalid clip path.")
    return fp


class AppController:
    """Central in-memory state shared across HTTP handler threads."""

    def __init__(self):
        self.lock = threading.Lock()
        self.api_token = secrets.token_hex(24)
        self.recovered_backup = SafeConfigGuard.recover_pending_backup()
        self.settings = load_settings()

        # Restore persisted manual/external demos, pruning any removed files
        saved_extra = list(self.settings.get("extra_demos") or [])
        valid_extra = []
        seen_low = set()
        for p in saved_extra:
            if isinstance(p, str) and os.path.isfile(p) and p.lower().endswith(".dem"):
                norm = os.path.normpath(os.path.abspath(p))
                if norm.lower() not in seen_low:
                    seen_low.add(norm.lower())
                    valid_extra.append(norm)
        self.extra_demos: list[str] = valid_extra
        if len(valid_extra) != len(saved_extra):
            self.settings = save_settings({"extra_demos": valid_extra})

        # Clean stale temporary render folders (>24h old) & orphaned CS2 temp artifacts on startup
        try:
            csgo_dir = find_csgo_dir(find_steam_path(), self.settings.get("csgo_dir_override", ""))
            cleanup_stale_temp_files(csgo_dir)
        except Exception:
            pass

        self.parsed_demos: list[dict] = []
        self.scan_errors: list[dict] = []
        self.scan_state = {"running": False, "done": 0, "total": 0, "message": "Ready to scan"}
        self.dep_install_state = {"running": False, "pct": 0, "message": "", "error": None, "done": False}
        self.discord_state = {
            "running": False,
            "name": "",
            "target_mb": 10,
            "message": "",
            "output_name": None,
            "size_mb": None,
            "error": None,
        }
        self.render_mgr = RenderManager()
        self.archive_mgr = BuildArchiveManager()
        self.steam_sync = SteamSyncManager()
        self.gpu_names = detect_gpu_names()
        self.gpu_enc_cache = None
        self.started_at = time.time()
        self.last_heartbeat = time.time()
        self.closing_at = None
        self.has_client = False
        self.shutdown_requested = threading.Event()

    def get_output_dir(self) -> str:
        return self.settings.get("output_dir") or os.path.join(os.path.expanduser("~"), "Videos", "CS2 Clips")

    def get_gpu_encoder(self, force_refresh: bool = False) -> dict:
        if self.gpu_enc_cache is None or force_refresh:
            self.gpu_enc_cache = probe_gpu_encoder(find_ffmpeg())
        return self.gpu_enc_cache

    def get_status(self) -> dict:
        steam_path = find_steam_path()
        csgo_dir = find_csgo_dir(steam_path, self.settings.get("csgo_dir_override", ""))
        accounts = detect_steam_accounts(steam_path)
        user_cfg_dir = detect_active_user_cfg_dir(steam_path)
        vid_info = read_cs2_video_info(user_cfg_dir)
        mon_w, mon_h = get_monitor_resolution()
        deps = get_dependency_status()
        gpu_enc = self.get_gpu_encoder()

        replay_count = 0
        if csgo_dir:
            rdir = os.path.join(csgo_dir, "replays")
            if os.path.isdir(rdir):
                replay_count = len([f for f in glob.glob(os.path.join(rdir, "*.dem")) if not os.path.basename(f).startswith("_clip_tmp")])

        warnings = []
        app_state = read_steam_app_state(csgo_dir, steam_path)
        branches = detect_cs2_beta_branches(steam_path)
        builds = inspect_cs2_builds(csgo_dir, self.settings.get("extra_cs2_builds") or [])

        if not steam_path:
            warnings.append("Steam installation was not detected automatically.")
        if not csgo_dir:
            warnings.append("CS2 installation was not detected. Use 'Locate CS2 Folder' in Setup.")
        if app_state.get("beta_key"):
            warnings.append(f"CS2 is currently on Steam Beta '{app_state['beta_key']}' — switch Betas back to 'None' in Steam before playing matchmaking.")
        if vid_info.get("readonly"):
            warnings.append("Your cs2_video.txt is Read-Only — CS2 Clipper will safely preserve and restore its Read-Only lock.")
        if vid_info.get("aspect_mismatch"):
            warnings.append(
                f"CS2 video config uses {vid_info['width']}x{vid_info['height']} ({vid_info['aspect']}) with "
                f"{vid_info['aspect_mode_label']} — CS2 Clipper will automatically enforce {vid_info['expected_aspect_label']} during recording."
            )
        if vid_info.get("aspect") == "21:9" and self.settings.get("stretch") == "1920x1080":
            warnings.append("Ultrawide (21:9) CS2 resolution detected — consider setting Output Resolution to 'Native (No Stretch)' in Settings.")
        if self.recovered_backup:
            warnings.append("Recovered & restored your original CS2 config files from an interrupted previous session.")

        return {
            "app_name": APP_NAME,
            "version": __version__,
            "steam_path": steam_path,
            "csgo_dir": csgo_dir,
            "cs2_protocol": app_state.get("protocol") or read_cs2_protocol_version(csgo_dir),
            "steam_app_state": app_state,
            "beta_branches": branches,
            "cs2_builds": builds,
            "steam_running": is_process_running("steam.exe"),
            "cs2_running": is_process_running("cs2.exe"),
            "accounts": accounts,
            "video_info": vid_info,
            "monitor": {"width": mon_w, "height": mon_h},
            "gpu_names": self.gpu_names,
            "gpu_encoder": gpu_enc,
            "replay_count": replay_count,
            "extra_demos": list(self.extra_demos),
            "deps": deps,
            "warnings": warnings,
            "settings": self.settings,
            "default_settings": DEFAULT_SETTINGS,
            "variants": VARIANT_DEFINITIONS,
        }

    def start_dep_install(self, mode: str):
        with self.lock:
            if self.dep_install_state["running"]:
                raise RuntimeError("Dependency installation is already in progress.")
            self.dep_install_state = {"running": True, "pct": 0, "message": "Preparing...", "error": None, "done": False}

        def worker():
            try:
                def cb(pct, msg):
                    with self.lock:
                        self.dep_install_state["pct"] = pct
                        self.dep_install_state["message"] = msg
                if mode == "blur":
                    install_blur_suite(cb)
                else:
                    install_ffmpeg_only(cb)
                self.get_gpu_encoder(force_refresh=True)
                with self.lock:
                    self.dep_install_state["running"] = False
                    self.dep_install_state["done"] = True
                    self.dep_install_state["pct"] = 100
            except Exception as e:
                with self.lock:
                    self.dep_install_state["running"] = False
                    self.dep_install_state["error"] = str(e)

        threading.Thread(target=worker, daemon=True).start()

    def start_discord_copy(self, name: str, mb: float):
        out_dir = self.get_output_dir()
        fp = _safe_clip_path(out_dir, name)
        if not os.path.isfile(fp):
            raise FileNotFoundError("Clip file not found.")
        target_mb = max(2.0, min(500.0, float(mb)))

        with self.lock:
            if self.discord_state["running"]:
                raise RuntimeError("A Discord compression job is already running.")
            self.discord_state = {
                "running": True,
                "name": os.path.basename(fp),
                "target_mb": target_mb,
                "message": f"Starting 2-pass compression under {int(target_mb)} MB...",
                "output_name": None,
                "size_mb": None,
                "error": None,
            }

        def worker():
            try:
                def cb(msg):
                    with self.lock:
                        self.discord_state["message"] = msg

                disc_path = create_discord_copy(fp, target_mb=target_mb, progress_cb=cb)
                sz_mb = round(os.path.getsize(disc_path) / (1024 * 1024), 2)
                out_name = os.path.basename(disc_path)
                with self.lock:
                    self.discord_state.update({
                        "running": False,
                        "output_name": out_name,
                        "size_mb": sz_mb,
                        "message": f"Saved {out_name} ({sz_mb:.2f} MB)",
                        "error": None,
                    })
            except Exception as e:
                with self.lock:
                    self.discord_state.update({
                        "running": False,
                        "error": str(e),
                        "message": f"Error: {e}",
                    })

        threading.Thread(target=worker, daemon=True).start()

    def start_scan(self, limit: int | None = None):
        with self.lock:
            if self.scan_state["running"]:
                return
            self.scan_state = {"running": True, "done": 0, "total": 0, "message": "Finding CS2 demos..."}

        def worker():
            try:
                steam_path = find_steam_path()
                csgo_dir = find_csgo_dir(steam_path, self.settings.get("csgo_dir_override", ""))
                lim = int(limit) if limit is not None else int(self.settings.get("scan_limit", 20))
                demo_paths = list_replay_files(csgo_dir, self.extra_demos, limit=lim)
                with self.lock:
                    self.scan_state["total"] = len(demo_paths)

                def cb(done, total, msg):
                    with self.lock:
                        self.scan_state["done"] = done
                        self.scan_state["total"] = total
                        self.scan_state["message"] = msg

                parsed, errs = scan_demos(demo_paths, progress_cb=cb)
                with self.lock:
                    self.parsed_demos = parsed
                    self.scan_errors = errs
                    self.scan_state = {
                        "running": False,
                        "done": len(demo_paths),
                        "total": len(demo_paths),
                        "message": f"Scanned {len(parsed)} demo(s)",
                    }
            except Exception as e:
                with self.lock:
                    self.scan_state = {"running": False, "done": 0, "total": 0, "message": f"Scan error: {e}"}

        threading.Thread(target=worker, daemon=True).start()

    def get_scan_results(self, player_query: str = "", min_kills: int | str | None = None) -> dict:
        with self.lock:
            demos = list(self.parsed_demos)
            errs = list(self.scan_errors)
            st = dict(self.scan_state)

        steam_path = find_steam_path()
        accounts = detect_steam_accounts(steam_path)
        my_sids = {str(a["steamid64"]) for a in accounts}
        primary_sid = str(accounts[0]["steamid64"]) if accounts else None

        smart_2k_mode = (str(min_kills).lower() == "2s")
        if smart_2k_mode:
            mk = 2
        elif min_kills is not None and str(min_kills).isdigit():
            mk = int(min_kills)
        else:
            mk = int(self.settings.get("min_kills", 3))

        # Precompute per-player clip counts at current min_kills so the dropdown shows who has clips
        all_hls = extract_highlights(
            demos,
            target_steamids=None,
            player_query="__all__",
            min_kills=mk,
            lead_sec=float(self.settings.get("lead_sec", 4.5)),
            tail_sec=float(self.settings.get("tail_sec", 4.0)),
            smart_trim=bool(self.settings.get("smart_trim", True)),
            tight_gap_sec=float(self.settings.get("tight_gap_sec", 18.0)),
        )
        if smart_2k_mode:
            all_hls = [h for h in all_hls if h["kills_count"] >= 3 or h.get("is_value_2k")]
        clip_counts = {}
        for h in all_hls:
            sid_s = str(h["steamid64"])
            clip_counts[sid_s] = clip_counts.get(sid_s, 0) + 1

        # Collect ALL distinct human players seen across scanned demos (stringify steamid64 + preserve aliases)
        player_counts = {}
        for d in demos:
            seen_in_demo = set()
            for p in d["players"]:
                sid_s = str(p["steamid64"])
                if not sid_s or sid_s == "0" or p.get("fakeplayer"):
                    continue
                if sid_s in seen_in_demo:
                    continue
                seen_in_demo.add(sid_s)
                p_aliases = list(p.get("aliases") or [p["name"]])
                if sid_s not in player_counts:
                    player_counts[sid_s] = {
                        "steamid64": sid_s,
                        "accountid": p.get("accountid", 0),
                        "name": p["name"],
                        "aliases": p_aliases,
                        "matches": 0,
                        "clips": clip_counts.get(sid_s, 0),
                        "is_local": sid_s in my_sids,
                        "is_primary": sid_s == primary_sid,
                    }
                else:
                    for al in p_aliases:
                        if al and al not in player_counts[sid_s]["aliases"]:
                            player_counts[sid_s]["aliases"].append(al)
                player_counts[sid_s]["matches"] += 1

        # Also ensure any player who has a highlight (e.g. LAN/slot fallback) is always included
        for h in all_hls:
            sid_s = str(h["steamid64"])
            if sid_s and sid_s not in player_counts:
                player_counts[sid_s] = {
                    "steamid64": sid_s,
                    "accountid": h.get("accountid", 0),
                    "name": h["player_name"],
                    "aliases": list(h.get("player_aliases") or [h["player_name"]]),
                    "matches": 1,
                    "clips": clip_counts.get(sid_s, 0),
                    "is_local": sid_s in my_sids,
                    "is_primary": sid_s == primary_sid,
                }

        all_players = sorted(
            player_counts.values(),
            key=lambda x: (1 if x["is_primary"] else 0, 1 if x["is_local"] else 0, x["clips"], x["matches"], x["name"].lower()),
            reverse=True,
        )

        # Default target: primary Steam account if present in any demo, else all local accounts, else everyone
        eff_query = (player_query or "").strip()
        if eff_query == "__all__":
            highlights = all_hls
        elif eff_query:
            q_low = eff_query.lower()
            q_norm = normalize_name(eff_query)

            def _hl_matches(h):
                if q_low == str(h["steamid64"]) or q_low == str(h["accountid"]):
                    return True
                names = set(h.get("player_aliases") or [h["player_name"]])
                p_rec = player_counts.get(str(h["steamid64"]))
                if p_rec:
                    names.update(p_rec.get("aliases") or [])
                for nm in names:
                    if q_low in nm.lower() or (q_norm and q_norm in normalize_name(nm)):
                        return True
                return False

            highlights = [h for h in all_hls if _hl_matches(h)]
        elif primary_sid and primary_sid in player_counts:
            highlights = [h for h in all_hls if str(h["steamid64"]) == primary_sid]
        elif my_sids & set(player_counts.keys()):
            highlights = [h for h in all_hls if str(h["steamid64"]) in my_sids]
        else:
            highlights = all_hls

        # Annotate each returned highlight with its exact build requirement & already-rendered clips
        csgo_dir = find_csgo_dir(steam_path, self.settings.get("csgo_dir_override", ""))
        app_st = read_steam_app_state(csgo_dir, steam_path)
        branches = detect_cs2_beta_branches(steam_path)
        builds = inspect_cs2_builds(csgo_dir, self.settings.get("extra_cs2_builds") or [])
        out_dir = self.get_output_dir()
        existing_mp4s = [os.path.basename(f) for f in glob.glob(os.path.join(out_dir, "*.mp4"))] if os.path.isdir(out_dir) else []
        for h in highlights:
            h["build_req"] = resolve_demo_build_requirement(
                h.get("demo_protocol"),
                app_st.get("protocol"),
                app_st.get("beta_key", ""),
                branches,
                builds,
            )
            h["rendered_files"] = _highlight_matches_rendered(h, existing_mp4s)

        demo_summaries = [
            {
                "demo_name": d["demo_name"],
                "demo_path": d["demo_path"],
                "map": d["map"],
                "map_display": d["map_display"],
                "mtime_str": d["mtime_str"],
                "rounds": len(d["rounds"]),
                "size_mb": round(d.get("file_size", 0) / (1024 * 1024), 1),
            }
            for d in demos
        ]

        return {
            "scan": st,
            "demos": demo_summaries,
            "errors": errs,
            "players": all_players,
            "default_player": primary_sid if (primary_sid and primary_sid in player_counts) else "__all__",
            "highlights": highlights,
        }

    def list_rendered_clips(self) -> list[dict]:
        out_dir = self.get_output_dir()
        if not os.path.isdir(out_dir):
            return []
        clips = []
        groups: dict[str, list[dict]] = {}
        for fp in glob.glob(os.path.join(out_dir, "*.mp4")):
            try:
                st = os.stat(fp)
                fn = os.path.basename(fp)
                gkey, vtag = _parse_clip_variant_group(fn)
                rec = {
                    "name": fn,
                    "path": fp,
                    "size_mb": round(st.st_size / (1024 * 1024), 2),
                    "mtime": st.st_mtime,
                    "mtime_str": time.strftime("%Y-%m-%d %H:%M", time.localtime(st.st_mtime)),
                    "url": "/api/video?name=" + urllib.parse.quote(fn),
                    "thumb_url": "/api/thumb?name=" + urllib.parse.quote(fn),
                    "variant_tag": vtag,
                    "group_key": gkey,
                }
                clips.append(rec)
                groups.setdefault(gkey, []).append(rec)
            except OSError:
                continue
        clips.sort(key=lambda c: c["mtime"], reverse=True)
        for c in clips:
            sibs = groups.get(c["group_key"], [])
            if len(sibs) >= 2:
                sibs_sorted = sorted(sibs, key=lambda x: (1 if "MB" in x["variant_tag"] else 0, x["variant_tag"]))
                c["siblings"] = [
                    {"name": s["name"], "tag": s["variant_tag"], "size_mb": s["size_mb"], "url": s["url"]}
                    for s in sibs_sorted
                ]
            else:
                c["siblings"] = []
        return clips

    def register_archived_build(self, csgo_dir: str):
        """Thread-safely register an archived CS2 build folder into persistent settings."""
        resolved = find_csgo_dir(override=csgo_dir)
        if not resolved:
            return
        with self.lock:
            cur_list = list(self.settings.get("extra_cs2_builds") or [])
            if not any(d.lower() == resolved.lower() for d in cur_list):
                cur_list.append(resolved)
                self.settings = save_settings({"extra_cs2_builds": cur_list})

    def get_builds_catalog(self, archive_root_override: str = "") -> dict:
        steam_path = find_steam_path()
        csgo_dir = find_csgo_dir(steam_path, self.settings.get("csgo_dir_override", ""))
        root = (
            archive_root_override.strip()
            or (self.settings.get("builds_archive_dir") or "").strip()
            or get_default_archive_dir(csgo_dir)
        )
        return get_branch_catalog(
            main_csgo_dir=csgo_dir,
            steam_path=steam_path,
            extra_builds=self.settings.get("extra_cs2_builds") or [],
            archive_root=root,
        )

    def _existing_demo_names(self) -> set[str]:
        csgo_dir = find_csgo_dir(find_steam_path(), self.settings.get("csgo_dir_override", ""))
        return collect_existing_demo_names(csgo_dir, self.extra_demos)

    def get_sync_status(self) -> dict:
        return self.steam_sync.get_state(existing_demo_names=self._existing_demo_names())

    def start_sync_fetch(self, tabs: list[str] | None = None, pages: int = 2) -> None:
        self.steam_sync.start_fetch_matches(
            tabs=tabs,
            pages_per_tab=pages,
            existing_demo_names_fn=self._existing_demo_names,
        )

    def start_sync_download(self, match_ids: list[str]) -> int:
        csgo_dir = find_csgo_dir(find_steam_path(), self.settings.get("csgo_dir_override", ""))

        def _on_complete(completed_paths: list[str], using_replays: bool):
            if not using_replays and completed_paths:
                with self.lock:
                    existing_low = {p.lower() for p in self.extra_demos}
                    changed = False
                    for p in completed_paths:
                        if p.lower() not in existing_low:
                            self.extra_demos.append(p)
                            existing_low.add(p.lower())
                            changed = True
                    if changed:
                        self.settings = save_settings({"extra_demos": list(self.extra_demos)})
            self.start_scan()

        return self.steam_sync.start_download(match_ids, csgo_dir, on_complete=_on_complete)


def _native_file_dialog(mode: str, initial_dir: str = "") -> str | list[str] | None:
    """Open native Windows file/folder chooser via pure ctypes (no tkinter)."""
    if mode == "folder":
        return pick_folder("Select Clip Output Folder", initial_dir or os.path.expanduser("~"))
    if mode == "archive_root":
        return pick_folder("Select Multi-Build Archive Root Folder (NTFS Drive Recommended)", initial_dir or "C:\\")
    if mode in ("csgo", "extra_build"):
        title = (
            "Select Archived CS2 Build Folder (game/csgo or root)"
            if mode == "extra_build"
            else "Select CS2 'game/csgo' or 'Counter-Strike Global Offensive' Folder"
        )
        return pick_folder(title, initial_dir or r"C:\Program Files (x86)\Steam")
    if mode == "demo":
        return pick_demo_files(
            "Select CS2 Demo File(s) (.dem, .dem.gz, .dem.bz2, .zip)",
            initial_dir or os.path.expanduser("~/Downloads"),
        )
    return None


def _parse_byte_range(rng_header: str, fsize: int) -> tuple[int, int] | None:
    """Parse an HTTP Range: bytes=... header strictly per RFC 9110. Returns (start, end) or None if unsatisfiable."""
    if not rng_header or not rng_header.startswith("bytes=") or fsize <= 0:
        return None
    spec = rng_header[6:].split(",")[0].strip()
    if "-" not in spec:
        return None
    start_s, end_s = spec.split("-", 1)
    start_s, end_s = start_s.strip(), end_s.strip()
    try:
        if not start_s and not end_s:
            return None
        if not start_s:
            # Suffix byte range: last N bytes
            suffix = int(end_s)
            if suffix <= 0:
                return None
            start = max(0, fsize - suffix)
            end = fsize - 1
        else:
            start = int(start_s)
            end = int(end_s) if end_s else (fsize - 1)
    except ValueError:
        return None
    if start < 0 or start >= fsize or end < start:
        return None
    return start, min(end, fsize - 1)


def make_handler(ctrl: AppController):
    web_root = os.path.join(get_bundle_root(), "web")

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            pass  # Keep console clean

        def _send_json(self, obj, code=200):
            body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def _read_json(self) -> dict:
            n = int(self.headers.get("Content-Length") or 0)
            if n <= 0:
                return {}
            raw = self.rfile.read(n)
            return json.loads(raw.decode("utf-8"))

        def _is_authorized_post(self, path: str, body: dict) -> bool:
            """Guard all mutating POST routes with per-launch session token + localhost Origin check."""
            origin = (self.headers.get("Origin") or "").strip()
            if origin:
                parsed_orig = urllib.parse.urlparse(origin)
                if parsed_orig.scheme != "http" or parsed_orig.hostname not in ("127.0.0.1", "localhost"):
                    return False
                if parsed_orig.port and parsed_orig.port != self.server.server_address[1]:
                    return False

            tok = (self.headers.get("X-CS2C-Token") or "").strip()
            if tok and secrets.compare_digest(tok, ctrl.api_token):
                return True
            # navigator.sendBeacon('/api/closing', ...) cannot attach custom HTTP headers
            if path == "/api/closing":
                btok = str(body.get("token") or "")
                if btok and secrets.compare_digest(btok, ctrl.api_token):
                    return True
            return False

        def _serve_static(self, rel_path: str):
            safe = os.path.normpath(os.path.join(web_root, rel_path.lstrip("/")))
            if not safe.startswith(os.path.normpath(web_root)) or not os.path.isfile(safe):
                self.send_error(404)
                return
            ctype, _ = mimetypes.guess_type(safe)
            with open(safe, "rb") as f:
                raw = f.read()
            if rel_path.lstrip("/") == "index.html":
                html = raw.decode("utf-8")
                meta = f'  <meta name="cs2c-token" content="{ctrl.api_token}" />\n</head>'
                html = html.replace("</head>", meta, 1)
                data = html.encode("utf-8")
            else:
                data = raw
            self.send_response(200)
            ct = ctype or ("image/x-icon" if safe.endswith(".ico") else "application/octet-stream")
            if ct.startswith("text/") or ct in ("application/javascript", "application/json"):
                ct = f"{ct}; charset=utf-8"
            self.send_header("Content-Type", ct)
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store" if rel_path.lstrip("/") == "index.html" else "no-cache")
            self.end_headers()
            self.wfile.write(data)

        def _serve_video(self, query_dict: dict):
            name = (query_dict.get("name") or [""])[0]
            try:
                fp = _safe_clip_path(ctrl.get_output_dir(), name)
            except ValueError:
                self.send_error(400)
                return
            if not os.path.isfile(fp):
                self.send_error(404)
                return
            fsize = os.path.getsize(fp)
            if fsize <= 0:
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return

            rng = self.headers.get("Range")
            start, end = 0, fsize - 1
            status = 200
            if rng:
                parsed_rng = _parse_byte_range(rng, fsize)
                if parsed_rng is None:
                    self.send_response(416)
                    self.send_header("Content-Range", f"bytes */{fsize}")
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                start, end = parsed_rng
                status = 206

            length = end - start + 1
            self.send_response(status)
            self.send_header("Content-Type", "video/mp4")
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(length))
            if status == 206:
                self.send_header("Content-Range", f"bytes {start}-{end}/{fsize}")
            self.end_headers()
            try:
                with open(fp, "rb") as f:
                    f.seek(start)
                    rem = length
                    while rem > 0:
                        chunk = f.read(min(256 * 1024, rem))
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                        rem -= len(chunk)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                pass

        def _serve_thumb(self, query_dict: dict):
            name = (query_dict.get("name") or [""])[0]
            try:
                fp = _safe_clip_path(ctrl.get_output_dir(), name)
            except ValueError:
                self.send_error(400)
                return
            if not os.path.isfile(fp):
                self.send_error(404)
                return
            st = os.stat(fp)
            key = hashlib.sha1(f"{fp.lower()}|{st.st_size}|{int(st.st_mtime)}".encode("utf-8")).hexdigest()[:16]
            thumb_dir = os.path.join(get_app_data_dir(), "thumbs")
            thumb_fp = os.path.join(thumb_dir, f"{key}.jpg")
            if not os.path.isfile(thumb_fp):
                try:
                    generate_clip_thumbnail(fp, thumb_fp)
                except Exception:
                    self.send_error(404)
                    return
            try:
                with open(thumb_fp, "rb") as f:
                    data = f.read()
                self.send_response(200)
                self.send_header("Content-Type", "image/jpeg")
                self.send_header("Content-Length", str(len(data)))
                self.send_header("Cache-Control", "public, max-age=86400")
                self.end_headers()
                self.wfile.write(data)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                pass
            except OSError:
                self.send_error(404)

        def _handle_demo_upload(self):
            """Stream a drag-and-dropped demo (.dem/.dem.gz/.dem.bz2/.zip) safely to disk and register it."""
            if not self._is_authorized_post("/api/demos/upload", {}):
                return self._send_json({"ok": False, "error": "Unauthorized request (invalid session token)."}, 403)
            raw_name = urllib.parse.unquote(self.headers.get("X-File-Name") or "").strip()
            base = os.path.basename(raw_name)
            safe_base = re.sub(r"[^a-zA-Z0-9._-]+", "_", base).strip("._-")
            if not safe_base or not safe_base.lower().endswith((".dem", ".gz", ".bz2", ".zip")):
                return self._send_json({"ok": False, "error": "Only .dem, .dem.gz, .dem.bz2, or .zip demo files are supported."}, 400)

            n = int(self.headers.get("Content-Length") or 0)
            if n <= 0 or n > 1_500_000_000:
                return self._send_json({"ok": False, "error": "Invalid demo upload size."}, 400)

            drop_dir = os.path.join(get_app_data_dir(), "dropped_demos")
            os.makedirs(drop_dir, exist_ok=True)
            dst_path = os.path.join(drop_dir, safe_base)
            tmp_path = dst_path + ".part"
            try:
                rem = n
                with open(tmp_path, "wb") as out_f:
                    while rem > 0:
                        chunk = self.rfile.read(min(1024 * 1024, rem))
                        if not chunk:
                            break
                        out_f.write(chunk)
                        rem -= len(chunk)
                os.replace(tmp_path, dst_path)

                # Validate raw .dem header too before registering
                if dst_path.lower().endswith(".dem"):
                    with open(dst_path, "rb") as chk:
                        if chk.read(8) != b"PBDEMS2\x00":
                            os.remove(dst_path)
                            raise ValueError("Dropped file is not a valid CS2 Source 2 (.dem) replay.")
                    dems = [dst_path]
                    extracted = 0
                else:
                    dems = extract_demo_if_compressed(dst_path)
                    extracted = len(dems)
                    try:
                        os.remove(dst_path)
                    except OSError:
                        pass

                existing_low = {p.lower() for p in ctrl.extra_demos}
                added = []
                for d in dems:
                    if d.lower() not in existing_low:
                        ctrl.extra_demos.append(d)
                        existing_low.add(d.lower())
                        added.append(d)
                if added:
                    ctrl.settings = save_settings({"extra_demos": list(ctrl.extra_demos)})
                app_log(f"Drag-and-drop imported {len(dems)} demo(s) from {safe_base}")
                return self._send_json({
                    "ok": True,
                    "added_count": len(added),
                    "total_count": len(dems),
                    "extracted_count": extracted,
                    "files": [os.path.basename(d) for d in dems],
                })
            except Exception as ex:
                if os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
                return self._send_json({"ok": False, "error": str(ex)}, 400)

        def do_GET(self):
            parsed = urllib.parse.urlparse(self.path)
            path = parsed.path
            qs = urllib.parse.parse_qs(parsed.query)
            try:
                if path == "/api/ping":
                    return self._send_json({"ok": True, "version": __version__})
                if path in ("/", "/index.html"):
                    ctrl.closing_at = None
                    return self._serve_static("index.html")
                if path in ("/styles.css", "/app.js", "/favicon.ico"):
                    return self._serve_static(path.lstrip("/"))
                if path == "/api/video":
                    return self._serve_video(qs)
                if path == "/api/thumb":
                    return self._serve_thumb(qs)
                if path == "/api/status":
                    ctrl.closing_at = None
                    return self._send_json(ctrl.get_status())
                if path == "/api/deps/plan":
                    return self._send_json(get_install_plan())
                if path == "/api/deps/progress":
                    with ctrl.lock:
                        return self._send_json(dict(ctrl.dep_install_state))
                if path == "/api/scan/status":
                    pq = (qs.get("player") or [""])[0]
                    mk_s = (qs.get("min_kills") or [None])[0]
                    if mk_s == "2s":
                        mk = "2s"
                    elif mk_s and mk_s.isdigit():
                        mk = int(mk_s)
                    else:
                        mk = None
                    return self._send_json(ctrl.get_scan_results(player_query=pq, min_kills=mk))
                if path == "/api/render/status":
                    return self._send_json(ctrl.render_mgr.get_state())
                if path == "/api/builds/catalog":
                    ar = (qs.get("archive_root") or [""])[0]
                    return self._send_json(ctrl.get_builds_catalog(archive_root_override=ar))
                if path == "/api/builds/archive/status":
                    return self._send_json(ctrl.archive_mgr.get_state())
                if path == "/api/clips":
                    return self._send_json({"output_dir": ctrl.get_output_dir(), "clips": ctrl.list_rendered_clips()})
                if path == "/api/clips/discord/status":
                    with ctrl.lock:
                        return self._send_json(dict(ctrl.discord_state))
                if path == "/api/sync/status":
                    return self._send_json(ctrl.get_sync_status())
                self.send_error(404)
            except Exception as e:
                self._send_json({"ok": False, "error": str(e)}, 500)

        def do_POST(self):
            parsed = urllib.parse.urlparse(self.path)
            path = parsed.path
            try:
                if path == "/api/demos/upload":
                    return self._handle_demo_upload()

                body = self._read_json()
                if not self._is_authorized_post(path, body):
                    return self._send_json({"ok": False, "error": "Unauthorized request (invalid session token)."}, 403)

                if path == "/api/heartbeat":
                    ctrl.last_heartbeat = time.time()
                    ctrl.closing_at = None
                    ctrl.has_client = True
                    return self._send_json({"ok": True})

                if path == "/api/closing":
                    ctrl.closing_at = time.time()
                    return self._send_json({"ok": True})

                if path == "/api/deps/install":
                    mode = body.get("mode", "blur")
                    ctrl.start_dep_install(mode)
                    return self._send_json({"ok": True})

                if path == "/api/scan":
                    ctrl.start_scan(limit=body.get("limit"))
                    return self._send_json({"ok": True})

                if path == "/api/settings":
                    ctrl.settings = save_settings(body)
                    return self._send_json({"ok": True, "settings": ctrl.settings})

                if path == "/api/settings/reset":
                    ctrl.settings = reset_settings(preserve_paths=True)
                    return self._send_json({"ok": True, "settings": ctrl.settings})

                if path == "/api/browse":
                    mode = body.get("mode", "folder")
                    res = _native_file_dialog(mode, body.get("initial_dir", ""))
                    if mode == "demo" and isinstance(res, list) and res:
                        added = []
                        extracted_count = 0
                        extract_errors = []
                        existing_low = {p.lower() for p in ctrl.extra_demos}
                        for fp in res:
                            try:
                                dems = extract_demo_if_compressed(fp)
                                if not fp.lower().endswith(".dem"):
                                    extracted_count += len(dems)
                                for d in dems:
                                    if d.lower() not in existing_low:
                                        ctrl.extra_demos.append(d)
                                        existing_low.add(d.lower())
                                        added.append(d)
                            except Exception as ex:
                                extract_errors.append(f"{os.path.basename(fp)}: {ex}")
                        if added:
                            ctrl.settings = save_settings({"extra_demos": list(ctrl.extra_demos)})
                            ctrl.start_scan()
                        elif not extract_errors:
                            ctrl.start_scan()
                        return self._send_json({
                            "ok": True,
                            "result": added or res,
                            "added_count": len(added),
                            "extracted_count": extracted_count,
                            "errors": extract_errors,
                            "settings": ctrl.settings,
                        })
                    elif mode == "csgo" and isinstance(res, str) and res:
                        ctrl.settings = save_settings({"csgo_dir_override": res})
                    elif mode == "extra_build" and isinstance(res, str) and res:
                        resolved = find_csgo_dir(override=res)
                        if not resolved:
                            return self._send_json({"ok": False, "error": "Selected folder does not contain a valid CS2 installation (game/bin/win64/cs2.exe)."}, 400)
                        cur_list = list(ctrl.settings.get("extra_cs2_builds") or [])
                        if not any(d.lower() == resolved.lower() for d in cur_list):
                            cur_list.append(resolved)
                            ctrl.settings = save_settings({"extra_cs2_builds": cur_list})
                    elif mode == "folder" and isinstance(res, str) and res:
                        ctrl.settings = save_settings({"output_dir": res})
                    elif mode == "archive_root" and isinstance(res, str) and res:
                        ctrl.settings = save_settings({"builds_archive_dir": os.path.normpath(res)})
                    return self._send_json({"ok": True, "result": res, "settings": ctrl.settings})

                if path == "/api/builds/remove":
                    rem = (body.get("csgo_dir") or "").lower()
                    cur_list = [d for d in (ctrl.settings.get("extra_cs2_builds") or []) if d.lower() != rem]
                    ctrl.settings = save_settings({"extra_cs2_builds": cur_list})
                    return self._send_json({"ok": True, "settings": ctrl.settings})

                if path == "/api/builds/delete":
                    target_csgo = body.get("csgo_dir") or ""
                    steam_path = find_steam_path()
                    main_csgo = find_csgo_dir(steam_path, ctrl.settings.get("csgo_dir_override", ""))
                    ar = (body.get("archive_root") or ctrl.settings.get("builds_archive_dir") or "").strip() or None
                    res = delete_archived_build(target_csgo, ar, main_csgo)
                    rem = target_csgo.lower()
                    cur_list = [d for d in (ctrl.settings.get("extra_cs2_builds") or []) if d.lower() != rem]
                    ctrl.settings = save_settings({"extra_cs2_builds": cur_list})
                    return self._send_json({"ok": True, "deleted": res["deleted"], "settings": ctrl.settings})

                if path == "/api/builds/scan-root":
                    ar = (body.get("archive_root") or ctrl.settings.get("builds_archive_dir") or "").strip()
                    if not ar:
                        return self._send_json({"ok": False, "error": "Select an Archive Root folder first."}, 400)
                    ctrl.settings = save_settings({"builds_archive_dir": os.path.normpath(ar)})
                    steam_path = find_steam_path()
                    main_csgo = find_csgo_dir(steam_path, ctrl.settings.get("csgo_dir_override", ""))
                    found = scan_archive_root(ar, main_csgo)
                    added = 0
                    cur_list = list(ctrl.settings.get("extra_cs2_builds") or [])
                    low_set = {d.lower() for d in cur_list}
                    for b in found:
                        if b["csgo_dir"].lower() not in low_set:
                            cur_list.append(b["csgo_dir"])
                            low_set.add(b["csgo_dir"].lower())
                            added += 1
                    if added:
                        ctrl.settings = save_settings({"extra_cs2_builds": cur_list})
                    return self._send_json({"ok": True, "found": len(found), "added": added, "settings": ctrl.settings})

                if path == "/api/builds/estimate":
                    est = estimate_archive_space(
                        selected_count=int(body.get("selected_count", 0)),
                        existing_in_root_count=int(body.get("existing_in_root_count", 0)),
                        supports_hardlinks=bool(body.get("supports_hardlinks", True)),
                        mode=str(body.get("mode", "guided")),
                        seed_from_local=bool(body.get("seed_from_local", True)),
                    )
                    return self._send_json({"ok": True, **est})

                if path == "/api/builds/archive/start":
                    mode = str(body.get("mode", "guided"))
                    ar = (body.get("archive_root") or ctrl.settings.get("builds_archive_dir") or "").strip()
                    branches = body.get("branches") or []
                    seed_local = bool(body.get("seed_from_local", True))
                    if ar:
                        ctrl.settings = save_settings({"builds_archive_dir": os.path.normpath(ar)})
                    if mode == "current":
                        ctrl.archive_mgr.start_archive_current(ar, ctrl.settings, ctrl.register_archived_build)
                    elif mode == "depotdownloader":
                        ctrl.archive_mgr.start_depot_archive(branches, ar, ctrl.settings, seed_local, ctrl.register_archived_build)
                    else:
                        ctrl.archive_mgr.start_guided_archive(branches, ar, ctrl.settings, ctrl.register_archived_build)
                    return self._send_json({"ok": True})

                if path == "/api/builds/archive/cancel":
                    ctrl.archive_mgr.cancel()
                    return self._send_json({"ok": True})

                if path == "/api/builds/archive/skip":
                    ctrl.archive_mgr.skip_current()
                    return self._send_json({"ok": True})

                if path == "/api/builds/open-folder":
                    p = (body.get("path") or "").strip()
                    if p and os.path.isdir(p):
                        subprocess.Popen(["explorer", os.path.normpath(p)])
                        return self._send_json({"ok": True})
                    return self._send_json({"ok": False, "error": "Folder does not exist yet."}, 404)

                if path == "/api/steam/open-cs2":
                    os.startfile("steam://nav/games/details/730")
                    return self._send_json({"ok": True})

                if path == "/api/sync/qr/start":
                    ctrl.steam_sync.start_qr_login(on_signed_in=lambda: ctrl.start_sync_fetch())
                    return self._send_json({"ok": True})

                if path == "/api/sync/qr/cancel":
                    ctrl.steam_sync.cancel_qr_login()
                    return self._send_json({"ok": True})

                if path == "/api/sync/signout":
                    ctrl.steam_sync.sign_out()
                    return self._send_json({"ok": True})

                if path == "/api/sync/fetch":
                    ctrl.start_sync_fetch(
                        tabs=body.get("tabs"),
                        pages=int(body.get("pages", 2)),
                    )
                    return self._send_json({"ok": True})

                if path == "/api/sync/download":
                    cnt = ctrl.start_sync_download(body.get("match_ids") or [])
                    return self._send_json({"ok": True, "count": cnt})

                if path == "/api/sync/download/cancel":
                    ctrl.steam_sync.cancel_download()
                    return self._send_json({"ok": True})

                if path == "/api/render/plan":
                    items = body.get("items") or []
                    if not items:
                        return self._send_json({"ok": False, "error": "Select at least one multikill."}, 400)
                    plan = build_render_plan(items, ctrl.settings)
                    return self._send_json({
                        "ok": True,
                        "needs_switch": plan["needs_switch"],
                        "initial_beta": plan["initial_beta"],
                        "initial_display": plan["initial_display"],
                        "will_need_restore": plan["will_need_restore"],
                        "groups": plan["groups"],
                    })

                if path == "/api/render/start":
                    items = body.get("items") or []
                    if not items:
                        return self._send_json({"ok": False, "error": "Select at least one multikill to render."}, 400)
                    allow_close = bool(body.get("allow_close_cs2", False))
                    ctrl.render_mgr.start_batch(items, ctrl.settings, allow_close_cs2=allow_close)
                    return self._send_json({"ok": True})

                if path == "/api/render/skip-build":
                    ctrl.render_mgr.skip_current_build()
                    return self._send_json({"ok": True})

                if path == "/api/render/retry":
                    allow_close = body.get("allow_close_cs2")
                    cnt = ctrl.render_mgr.retry_failed(settings=ctrl.settings, allow_close_cs2=allow_close)
                    return self._send_json({"ok": True, "count": cnt})

                if path == "/api/render/cancel":
                    ctrl.render_mgr.cancel()
                    return self._send_json({"ok": True})

                if path == "/api/clips/discord":
                    name = body.get("name", "")
                    mb = float(body.get("mb", 10))
                    ctrl.start_discord_copy(name, mb)
                    return self._send_json({"ok": True, "started": True})

                if path == "/api/clips/trim":
                    fp = _safe_clip_path(ctrl.get_output_dir(), body.get("name", ""))
                    if not os.path.isfile(fp):
                        return self._send_json({"ok": False, "error": "Clip file not found."}, 404)
                    out_p = lossless_trim_clip(fp, float(body.get("start_s", 0.0)), float(body.get("end_s", 0.0)))
                    sz_mb = round(os.path.getsize(out_p) / (1024 * 1024), 2)
                    return self._send_json({"ok": True, "name": os.path.basename(out_p), "size_mb": sz_mb})

                if path == "/api/clips/copy":
                    fp = _safe_clip_path(ctrl.get_output_dir(), body.get("name", ""))
                    if not os.path.isfile(fp):
                        return self._send_json({"ok": False, "error": "Clip file not found."}, 404)
                    copy_file_to_clipboard(fp)
                    return self._send_json({"ok": True, "name": os.path.basename(fp)})

                if path == "/api/clips/delete":
                    fp = _safe_clip_path(ctrl.get_output_dir(), body.get("name", ""))
                    if not os.path.isfile(fp):
                        return self._send_json({"ok": False, "error": "Clip file not found."}, 404)
                    os.remove(fp)
                    return self._send_json({"ok": True, "deleted": os.path.basename(fp)})

                if path == "/api/clips/open-folder":
                    name = (body.get("name") or "").strip()
                    out_dir = ctrl.get_output_dir()
                    os.makedirs(out_dir, exist_ok=True)
                    if name:
                        fp = _safe_clip_path(out_dir, name)
                        if os.path.isfile(fp):
                            subprocess.Popen(["explorer", f"/select,{fp}"])
                            return self._send_json({"ok": True})
                    subprocess.Popen(["explorer", os.path.normpath(out_dir)])
                    return self._send_json({"ok": True})

                if path == "/api/shutdown":
                    ctrl.shutdown_requested.set()
                    return self._send_json({"ok": True})

                self.send_error(404)
            except FileNotFoundError as e:
                self._send_json({"ok": False, "error": str(e)}, 404)
            except Exception as e:
                err_msg = str(e)
                code = 409 if err_msg == "CS2_RUNNING" else 400
                self._send_json({"ok": False, "error": err_msg}, code)

    return Handler


def start_server(port: int = 0) -> tuple[ThreadingHTTPServer, AppController, int]:
    ctrl = AppController()
    httpd = ThreadingHTTPServer(("127.0.0.1", port), make_handler(ctrl))
    actual_port = httpd.server_address[1]
    return httpd, ctrl, actual_port
