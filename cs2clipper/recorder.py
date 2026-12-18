"""Fast cross-PC CS2 POV clip recorder, variant renderer, and cancellable batch queue."""

import copy
import ctypes
import os
import re
import shutil
import socket
import struct
import subprocess
import tempfile
import threading
import time
from ctypes import wintypes

from .cs2_env import (
    DisplayKeepAwake,
    SafeConfigGuard,
    app_log,
    aspect_ratio_mode_for_res,
    close_cs2,
    cs2_supports_playdemo_range,
    detect_active_user_cfg_dir,
    detect_cs2_beta_branches,
    find_csgo_dir,
    find_steam_path,
    get_monitor_resolution,
    inspect_cs2_builds,
    is_process_running,
    is_protocol_compatible,
    probe_gpu_encoder,
    read_cs2_video_info,
    read_steam_app_state,
    resolve_demo_build_requirement,
)
from .dependencies import find_blur_cli, find_ffmpeg
from .win_native import notify_windows


class RenderCancelled(Exception):
    pass


class VConsoleClient:
    def __init__(self, host="127.0.0.1", port=29000):
        self.host = host
        self.port = port
        self.sock = None
        self.version = 0x00D4
        self.lines = []
        self.lock = threading.Lock()
        self.running = False
        self.disconnected_at = None
        self.thread = None

    def connect(self, timeout=40.0, cancel_event: threading.Event | None = None) -> bool:
        t0 = time.time()
        while time.time() - t0 < timeout:
            if cancel_event and cancel_event.is_set():
                return False
            try:
                s = socket.create_connection((self.host, self.port), timeout=1.0)
                s.settimeout(0.5)
                self.sock = s
                self.running = True
                self.thread = threading.Thread(target=self._recv_loop, daemon=True)
                self.thread.start()
                return True
            except OSError:
                time.sleep(0.2)
        return False

    def _recv_exact(self, n):
        buf = bytearray()
        while len(buf) < n and self.running:
            try:
                chunk = self.sock.recv(n - len(buf))
                if not chunk:
                    return None
                buf.extend(chunk)
            except socket.timeout:
                continue
            except OSError:
                return None
        return bytes(buf) if len(buf) == n else None

    def _recv_loop(self):
        while self.running:
            hdr = self._recv_exact(12)
            if not hdr:
                break
            ptype, ver, rsv, plen, handle = struct.unpack(">4sHHHH", hdr)
            if ptype == b"PRNT" and ver >= 200:
                self.version = ver
            body_len = max(0, plen - 12)
            body = self._recv_exact(body_len) if body_len > 0 else b""
            if body is None:
                break
            if ptype == b"PRNT" and len(body) > 28:
                raw = body.rstrip(b"\x00")
                idx = raw.rfind(b"\x00")
                msg = (raw[idx + 1:] if idx >= 0 else raw).decode("utf-8", errors="replace").strip()
                if msg:
                    with self.lock:
                        self.lines.append((time.time(), msg))
        self.disconnected_at = time.time()

    def send_cmd(self, cmd: str):
        payload = cmd.encode("utf-8") + b"\x00"
        pkt = struct.pack(">4sHHHH", b"CMND", self.version, 0, 12 + len(payload), 0) + payload
        self.sock.sendall(pkt)

    def get_new_lines(self, cursor: int):
        with self.lock:
            return self.lines[cursor:], len(self.lines)

    def close(self):
        self.running = False
        if self.sock:
            try:
                self.sock.close()
            except OSError:
                pass


def build_convar_list(cfg: dict) -> list[str]:
    cmds = [
        # Cross-PC background safety: never mute audio or throttle FPS when user clicks another window
        "snd_mute_losefocus 0",
        "engine_no_focus_sleep 0",
        "fps_max 0",
    ]

    radar = cfg.get("radar", "live")
    if radar == "off":
        cmds.append("cl_drawhud_force_radar -1")
    elif radar == "live":
        cmds += [
            "cl_drawhud_force_radar 0",
            "cl_radar_square_when_spectating 0",
            "cl_radar_show_all_players_when_spectating 0",
        ]
    else:
        cmds += [
            "cl_drawhud_force_radar 0",
            "cl_radar_square_when_spectating 1",
            "cl_radar_show_all_players_when_spectating 1",
        ]

    cmds.append(f"cl_demo_predict {1 if cfg.get('trueview', True) else 0}")
    cmds.append(f"cl_trueview_show_status {2 if cfg.get('show_trueview_badge', False) else 0}")

    hud = cfg.get("hud", "alive-count")
    if hud == "none":
        cmds += ["cl_drawhud 0", "cl_draw_only_deathnotices 0"]
    elif hud == "killfeed-only":
        cmds += ["cl_drawhud 1", "cl_draw_only_deathnotices 1"]
    elif hud == "alive-count":
        cmds += [
            "cl_drawhud 1",
            "cl_draw_only_deathnotices 0",
            "cl_teamcounter_playercount_instead_of_avatars 1",
            "cl_spec_stats 0",
            "cl_spec_show_bindings 0",
        ]
    else:
        cmds += [
            "cl_drawhud 1",
            "cl_draw_only_deathnotices 0",
            "cl_teamcounter_playercount_instead_of_avatars 0",
            "cl_spec_stats 0",
            "cl_spec_show_bindings 0",
        ]

    cmds += [
        f"spec_show_xray {1 if cfg.get('xray', False) else 0}",
        f"r_spectator_flashbang_opacity {float(cfg.get('flash_opacity', 1.0)):.2f}",
        f"sv_nowinpanel {0 if cfg.get('win_panel', True) else 1}",
        f"tv_nochat {0 if cfg.get('show_chat', True) else 1}",
        f"r_show_build_info {1 if cfg.get('show_build_info', False) else 0}",
        "demo_ui_mode 0",
        f"cl_teamid_overhead_mode {int(cfg.get('overhead_mode', 2))}",
        f"cl_show_observer_crosshair {2 if cfg.get('match_crosshair', True) else 0}",
        f"cl_showloadout {1 if cfg.get('show_loadout', True) else 0}",
        f"cl_force_spec_hud_color_to_team {1 if cfg.get('team_hud_color', False) else 0}",
    ]

    if cfg.get("real_names", True):
        cmds += ["cl_sanitize_player_names 0", "cl_sanitize_muted_players 0"]
    if cfg.get("real_avatars", True):
        cmds += ["cl_hide_avatar_images 0"]
    if cfg.get("mute_music", False):
        cmds += ["snd_mvp_volume 0", "snd_roundend_volume 0"]

    return cmds


def probe_video_info(ffmpeg: str, path: str) -> tuple[float | None, float | None]:
    p = subprocess.run(
        [ffmpeg, "-hide_banner", "-i", path],
        capture_output=True, text=True, creationflags=0x08000000,
    )
    text = p.stderr
    dur = None
    fps = None
    m = re.search(r"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", text)
    if m:
        dur = int(m.group(1)) * 3600 + int(m.group(2)) * 60 + float(m.group(3))
    mf = re.search(r"(\d+(?:\.\d+)?)\s+fps", text)
    if mf:
        fps = float(mf.group(1))
    return dur, fps


def _build_ffmpeg_video_args(
    capture_res: tuple[int, int],
    stretch: str,
    gpu_enc: str | None,
    quality: int,
    copy_audio: bool = False,
    loudnorm: bool = False,
) -> list[str]:
    parts = []
    if stretch and stretch.lower() != "none":
        try:
            sw, sh = map(int, stretch.lower().split("x"))
            if (sw, sh) != capture_res:
                parts += ["-vf", f"scale={sw}:{sh}:flags=lanczos,setsar=1"]
        except Exception:
            pass

    # Peak bitrate cap derived from Quality slider (12=best -> 33M peak, 16=default -> 26M peak, 24 -> 12M peak)
    # Prevents 40-60 Mbps GPU CQP bloat on complex scenes while keeping high-motion CS2 footage razor sharp.
    target_mbps = max(8, min(24, int(round(38 - quality * 1.25))))
    max_mbps = max(12, int(round(target_mbps * 1.45)))
    buf_mbps = max_mbps * 2

    if gpu_enc == "h264_nvenc":
        cq = min(28, max(12, quality + 2))
        parts += [
            "-c:v", "h264_nvenc", "-rc", "vbr", "-cq", str(cq), "-b:v", "0",
            "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-preset", "p5", "-profile:v", "high", "-pix_fmt", "yuv420p",
        ]
    elif gpu_enc == "h264_amf":
        parts += [
            "-c:v", "h264_amf", "-rc", "vbr_peak",
            "-b:v", f"{target_mbps}M", "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-quality", "quality", "-profile:v", "high", "-pix_fmt", "yuv420p",
        ]
    elif gpu_enc == "h264_qsv":
        gq = min(28, max(14, quality + 3))
        parts += [
            "-c:v", "h264_qsv", "-global_quality", str(gq),
            "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-preset", "medium", "-profile:v", "high", "-pix_fmt", "yuv420p",
        ]
    else:
        parts += [
            "-c:v", "libx264", "-preset", "fast", "-crf", str(quality),
            "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-profile:v", "high", "-level", "4.2", "-pix_fmt", "yuv420p",
        ]
    if loudnorm:
        parts += ["-af", "loudnorm=I=-14:TP=-1.5:LRA=11", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]
    elif copy_audio:
        parts += ["-c:a", "copy", "-movflags", "+faststart"]
    else:
        parts += ["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]
    return parts


def _write_blur_config(
    dst_path: str,
    blur_amount: float,
    output_fps: int,
    interpolate: bool,
    quality: int,
    weighting: str,
    interp_fps: int,
    block_size: int,
    gpu_encoding: bool,
    custom_ffmpeg_filters: str,
    timescale: float = 1.0,
    brightness: float = 1.0,
    saturation: float = 1.0,
    contrast: float = 1.0,
):
    use_timescale = abs(timescale - 1.0) > 1e-4
    use_filters = any(abs(v - 1.0) > 1e-4 for v in (brightness, saturation, contrast))
    cfg = f"""[blur v2.42]

- blur
blur: true
blur amount: {blur_amount}
blur output fps: {output_fps}
blur weighting: {weighting}
blur gamma: 1

- interpolation
interpolate: {"true" if interpolate else "false"}
interpolated fps: {interp_fps}
interpolation method: svp

- pre-interpolation
pre-interpolate: false
pre-interpolated fps: 360

- deduplication
deduplicate: false
deduplicate method: svp

- rendering
encode preset: h264
quality: {quality}
preview: false
detailed filenames: false
copy dates: false

- gpu acceleration
gpu decoding: true
gpu interpolation: true
gpu encoding: {"true" if gpu_encoding else "false"}

- timescale
timescale: {"true" if use_timescale else "false"}
input timescale: 1
output timescale: {timescale}
adjust timescaled audio pitch: false

- filters
filters: {"true" if use_filters else "false"}
brightness: {brightness}
saturation: {saturation}
contrast: {contrast}

- advanced
advanced: true

- advanced deduplication
deduplicate range: 2
deduplicate threshold: 0.001

- advanced rendering
video container: mp4
custom ffmpeg filters: {custom_ffmpeg_filters}
debug: false

- advanced blur
blur weighting gaussian std dev: 1
blur weighting gaussian mean: 2
blur weighting gaussian bound: [0,2]

- advanced interpolation
svp interpolation preset: weak
svp interpolation algorithm: 13
interpolation block size: {block_size}
interpolation mask area: 0
rife model: rife-v4.26_ensembleFalse

- manual svp override
manual svp: false
super string: 
vectors string: 
smooth string: 
"""
    with open(dst_path, "w", encoding="utf-8") as f:
        f.write(cfg)


def create_discord_copy(video_path: str, target_mb: float = 10.0, progress_cb=None) -> str:
    """2-pass libx264 compression guaranteed strictly under target_mb (10 MB / 25 MB for Discord).

    Automatically downscales long clips to 720p (and 30 FPS when tight) so bitrate goes into
    clean detail instead of 1080p blocking artifacts, and verifies final size with a tight retry if needed.
    """
    ffmpeg = find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError("FFmpeg is not installed.")
    dur, src_fps = probe_video_info(ffmpeg, video_path)
    if not dur or dur <= 0:
        raise RuntimeError("Could not read duration of video file.")

    # Target strictly under both decimal MB (10,000,000 B) and MiB (10,485,760 B)
    hard_limit_bytes = int(target_mb * 995_000)
    safe_budget_bytes = int(target_mb * 950_000)

    audio_kbps = 64 if (target_mb <= 10 and dur > 45) else (96 if (target_mb <= 10 and dur > 22) else 128)
    total_kbps = (safe_budget_bytes * 8.0) / (dur * 1000.0)
    video_kbps = max(200, int(total_kbps * 0.94) - audio_kbps)

    vf_parts = []
    res_label = "1080p"
    if video_kbps < 650:
        vf_parts.append("scale='min(960,iw)':-2:flags=lanczos")
        res_label = "540p"
    elif video_kbps < 1400:
        vf_parts.append("scale='min(1280,iw)':-2:flags=lanczos")
        res_label = "720p"

    if video_kbps < 1200 and (src_fps is None or src_fps > 32):
        vf_parts.append("fps=30")
        res_label += "30"

    vf_args = ["-vf", ",".join(vf_parts)] if vf_parts else []

    base, ext = os.path.splitext(video_path)
    out_path = f"{base}_discord{int(target_mb)}mb{ext}"
    tmp_dir = tempfile.mkdtemp(prefix="cs2clipper_2pass_")
    passlog = os.path.join(tmp_dir, "x264_2pass")
    tmp_out = os.path.join(tmp_dir, "out.mp4")

    try:
        if progress_cb:
            progress_cb(f"Pass 1/2 analyzing for {int(target_mb)} MB ({res_label} @ {video_kbps} kbps)...")
        subprocess.run([
            ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
            "-i", video_path, *vf_args,
            "-c:v", "libx264", "-preset", "fast", "-b:v", f"{video_kbps}k",
            "-pass", "1", "-passlogfile", passlog,
            "-pix_fmt", "yuv420p", "-an", "-f", "mp4", os.devnull,
        ], check=True, creationflags=0x08000000)

        def _run_pass2(v_kbps: int, label_prefix: str):
            if progress_cb:
                progress_cb(f"{label_prefix} ({res_label} @ {v_kbps} kbps)...")
            subprocess.run([
                ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
                "-i", video_path, *vf_args,
                "-c:v", "libx264", "-preset", "fast", "-b:v", f"{v_kbps}k",
                "-maxrate", f"{int(v_kbps * 1.25)}k", "-bufsize", f"{v_kbps * 2}k",
                "-pass", "2", "-passlogfile", passlog,
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", f"{audio_kbps}k",
                "-movflags", "+faststart",
                tmp_out,
            ], check=True, creationflags=0x08000000)

        _run_pass2(video_kbps, f"Pass 2/2 encoding under {int(target_mb)} MB")

        # Strict size guard: if mux overhead pushed it over target_mb, do one fast pass-2 tighten
        actual_bytes = os.path.getsize(tmp_out)
        if actual_bytes > hard_limit_bytes:
            ratio = (hard_limit_bytes * 0.94) / actual_bytes
            tighter_kbps = max(180, int(video_kbps * ratio))
            _run_pass2(tighter_kbps, f"Tightening to fit strictly under {int(target_mb)} MB")

        shutil.move(tmp_out, out_path)
        return out_path
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def generate_clip_thumbnail(mp4_path: str, thumb_path: str) -> str:
    """Extract a lightweight 240px JPEG thumbnail for an exported MP4 clip."""
    ffmpeg = find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError("FFmpeg is not installed.")
    os.makedirs(os.path.dirname(thumb_path), exist_ok=True)
    dur, _ = probe_video_info(ffmpeg, mp4_path)
    seek_s = min(1.5, max(0.1, (dur or 2.0) * 0.25))
    tmp_thumb = thumb_path + ".tmp.jpg"
    try:
        subprocess.run([
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-ss", f"{seek_s:.2f}", "-i", mp4_path,
            "-vframes", "1", "-vf", "scale=240:-2:flags=bilinear",
            "-q:v", "5", tmp_thumb,
        ], check=True, creationflags=0x08000000)
        os.replace(tmp_thumb, thumb_path)
        return thumb_path
    finally:
        if os.path.exists(tmp_thumb):
            try:
                os.remove(tmp_thumb)
            except OSError:
                pass


def lossless_trim_clip(mp4_path: str, start_s: float, end_s: float) -> str:
    """Losslessly cut a sub-range from an exported MP4 using ffmpeg -c copy (~0.2s, zero quality loss)."""
    ffmpeg = find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError("FFmpeg is not installed.")
    dur, _ = probe_video_info(ffmpeg, mp4_path)
    s0 = max(0.0, float(start_s))
    s1 = float(end_s)
    if dur and s1 > dur:
        s1 = dur
    if s1 <= s0 + 0.25:
        raise ValueError("End time must be at least 0.25s after Start time.")

    base, ext = os.path.splitext(mp4_path)
    out_path = f"{base}_trim{ext}"
    if os.path.exists(out_path):
        stamp = time.strftime("%H%M%S")
        out_path = f"{base}_trim_{stamp}{ext}"

    tmp_out = out_path + ".part.mp4"
    try:
        subprocess.run([
            ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
            "-ss", f"{s0:.3f}", "-to", f"{s1:.3f}", "-i", mp4_path,
            "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart",
            tmp_out,
        ], check=True, creationflags=0x08000000)
        os.replace(tmp_out, out_path)
        return out_path
    finally:
        if os.path.exists(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass


def _stitch_tight_segments(
    trimmed_mp4: str,
    highlight: dict,
    ffmpeg: str,
    work_dir: str,
    log_cb,
) -> str:
    """Cut >18s dead stretches between kills from the captured raw master using FFmpeg trim+concat."""
    segs = highlight.get("tight_segments") or []
    if len(segs) < 2:
        return trimmed_mp4

    tr = float(highlight.get("tickrate") or 64.0)
    base_tick = int(highlight["start_tick"])
    dur, _ = probe_video_info(ffmpeg, trimmed_mp4)
    max_t = float(dur or 9999.0)

    intervals = []
    for s_tick, e_tick in segs:
        t0 = max(0.0, (int(s_tick) - base_tick) / tr)
        t1 = min(max_t, (int(e_tick) - base_tick) / tr)
        if t1 > t0 + 0.5:
            intervals.append((t0, t1))

    if len(intervals) < 2:
        return trimmed_mp4

    fc_parts = []
    concat_in = []
    for idx, (t0, t1) in enumerate(intervals):
        fc_parts.append(f"[0:v]trim=start={t0:.3f}:end={t1:.3f},setpts=PTS-STARTPTS[v{idx}]")
        fc_parts.append(f"[0:a]atrim=start={t0:.3f}:end={t1:.3f},asetpts=PTS-STARTPTS[a{idx}]")
        concat_in.append(f"[v{idx}][a{idx}]")
    fc_parts.append(f"{''.join(concat_in)}concat=n={len(intervals)}:v=1:a=1[vout][aout]")
    fc = ";".join(fc_parts)

    tight_raw = os.path.join(work_dir, f"tight_{int(time.time() * 1000) % 100000}.mp4")
    total_s = sum(t1 - t0 for t0, t1 in intervals)
    log_cb(f"Tight cut: stitching {len(intervals)} active segment(s) (~{total_s:.1f}s, skipping dead gaps)...")
    subprocess.run([
        ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
        "-i", trimmed_mp4,
        "-filter_complex", fc,
        "-map", "[vout]", "-map", "[aout]",
        "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "256k",
        tight_raw,
    ], check=True, creationflags=0x08000000)
    return tight_raw


def _sanitize_filename(name: str) -> str:
    return re.sub(r"[^a-zA-Z0-9._-]+", "_", name).strip("_")


def _apply_variant_overrides(base_cfg: dict, variant_id: str) -> dict:
    """Build concrete render settings for a variant while preserving user defaults."""
    cfg = copy.deepcopy(base_cfg)
    cfg.setdefault("timescale", 1.0)
    cfg.setdefault("brightness", 1.0)
    cfg.setdefault("saturation", 1.0)
    cfg.setdefault("contrast", 1.0)

    if variant_id == "xray":
        cfg["xray"] = True
        cfg["fps"] = min(int(cfg.get("fps", 120)), 60)  # Fast 60->600->60 for alternate replay
    elif variant_id == "lowflash_xray":
        cfg["xray"] = True
        cfg["flash_opacity"] = 0.30
        cfg["fps"] = min(int(cfg.get("fps", 120)), 60)
    elif variant_id == "fragmovie":
        cfg["hud"] = "killfeed-only"
        cfg["radar"] = "off"
        cfg["win_panel"] = False
        cfg["blur_amount"] = 0.75
        cfg["blur_weighting"] = "gaussian"
        cfg["saturation"] = 1.18
        cfg["contrast"] = 1.06
    elif variant_id == "cinematic":
        cfg["blur_amount"] = 0.75
        cfg["blur_weighting"] = "gaussian"
        cfg["saturation"] = 1.18
        cfg["contrast"] = 1.06
    elif variant_id == "slowmo":
        cfg["timescale"] = 0.5
        cfg["blur_amount"] = 0.45
        cfg["blur_weighting"] = "gaussian"
        cfg["saturation"] = 1.14
        cfg["contrast"] = 1.04
    return cfg


def _build_direct_ffmpeg_filter_args(capture_res: tuple[int, int], cfg: dict) -> tuple[list[str], list[str], bool]:
    """Build (-vf, -af, can_copy_audio) for FFmpeg-only encoding (no blur-cli)."""
    vf_parts = []
    stretch = cfg.get("stretch", "1920x1080")
    if stretch and stretch.lower() != "none":
        try:
            sw, sh = map(int, stretch.lower().split("x"))
            if (sw, sh) != capture_res:
                vf_parts.append(f"scale={sw}:{sh}:flags=lanczos,setsar=1")
        except Exception:
            pass
    ts = float(cfg.get("timescale", 1.0))
    if abs(ts - 1.0) > 1e-4:
        vf_parts.append(f"setpts={1.0 / ts:.4f}*PTS")
    if any(abs(float(cfg.get(k, 1.0)) - 1.0) > 1e-4 for k in ("brightness", "saturation", "contrast")):
        b = float(cfg.get("brightness", 1.0)) - 1.0
        c = float(cfg.get("contrast", 1.0))
        s = float(cfg.get("saturation", 1.0))
        vf_parts.append(f"eq=brightness={b:.3f}:contrast={c:.3f}:saturation={s:.3f}")
    vf_args = ["-vf", ",".join(vf_parts)] if vf_parts else []
    af_parts = []
    if abs(ts - 1.0) > 1e-4:
        af_parts.append(f"atempo={max(0.5, min(2.0, ts)):.3f}")
    if bool(cfg.get("loudnorm", False)):
        af_parts.append("loudnorm=I=-14:TP=-1.5:LRA=11")
    af_args = ["-af", ",".join(af_parts)] if af_parts else []
    return vf_args, af_args, (len(af_args) == 0)


def _run_ffmpeg_final_encode(
    ffmpeg: str,
    input_args: list[str],
    final_out: str,
    capture_res: tuple[int, int],
    cfg: dict,
    gpu_enc: str | None,
    log_cb,
):
    """Encode final MP4 via FFmpeg with automatic CPU libx264 fallback on GPU encoder failure."""
    os.makedirs(os.path.dirname(final_out), exist_ok=True)
    vf_args, af_args, copy_audio = _build_direct_ffmpeg_filter_args(capture_res, cfg)
    enc_args = _build_ffmpeg_video_args(capture_res, "none", gpu_enc, int(cfg.get("quality", 16)), copy_audio=copy_audio)
    out_fps = str(int(cfg.get("blur_output_fps", 60)))
    log_cb(f"Encoding final MP4 with FFmpeg ({gpu_enc or 'libx264'}, {out_fps} FPS)...")
    p = subprocess.run([
        ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
        *input_args, *vf_args, *af_args, *enc_args,
        "-r", out_fps,
        final_out,
    ], capture_output=True, text=True, creationflags=0x08000000)
    if p.returncode != 0:
        if gpu_enc:
            log_cb(f"GPU encoder ({gpu_enc}) failed; retrying with CPU libx264...")
            _run_ffmpeg_final_encode(ffmpeg, input_args, final_out, capture_res, cfg, None, log_cb)
            return
        raise RuntimeError(f"FFmpeg encode failed: {p.stderr[-400:]}")


def _postprocess_trimmed(
    trimmed_mp4: str,
    final_out: str,
    capture_res: tuple[int, int],
    cfg: dict,
    ffmpeg: str,
    blur_cli: str | None,
    gpu_enc: str | None,
    work_dir: str,
    cancel_event: threading.Event,
    log_cb,
):
    os.makedirs(os.path.dirname(final_out), exist_ok=True)
    use_blur = bool(cfg.get("blur", True)) and bool(blur_cli)

    if use_blur:
        blur_dir = os.path.join(work_dir, f"blur_{int(time.time() * 1000) % 100000}")
        os.makedirs(blur_dir, exist_ok=True)
        blur_in = os.path.join(blur_dir, "clip_highfps.mp4")
        blur_out = os.path.join(blur_dir, "clip_blurred.mp4")
        try:
            os.link(trimmed_mp4, blur_in)
        except OSError:
            shutil.copy2(trimmed_mp4, blur_in)

        ff_args = _build_ffmpeg_video_args(
            capture_res,
            cfg.get("stretch", "1920x1080"),
            gpu_enc,
            int(cfg.get("quality", 16)),
            loudnorm=bool(cfg.get("loudnorm", False)),
        )
        _write_blur_config(
            os.path.join(blur_dir, ".blur-config.cfg"),
            blur_amount=float(cfg.get("blur_amount", 0.49)),
            output_fps=int(cfg.get("blur_output_fps", 60)),
            interpolate=bool(cfg.get("blur_interpolate", True)),
            quality=int(cfg.get("quality", 16)),
            weighting=cfg.get("blur_weighting", "equal"),
            interp_fps=int(cfg.get("blur_interp_fps", 600)),
            block_size=int(cfg.get("blur_block_size", 16)),
            gpu_encoding=bool(gpu_enc),
            custom_ffmpeg_filters=" ".join(ff_args),
            timescale=float(cfg.get("timescale", 1.0)),
            brightness=float(cfg.get("brightness", 1.0)),
            saturation=float(cfg.get("saturation", 1.0)),
            contrast=float(cfg.get("contrast", 1.0)),
        )
        log_cb(f"Motion blur ({cfg.get('blur_interp_fps', 600)}fps -> {cfg.get('blur_output_fps', 60)}fps, enc={gpu_enc or 'libx264'})...")
        proc = subprocess.Popen(
            [blur_cli, "-v", "-i", blur_in, "-o", blur_out],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
            creationflags=0x08000000,
        )
        last_lines = []
        assert proc.stdout is not None
        for line in proc.stdout:
            if cancel_event.is_set():
                proc.terminate()
                raise RenderCancelled("Render cancelled by user.")
            s = line.strip()
            if s:
                last_lines.append(s)
                if len(last_lines) > 15:
                    last_lines.pop(0)
                if "% complete" in s or "render finished" in s:
                    log_cb(f"blur-cli: {s}")
        proc.wait()
        if proc.returncode != 0 or not os.path.isfile(blur_out):
            # Automatic fallback to CPU libx264 if GPU encoder failed on an unusual driver
            if gpu_enc:
                log_cb(f"GPU encoder ({gpu_enc}) failed; retrying with CPU libx264...")
                _postprocess_trimmed(trimmed_mp4, final_out, capture_res, cfg, ffmpeg, blur_cli, None, work_dir, cancel_event, log_cb)
                return
            raise RuntimeError("blur-cli failed:\n" + "\n".join(last_lines[-8:]))
        shutil.copy2(blur_out, final_out)
    else:
        _run_ffmpeg_final_encode(ffmpeg, ["-i", trimmed_mp4], final_out, capture_res, cfg, gpu_enc, log_cb)

    if int(cfg.get("discord_mb", 0)) > 0:
        create_discord_copy(final_out, float(cfg["discord_mb"]), log_cb)


def _force_stop_proc(proc: subprocess.Popen):
    if proc.poll() is not None:
        return
    try:
        proc.terminate()
        proc.wait(timeout=3.0)
    except Exception:
        try:
            proc.kill()
            proc.wait(timeout=3.0)
        except Exception:
            pass


def _push_pid_window_behind(pid: int) -> bool:
    """Safely send a visible window owned by pid behind other apps (HWND_BOTTOM, no minimize, no focus steal)."""
    try:
        user32 = ctypes.windll.user32
        HWND_BOTTOM = 1
        SWP_NOMOVE = 0x0002
        SWP_NOSIZE = 0x0001
        SWP_NOACTIVATE = 0x0010
        moved = False

        @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
        def enum_cb(hwnd, _lp):
            nonlocal moved
            if not user32.IsWindowVisible(hwnd):
                return True
            win_pid = wintypes.DWORD(0)
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(win_pid))
            if win_pid.value == pid:
                user32.SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)
                moved = True
            return True

        user32.EnumWindows(enum_cb, 0)
        return moved
    except Exception:
        return False


def _capture_cs2_raw(
    highlight: dict,
    cfg: dict,
    csgo_dir: str,
    user_cfg_dir: str | None,
    ffmpeg: str,
    work_dir: str,
    keep_awake: DisplayKeepAwake,
    cancel_event: threading.Event,
    log_cb,
    direct_final_out: str | None = None,
    gpu_enc: str | None = None,
) -> tuple[str, tuple[int, int]]:
    """Launch CS2, lock POV via VConsole2, capture high-FPS MP4, restore configs, and return (output_path, (rw, rh)).

    When direct_final_out is supplied (blur OFF & no sibling post-FX variants reusing the master),
    combines preroll trim + scale + final encode into a single FFmpeg pass with zero extra generation loss.
    """
    cs2_exe = os.path.normpath(os.path.join(csgo_dir, r"..\bin\win64\cs2.exe"))
    if not os.path.isfile(cs2_exe):
        raise FileNotFoundError(f"cs2.exe not found at {cs2_exe}")

    dem_path = os.path.abspath(highlight["demo_path"])
    if not os.path.isfile(dem_path):
        raise FileNotFoundError(f"Demo file no longer exists: {dem_path}")

    # Determine safe capture resolution clamped to monitor bounds
    mon_w, mon_h = get_monitor_resolution()
    vid_info = read_cs2_video_info(user_cfg_dir)
    rres = str(cfg.get("render_res", "auto")).lower()
    if rres and rres != "auto" and "x" in rres:
        rw, rh = map(int, rres.split("x"))
    else:
        rw, rh = vid_info["width"], vid_info["height"]
    if rw > mon_w or rh > mon_h:
        log_cb(f"Clamping capture resolution {rw}x{rh} to monitor size {mon_w}x{mon_h}...")
        scale = min(mon_w / rw, mon_h / rh)
        rw = max(640, (int(rw * scale) // 2) * 2)
        rh = max(480, (int(rh * scale) // 2) * 2)

    fps = int(cfg.get("fps", 120))
    bitrate = int(cfg.get("bitrate", 0)) or (45 if fps >= 120 else 35 if fps >= 60 else 25)
    tr = float(highlight.get("tickrate") or 64.0)
    start_tick = max(0, int(highlight["start_tick"]))
    end_tick = max(start_tick + int(round(1.5 * tr)), int(highlight["end_tick"]))
    clip_est_s = round((end_tick - start_tick) / tr, 1)
    expected_skip_tick = max(0, start_tick - 100)
    accountid = int(highlight["accountid"])
    spec_slot = int(highlight["spec_slot"])
    slot_idx = spec_slot - 1

    # Stage demo inside game/csgo/replays if external (FACEIT / Downloads / live replays for archived build)
    copied_demo = None
    if os.path.normcase(dem_path).startswith(os.path.normcase(csgo_dir) + os.sep):
        demo_rel = os.path.relpath(dem_path, csgo_dir).replace("\\", "/")
    else:
        replays_dir = os.path.join(csgo_dir, "replays")
        os.makedirs(replays_dir, exist_ok=True)
        copied_demo = os.path.join(replays_dir, "_clip_tmp_input.dem")
        log_cb("Copying demo into build replays/ temporarily...")
        shutil.copy2(dem_path, copied_demo)
        demo_rel = "replays/_clip_tmp_input.dem"

    os.makedirs(os.path.join(csgo_dir, "cfg"), exist_ok=True)
    cfg_tmp = os.path.join(csgo_dir, "cfg", "ace_render_tmp.cfg")
    conlog_path = os.path.join(csgo_dir, "console.log")
    movie_dir = os.path.join(csgo_dir, "movie_ace_tmp")
    raw_mp4 = os.path.join(movie_dir, "clip_raw.mp4")

    guard = SafeConfigGuard(user_cfg_dir)
    guard.backup()
    supports_playdemo_range = cs2_supports_playdemo_range(csgo_dir)

    try:
        guard.write_video_overrides(rw, rh, cfg.get("graphics_preset", "max-fast"))
        live_cmds = build_convar_list(cfg)
        if supports_playdemo_range:
            cfg_text = "\n".join(live_cmds) + "\n" + (
                f"demo_quitafterplayback 1\n"
                f"host_framerate {fps}\n"
                f'playdemo "{demo_rel}" start={start_tick} end={end_tick} '
                f"--startmovie movie_ace_tmp/clip_raw mp4 framerate {fps} bitrate {bitrate} no_unique_dir quit\n"
            )
        else:
            # Older CS2 beta builds (e.g. 1.40.8.8, 1.41.2.9) do not support playdemo start=/end=,
            # and standalone startmovie is restricted from console. Launching playdemo with --startmovie,
            # immediately seeking via VConsole demo_goto on tick 1, and stopping with disconnect at end_tick
            # skips straight to the highlight and finalizes a clean MP4 automatically.
            cfg_text = "\n".join(live_cmds) + "\n" + (
                f"demo_quitafterplayback 1\n"
                f"host_framerate {fps}\n"
                f'playdemo "{demo_rel}" '
                f"--startmovie movie_ace_tmp/clip_raw mp4 framerate {fps} bitrate {bitrate} no_unique_dir quit\n"
            )
        with open(cfg_tmp, "w", encoding="utf-8") as f:
            f.write(cfg_text)

        cmd = [
            cs2_exe, "-steam", "-insecure", "-novid", "-vconsole",
            "-windowed", "-noborder", "-w", str(rw), "-h", str(rh),
            "-condebug", "+exec", "ace_render_tmp.cfg",
        ]

        demo_render_frames = None
        legacy_landed_tick = None
        legacy_stop_tick = None
        for attempt in range(1, 3):
            if cancel_event.is_set():
                raise RenderCancelled("Render cancelled by user.")
            if os.path.exists(movie_dir):
                shutil.rmtree(movie_dir, ignore_errors=True)
            os.makedirs(movie_dir, exist_ok=True)
            if os.path.exists(conlog_path):
                try:
                    os.remove(conlog_path)
                except OSError:
                    pass

            keep_awake.pulse()
            demo_render_frames = None
            legacy_landed_tick = None
            legacy_stop_tick = None
            fatal_demo_error = None
            playback_finished_at = None
            movie_finished = False
            t0 = time.time()
            last_pulse = t0
            recent_lines = []
            bg_mode = bool(cfg.get("background_cs2", True))
            pushed_behind = False
            _, aspect_lbl = aspect_ratio_mode_for_res(rw, rh)
            mode_note = "" if supports_playdemo_range else ", legacy beta seek"
            log_cb(f"Launching CS2 ({rw}x{rh} [{aspect_lbl}] @ {fps} FPS{mode_note}, attempt {attempt}/2)...")
            si = None
            if bg_mode:
                si = subprocess.STARTUPINFO()
                si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                si.wShowWindow = 4  # SW_SHOWNOACTIVATE
            proc = subprocess.Popen(cmd, cwd=os.path.dirname(cs2_exe), startupinfo=si)
            vc = VConsoleClient()
            try:
                if not vc.connect(timeout=45, cancel_event=cancel_event):
                    _force_stop_proc(proc)
                    if cancel_event.is_set():
                        raise RenderCancelled("Render cancelled by user.")
                    raise RuntimeError("Could not connect to CS2 VConsole (port 29000). Ensure Steam is open and CS2 is up to date.")

                cursor = 0
                locked = False
                skip_prefix = f"Demo Skipping finished at tick {expected_skip_tick}"
                max_wait = max(600, int(((end_tick - start_tick) / tr) * (fps / 12.0) + 240))

                # State for legacy CS2 builds without playdemo start=/end=
                legacy_phase = "loading"  # loading -> seeking -> recording -> stopping
                legacy_seek_tick = max(0, start_tick - int(round(1.6 * tr)))
                legacy_end_guard_tick = end_tick + int(round(0.35 * tr))
                legacy_last_poll = t0 + 1.0
                legacy_phase_at = t0
                legacy_last_log_pct = -1

                while proc.poll() is None:
                    if cancel_event.is_set():
                        _force_stop_proc(proc)
                        raise RenderCancelled("Render cancelled by user.")
                    if bg_mode and not pushed_behind:
                        if _push_pid_window_behind(proc.pid):
                            pushed_behind = True
                    now = time.time()
                    if now - last_pulse >= 15.0:
                        keep_awake.pulse()
                        last_pulse = now
                    if now - t0 > max_wait:
                        _force_stop_proc(proc)
                        raise TimeoutError(f"CS2 capture exceeded {max_wait}s timeout.")
                    new_lines, cursor = vc.get_new_lines(cursor)
                    for ts, line in new_lines:
                        recent_lines.append(line)
                        if len(recent_lines) > 25:
                            recent_lines.pop(0)

                        # Detect incompatible/unplayable old CS2 demos immediately
                        if (
                            "NETWORK_DISCONNECT_REPLAY_INCOMPATIBLE" in line
                            or "is incompatible" in line
                            or "Error opening demo" in line
                            or "Couldn't open" in line
                            or "Failed to start recording movie" in line
                        ):
                            fatal_demo_error = line
                            log_cb(f"CS2 ERROR: {line}")

                        if "Demo Skipping finished" in line:
                            log_cb(f"CS2: {line}")
                        elif "Demo playback finished" in line:
                            log_cb(f"CS2: {line}")
                            if playback_finished_at is None:
                                playback_finished_at = now
                        elif "Started recording movie" in line:
                            log_cb(f"CS2: {line}")
                        elif "Finishing movie" in line:
                            movie_finished = True
                            log_cb(f"CS2: {line}")
                        elif "Restarting audio" in line:
                            log_cb("CS2 audio device changed during render...")

                        mf = re.search(r"Demo playback finished\s*\([^,]+,\s*(\d+)\s+render frames", line)
                        if mf:
                            demo_render_frames = int(mf.group(1))

                        if supports_playdemo_range:
                            if (skip_prefix in line or (expected_skip_tick > 100 and "Demo Skipping finished at tick " in line and "tick 0" not in line)) and not locked:
                                if accountid > 0:
                                    vc.send_cmd(f"spec_lock_to_accountid {accountid}")
                                vc.send_cmd(f"spec_player {spec_slot}")
                                vc.send_cmd("spec_mode 2")
                                for c in live_cmds:
                                    vc.send_cmd(c)
                                locked = True
                                if bg_mode:
                                    _push_pid_window_behind(proc.pid)
                                log_cb(f"Locked POV to {highlight['player_name']} — capturing {clip_est_s}s...")
                        else:
                            # Legacy VConsole range recording (CS2 builds without playdemo start=/end=)
                            m_cur = re.search(r"Currently playing\s+(\d+)\s+of\s+(\d+)\s+ticks", line)
                            if m_cur:
                                cur_t = int(m_cur.group(1))
                                tot_t = int(m_cur.group(2))
                                if legacy_phase == "loading" and tot_t > 0 and cur_t > 0:
                                    if legacy_seek_tick > tot_t - 64:
                                        legacy_seek_tick = max(0, tot_t - 128)
                                    if legacy_seek_tick <= cur_t + 32:
                                        # Highlight is right at the start of the demo; no seek needed
                                        legacy_landed_tick = cur_t
                                        if accountid > 0:
                                            vc.send_cmd(f"spec_lock_to_accountid {accountid}")
                                        vc.send_cmd(f"spec_player {spec_slot}")
                                        vc.send_cmd("spec_mode 2")
                                        for c in live_cmds:
                                            vc.send_cmd(c)
                                        locked = True
                                        legacy_phase = "recording"
                                        legacy_phase_at = now
                                        log_cb(f"Locked POV to {highlight['player_name']} at tick {cur_t} — capturing {clip_est_s}s...")
                                    else:
                                        log_cb(f"Demo loaded ({tot_t} ticks) — seeking directly to tick {legacy_seek_tick}...")
                                        vc.send_cmd(f"demo_goto {legacy_seek_tick}")
                                        legacy_phase = "seeking"
                                        legacy_phase_at = now
                                elif legacy_phase == "seeking" and (now - legacy_phase_at > 5.0):
                                    if cur_t >= legacy_seek_tick - 256:
                                        legacy_landed_tick = cur_t
                                        if accountid > 0:
                                            vc.send_cmd(f"spec_lock_to_accountid {accountid}")
                                        vc.send_cmd(f"spec_player {spec_slot}")
                                        vc.send_cmd("spec_mode 2")
                                        for c in live_cmds:
                                            vc.send_cmd(c)
                                        locked = True
                                        legacy_phase = "recording"
                                        legacy_phase_at = now
                                        log_cb(f"Locked POV to {highlight['player_name']} at tick {cur_t} — capturing {clip_est_s}s...")
                                    else:
                                        log_cb(f"Retrying seek to tick {legacy_seek_tick} (currently at {cur_t})...")
                                        vc.send_cmd(f"demo_goto {legacy_seek_tick}")
                                        legacy_phase_at = now
                                elif legacy_phase == "recording":
                                    legacy_stop_tick = cur_t
                                    span = max(1, end_tick - start_tick)
                                    pct = max(0, min(100, int(((cur_t - start_tick) / span) * 100)))
                                    if pct >= legacy_last_log_pct + 20:
                                        legacy_last_log_pct = pct
                                        log_cb(f"Recording clip ({pct}%, tick {cur_t}/{end_tick})...")
                                    if cur_t >= legacy_end_guard_tick or (tot_t > 0 and cur_t >= tot_t - 16):
                                        log_cb(f"Reached end tick {cur_t}/{end_tick} — finalizing MP4...")
                                        vc.send_cmd("disconnect")
                                        legacy_phase = "stopping"
                                        legacy_phase_at = now

                            m_skip = re.search(r"Demo Skipping finished at tick\s+(\d+)", line)
                            if m_skip and legacy_phase == "seeking":
                                landed = int(m_skip.group(1))
                                if landed >= max(0, legacy_seek_tick - 512) or legacy_seek_tick <= 256:
                                    legacy_landed_tick = landed
                                    if accountid > 0:
                                        vc.send_cmd(f"spec_lock_to_accountid {accountid}")
                                    vc.send_cmd(f"spec_player {spec_slot}")
                                    vc.send_cmd("spec_mode 2")
                                    for c in live_cmds:
                                        vc.send_cmd(c)
                                    locked = True
                                    legacy_phase = "recording"
                                    legacy_phase_at = now
                                    legacy_last_poll = now
                                    if bg_mode:
                                        _push_pid_window_behind(proc.pid)
                                    log_cb(
                                        f"Locked POV to {highlight['player_name']} at tick {landed} "
                                        f"— capturing {clip_est_s}s..."
                                    )

                        if locked and "TrueView active for slot " in line and f"slot {slot_idx}" not in line:
                            if accountid > 0:
                                vc.send_cmd(f"spec_lock_to_accountid {accountid}")
                            vc.send_cmd(f"spec_player {spec_slot}")
                            vc.send_cmd("spec_mode 2")

                    # Periodic VConsole triggers for legacy beta build range capture
                    if not supports_playdemo_range and vc.disconnected_at is None:
                        try:
                            if legacy_phase == "loading" and (now - legacy_last_poll >= 0.3):
                                vc.send_cmd("demo_goto")
                                legacy_last_poll = now
                            elif legacy_phase == "seeking" and (now - legacy_last_poll >= 2.0) and (now - legacy_phase_at >= 4.0):
                                vc.send_cmd("demo_goto")
                                legacy_last_poll = now
                            elif legacy_phase == "recording" and (now - legacy_last_poll >= 0.45):
                                vc.send_cmd("demo_goto")
                                legacy_last_poll = now
                            elif legacy_phase == "stopping":
                                if (movie_finished and (now - legacy_phase_at > 6.0)) or (now - legacy_phase_at > 15.0):
                                    vc.send_cmd("quit")
                                    if playback_finished_at is None:
                                        playback_finished_at = now
                                    legacy_phase_at = now + 999.0
                        except OSError:
                            pass

                    # Shutdown hang watchdogs: CS2 sometimes deadlocks inside Source2Shutdown after aborting/finishing
                    if fatal_demo_error and (playback_finished_at is not None or vc.disconnected_at is not None):
                        if now - (playback_finished_at or vc.disconnected_at) > 3.5:
                            log_cb("CS2 hung during shutdown after rejecting demo; terminating process...")
                            _force_stop_proc(proc)
                            break
                    elif playback_finished_at is not None:
                        aborted = (demo_render_frames is not None and demo_render_frames < 5 and not movie_finished)
                        grace = 5.0 if aborted else 25.0
                        if now - playback_finished_at > grace:
                            log_cb("CS2 hung during shutdown after playback finished; terminating process...")
                            _force_stop_proc(proc)
                            break
                    elif vc.disconnected_at is not None and (now - vc.disconnected_at) > 10.0:
                        log_cb("CS2 VConsole closed (Source2Shutdown) but process hung; terminating...")
                        _force_stop_proc(proc)
                        break

                    time.sleep(0.05)
            finally:
                vc.close()

            # Check console.log as backup if incompatible message wasn't caught over VConsole
            if not fatal_demo_error and os.path.isfile(conlog_path):
                try:
                    tail_txt = open(conlog_path, encoding="utf-8", errors="replace").read()[-8000:]
                    m_inc = re.search(r"(NETWORK_DISCONNECT_REPLAY_INCOMPATIBLE[^\r\n]*)", tail_txt)
                    if m_inc:
                        fatal_demo_error = m_inc.group(1).strip()
                except Exception:
                    pass

            if fatal_demo_error:
                raise RuntimeError(
                    f"Demo incompatible with your installed CS2 build ({fatal_demo_error}). "
                    f"Older CS2 demos from previous major updates cannot be replayed on the current CS2 client."
                )

            raw_ok = os.path.isfile(raw_mp4) and os.path.getsize(raw_mp4) > 50_000
            if (proc.returncode == 0 or movie_finished) and raw_ok:
                break
            if attempt < 2 and not cancel_event.is_set():
                log_cb(f"CS2 exited unexpectedly (code {proc.returncode}); retrying in 3s...")
                time.sleep(3.0)
            else:
                tail = " | ".join(recent_lines[-4:])
                raise RuntimeError(f"CS2 exited with code {proc.returncode} without producing a valid clip. Last log: {tail}")

        # Restore original user configs right away once CS2 exits
        guard.restore()

        raw_dur, raw_fps = probe_video_info(ffmpeg, raw_mp4)
        eff_fps = raw_fps or float(fps)
        clip_dur_limit = None
        if not supports_playdemo_range and legacy_landed_tick is not None and raw_dur:
            stop_t = legacy_stop_tick or legacy_end_guard_tick
            post_seek_s = max(0.0, (stop_t - legacy_landed_tick) / tr)
            preroll_s = max(0.0, raw_dur - post_seek_s)
            offset_to_start_s = max(0.0, (start_tick - legacy_landed_tick) / tr)
            trim_s = round(min(max(0.0, raw_dur - 1.0), preroll_s + offset_to_start_s + 0.15), 2)
            clip_dur_limit = round(max(1.0, (end_tick - start_tick) / tr), 3)
        elif raw_dur and demo_render_frames:
            preroll_s = max(0.0, raw_dur - (demo_render_frames / eff_fps))
            trim_s = round(preroll_s + 0.5, 2)
        else:
            trim_s = 4.0

        pre_ss = max(0.0, trim_s - 0.5)
        post_ss = trim_s - pre_ss
        input_args = ["-ss", f"{pre_ss:.3f}", "-i", raw_mp4, "-ss", f"{post_ss:.3f}"]
        if clip_dur_limit is not None:
            input_args += ["-t", f"{clip_dur_limit:.3f}"]

        if direct_final_out:
            log_cb(f"Single-pass trim ({trim_s:.2f}s preroll) + final encode...")
            _run_ffmpeg_final_encode(ffmpeg, input_args, direct_final_out, (rw, rh), cfg, gpu_enc, log_cb)
            if int(cfg.get("discord_mb", 0)) > 0:
                create_discord_copy(direct_final_out, float(cfg["discord_mb"]), log_cb)
            return direct_final_out, (rw, rh)

        trimmed_mp4 = os.path.join(work_dir, f"trimmed_{int(time.time() * 1000) % 100000}.mp4")
        log_cb(f"Trimming {trim_s:.2f}s preroll from raw master (audio stream-copied)...")
        trim_cmd = [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "warning",
            *input_args,
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p",
            "-c:a", "copy",
            trimmed_mp4,
        ]
        subprocess.run(trim_cmd, check=True, creationflags=0x08000000)
        return trimmed_mp4, (rw, rh)
    finally:
        guard.restore()
        for p in (cfg_tmp, conlog_path, os.path.join(csgo_dir, "timedemo_profile.csv"), copied_demo):
            if p and os.path.exists(p):
                try:
                    os.remove(p)
                except OSError:
                    pass
        if os.path.exists(movie_dir):
            shutil.rmtree(movie_dir, ignore_errors=True)


def build_render_plan(items: list[dict], settings: dict) -> dict:
    """Analyze selected highlights and group them by CS2 build / Steam Beta branch."""
    steam_path = find_steam_path()
    main_csgo = find_csgo_dir(steam_path, settings.get("csgo_dir_override", ""))
    app_st = read_steam_app_state(main_csgo, steam_path)
    branches = detect_cs2_beta_branches(steam_path)
    builds = inspect_cs2_builds(main_csgo, settings.get("extra_cs2_builds") or [])

    groups_map: dict[str, dict] = {}
    ordered_items = []
    for item in items:
        hl = item["highlight"]
        req = resolve_demo_build_requirement(
            hl.get("demo_protocol"),
            app_st.get("protocol"),
            app_st.get("beta_key", ""),
            branches,
            builds,
        )
        if req["compatible_now"]:
            gkey = "__now__"
            glabel = req["label"] if req["archived_csgo_dir"] else f"Current build ({app_st.get('patch_version') or 'Installed'})"
            target_beta = None
        else:
            tb = req["target_beta"]  # "" = Live (None), or e.g. "1.41.2.9"
            gkey = f"beta:{tb}"
            glabel = "Live (None)" if tb == "" else f"Steam Beta {tb}"
            target_beta = tb

        if gkey not in groups_map:
            groups_map[gkey] = {
                "key": gkey,
                "label": glabel,
                "target_beta": target_beta,
                "needs_switch": target_beta is not None,
                "clip_count": 0,
                "highlights": [],
            }
        variants = list(dict.fromkeys(item.get("variants") or ["live"]))
        groups_map[gkey]["clip_count"] += len(variants)
        groups_map[gkey]["highlights"].append(f"{hl['map_display']} R{hl['round']} {hl['label']}")
        ordered_items.append((0 if gkey == "__now__" else 1, gkey, item, req))

    # Run compatible-now clips first, then each beta branch group together
    ordered_items.sort(key=lambda x: (x[0], x[1]))
    groups = sorted(groups_map.values(), key=lambda g: (0 if not g["needs_switch"] else 1, g["key"]))
    needs_switch = any(g["needs_switch"] for g in groups)
    initial_beta = app_st.get("beta_key", "")
    # Will need a restore switch back if the last beta group differs from initial_beta
    last_beta = next((g["target_beta"] for g in reversed(groups) if g["needs_switch"]), initial_beta)
    will_need_restore = needs_switch and (last_beta != initial_beta)

    return {
        "needs_switch": needs_switch,
        "initial_beta": initial_beta,
        "initial_display": initial_beta or "None (Live)",
        "will_need_restore": will_need_restore,
        "groups": groups,
        "ordered_entries": [(it, req) for _, _, it, req in ordered_items],
    }


POSTFX_REUSE_VARIANTS = ("cinematic", "slowmo", "tight")


def build_clip_filename(hl: dict, variant: str) -> str:
    """Build a crisp, human-readable MP4 filename including clutch tag when applicable."""
    map_clean = hl["map"].replace("de_", "").replace("cs_", "")
    wep_tag = _sanitize_filename(hl["weapons"][0].lower()) if hl.get("weapons") else "clip"
    p_tag = _sanitize_filename(hl.get("player_name", "").lower())[:16]
    parts = [map_clean, f"r{hl['round']}", hl["label"].lower()]
    if int(hl.get("clutch_1vx") or 0) >= 2:
        parts.append(f"1v{int(hl['clutch_1vx'])}")
    if p_tag:
        parts.append(p_tag)
    parts += [wep_tag, variant]
    base = _sanitize_filename("_".join(parts))
    return f"{base}.mp4"


class RenderManager:
    """Thread-safe sequential render queue with live progress, guided Steam build switching, retry, and cancellation."""

    def __init__(self):
        self.lock = threading.Lock()
        self.cancel_event = threading.Event()
        self.skip_build_event = threading.Event()
        self.worker_thread = None
        self._last_jobs: list[dict] = []
        self._last_settings: dict = {}
        self._last_allow_close: bool = False
        self.state = {
            "running": False,
            "current_index": 0,
            "total_jobs": 0,
            "failed_count": 0,
            "current_label": "",
            "status_line": "Idle",
            "waiting_for_build": None,
            "jobs": [],
            "logs": [],
            "completed_files": [],
            "error": None,
        }

    def get_state(self) -> dict:
        with self.lock:
            return copy.deepcopy(self.state)

    def _log(self, msg: str):
        ts = time.strftime("%H:%M:%S")
        app_log(msg, "RENDER")
        with self.lock:
            self.state["status_line"] = msg
            self.state["logs"].append(f"[{ts}] {msg}")
            if len(self.state["logs"]) > 200:
                self.state["logs"] = self.state["logs"][-200:]

    def cancel(self):
        self.cancel_event.set()
        self.skip_build_event.set()
        self._log("Cancelling render queue...")

    def skip_current_build(self):
        self.skip_build_event.set()

    def retry_failed(self, settings: dict | None = None, allow_close_cs2: bool | None = None) -> int:
        """Re-queue only the failed jobs from the most recent batch."""
        with self.lock:
            if self.state["running"]:
                raise RuntimeError("A render job is already running.")
            failed_ids = {j["job_id"] for j in self.state["jobs"] if j["status"] == "failed"}
            if not failed_ids:
                raise RuntimeError("No failed clips to retry.")
            by_hid: dict[str, dict] = {}
            for orig in self._last_jobs:
                if orig["job_id"] in failed_ids:
                    hid = orig["highlight"]["id"]
                    if hid not in by_hid:
                        by_hid[hid] = {"highlight": orig["highlight"], "variants": []}
                    if orig["variant"] not in by_hid[hid]["variants"]:
                        by_hid[hid]["variants"].append(orig["variant"])
            items = list(by_hid.values())
            eff_settings = settings or self._last_settings
            eff_close = self._last_allow_close if allow_close_cs2 is None else allow_close_cs2
        if not items:
            raise RuntimeError("No failed clips available to retry.")
        self.start_batch(items, eff_settings, allow_close_cs2=eff_close)
        return sum(len(it["variants"]) for it in items)

    def start_batch(self, items: list[dict], settings: dict, allow_close_cs2: bool = False):
        """items: list of {highlight: dict, variants: [variant_id, ...]}"""
        with self.lock:
            if self.state["running"]:
                raise RuntimeError("A render job is already running.")

        if is_process_running("cs2.exe"):
            if not allow_close_cs2:
                raise RuntimeError("CS2_RUNNING")

        if not is_process_running("steam.exe"):
            raise RuntimeError("Steam does not appear to be running. Please open Steam first so CS2 can launch cleanly.")

        ffmpeg = find_ffmpeg()
        if not ffmpeg:
            raise RuntimeError("FFmpeg is not installed. Please install dependencies in the Setup panel first.")

        plan = build_render_plan(items, settings)

        # Expand grouped items into individual render tasks (keeping post-FX variants after their source capture)
        jobs = []
        for item, req in plan["ordered_entries"]:
            hl = item["highlight"]
            variants = list(dict.fromkeys(item.get("variants") or ["live"]))
            needs_post_only = [v for v in variants if v in POSTFX_REUSE_VARIANTS]
            cs2_vars = [v for v in variants if v not in POSTFX_REUSE_VARIANTS]
            if needs_post_only and not cs2_vars:
                # If user picked ONLY 'tight' (or cine/slowmo), run post-FX directly from a fresh capture
                ordered = needs_post_only
            else:
                ordered = cs2_vars + needs_post_only
            for v in ordered:
                jobs.append({
                    "job_id": f"{hl['id']}_{v}",
                    "highlight": hl,
                    "variant": v,
                    "label": f"{hl['map_display']} R{hl['round']} {hl['label']} [{hl.get('player_name', '?')}] ({v})",
                    "filename": build_clip_filename(hl, v),
                    "archived_csgo_dir": req.get("archived_csgo_dir"),
                    "required_beta": req.get("target_beta"),  # None=now, ""=Live(None), "1.41.2.9"=Beta
                    "status": "pending",
                    "output_path": None,
                    "duration_s": None,
                    "elapsed_s": None,
                    "error": None,
                })

        self.cancel_event.clear()
        self.skip_build_event.clear()
        with self.lock:
            self._last_jobs = copy.deepcopy(jobs)
            self._last_settings = copy.deepcopy(settings)
            self._last_allow_close = bool(allow_close_cs2)
            self.state = {
                "running": True,
                "current_index": 0,
                "total_jobs": len(jobs),
                "failed_count": 0,
                "current_label": jobs[0]["label"] if jobs else "",
                "status_line": "Starting render queue...",
                "waiting_for_build": None,
                "jobs": [{k: j[k] for k in ("job_id", "label", "variant", "filename", "status", "output_path", "elapsed_s", "error")} for j in jobs],
                "logs": [],
                "completed_files": [],
                "error": None,
            }

        self.worker_thread = threading.Thread(
            target=self._run_worker,
            args=(jobs, copy.deepcopy(settings), allow_close_cs2, plan["initial_beta"]),
            daemon=True,
        )
        self.worker_thread.start()

    def _wait_for_steam_beta(
        self,
        target_beta: str,
        demo_protocol: int | None,
        main_csgo_dir: str,
        steam_path: str | None,
        branches: list[dict],
        clips_waiting: int,
        is_restore_step: bool = False,
    ) -> bool:
        """Pause queue and watch appmanifest_730.acf + steam.inf until Steam finishes switching to target_beta.
        Returns True if target build is now ready, False if skipped/cancelled.
        """
        self.skip_build_event.clear()
        target_display = target_beta if target_beta else "None (Live)"
        if is_restore_step:
            self._log(f"All clips rendered. Waiting for you to switch CS2 Steam Beta back to '{target_display}' (or click Dismiss)...")
        else:
            self._log(f"Paused: switch CS2 in Steam -> Properties -> Betas -> '{target_display}' ({clips_waiting} clip(s) waiting)...")

        while not self.cancel_event.is_set() and not self.skip_build_event.is_set():
            st = read_steam_app_state(main_csgo_dir, steam_path)
            cur_beta = st.get("beta_key", "")
            updating = bool(st.get("updating", False))
            cur_proto = st.get("protocol")

            if is_restore_step:
                matched = (cur_beta.lower() == target_beta.lower()) and not updating
            elif target_beta == "":
                matched = (cur_beta == "") and not updating and is_protocol_compatible(demo_protocol, cur_proto, branches)
            else:
                matched = (
                    not updating
                    and (cur_beta.lower() == target_beta.lower() or is_protocol_compatible(demo_protocol, cur_proto, branches))
                )

            if matched and not is_process_running("cs2.exe"):
                with self.lock:
                    self.state["waiting_for_build"] = None
                self._log(f"Detected CS2 build {st.get('patch_version') or target_display} ready!")
                return True

            dl_mb = round(st.get("bytes_downloaded", 0) / (1024 * 1024), 1)
            tot_mb = round(st.get("bytes_to_download", 0) / (1024 * 1024), 1)
            with self.lock:
                self.state["waiting_for_build"] = {
                    "target_beta": target_beta,
                    "target_display": target_display,
                    "current_beta": cur_beta or "None (Live)",
                    "current_patch": st.get("patch_version") or "?",
                    "steam_updating": updating,
                    "progress_pct": st.get("progress_pct", 0.0) if updating else 0.0,
                    "downloaded_mb": dl_mb,
                    "total_mb": tot_mb,
                    "clips_waiting": clips_waiting,
                    "is_restore_step": is_restore_step,
                }
            time.sleep(1.0)

        with self.lock:
            self.state["waiting_for_build"] = None
        return False

    def _run_worker(self, jobs: list[dict], settings: dict, allow_close_cs2: bool, initial_beta: str = ""):
        steam_path = find_steam_path()
        main_csgo_dir = find_csgo_dir(steam_path, settings.get("csgo_dir_override", ""))
        user_cfg_dir = detect_active_user_cfg_dir(steam_path)
        branches = detect_cs2_beta_branches(steam_path)
        ffmpeg = find_ffmpeg()
        blur_cli = find_blur_cli()
        gpu_info = probe_gpu_encoder(ffmpeg) if settings.get("gpu_encode", True) else {"encoder": None, "label": "CPU libx264"}
        gpu_enc = gpu_info["encoder"]
        output_dir = settings.get("output_dir") or os.path.join(os.path.expanduser("~"), "Videos", "CS2 Clips")
        os.makedirs(output_dir, exist_ok=True)

        if not main_csgo_dir:
            with self.lock:
                self.state["running"] = False
                self.state["error"] = "CS2 installation folder could not be found."
            return

        if is_process_running("cs2.exe") and allow_close_cs2:
            self._log("Closing running CS2 instance...")
            close_cs2()

        work_dir = tempfile.mkdtemp(prefix="cs2clipper_batch_")
        raw_cache: dict[str, tuple[str, tuple[int, int]]] = {}
        skipped_betas: set[str] = set()

        try:
            with DisplayKeepAwake("CS2 Clipper Batch Render") as keep_awake:
                self._log(f"Encoder: {gpu_info['label']} | blur-cli: {'ready' if blur_cli else 'not installed (FFmpeg mode)'}")
                for idx, job in enumerate(jobs):
                    if self.cancel_event.is_set():
                        with self.lock:
                            self.state["jobs"][idx]["status"] = "cancelled"
                        continue

                    hl = job["highlight"]
                    vid = job["variant"]
                    req_beta = job.get("required_beta")
                    target_csgo_dir = job.get("archived_csgo_dir") or main_csgo_dir

                    # Guided build switch check (only for jobs needing a Steam Beta change, not archived folders or post-FX reuse)
                    raw_key = hl["id"]
                    needs_cs2_launch = not (vid in POSTFX_REUSE_VARIANTS and raw_key in raw_cache)
                    if needs_cs2_launch and req_beta is not None and not job.get("archived_csgo_dir"):
                        if req_beta in skipped_betas:
                            with self.lock:
                                self.state["jobs"][idx]["status"] = "cancelled"
                                self.state["jobs"][idx]["error"] = f"Skipped build {req_beta or 'None (Live)'}"
                            continue
                        cur_st = read_steam_app_state(main_csgo_dir, steam_path)
                        cur_ok = (
                            not cur_st.get("updating")
                            and (
                                (req_beta == "" and cur_st.get("beta_key") == "" and is_protocol_compatible(hl.get("demo_protocol"), cur_st.get("protocol"), branches))
                                or (req_beta != "" and (cur_st.get("beta_key", "").lower() == req_beta.lower() or is_protocol_compatible(hl.get("demo_protocol"), cur_st.get("protocol"), branches)))
                            )
                        )
                        if not cur_ok:
                            waiting_cnt = sum(1 for j in jobs[idx:] if j.get("required_beta") == req_beta and not j.get("archived_csgo_dir"))
                            ok = self._wait_for_steam_beta(
                                req_beta, hl.get("demo_protocol"), main_csgo_dir, steam_path, branches, waiting_cnt, is_restore_step=False
                            )
                            if not ok:
                                if not self.cancel_event.is_set():
                                    skipped_betas.add(req_beta)
                                    self._log(f"Skipped clip(s) requiring build {req_beta or 'None (Live)'}.")
                                with self.lock:
                                    self.state["jobs"][idx]["status"] = "cancelled"
                                    self.state["jobs"][idx]["error"] = f"Skipped build {req_beta or 'None (Live)'}"
                                continue

                    t_job0 = time.time()
                    cfg = _apply_variant_overrides(settings, vid)
                    out_path = os.path.join(output_dir, job["filename"])

                    if os.path.exists(out_path):
                        base, ext = os.path.splitext(out_path)
                        stamp = time.strftime("%H%M%S")
                        out_path = f"{base}_{stamp}{ext}"

                    with self.lock:
                        self.state["current_index"] = idx + 1
                        self.state["current_label"] = job["label"]
                        self.state["jobs"][idx]["status"] = "running"

                    try:
                        use_blur_job = bool(cfg.get("blur", True)) and bool(blur_cli)
                        if vid in POSTFX_REUSE_VARIANTS and raw_key in raw_cache:
                            trimmed_mp4, cap_res = raw_cache[raw_key]
                            self._log(f"Reusing captured raw master for {job['label']} (no extra CS2 launch)...")
                            src_for_post = (
                                _stitch_tight_segments(trimmed_mp4, hl, ffmpeg, work_dir, self._log)
                                if vid == "tight"
                                else trimmed_mp4
                            )
                            _postprocess_trimmed(
                                src_for_post, out_path, cap_res, cfg, ffmpeg, blur_cli, gpu_enc,
                                work_dir, self.cancel_event, self._log,
                            )
                        else:
                            has_postfx_later = any(
                                j["highlight"]["id"] == raw_key and j["variant"] in POSTFX_REUSE_VARIANTS
                                for j in jobs[idx + 1:]
                            )
                            has_slowmo_later = any(
                                j["highlight"]["id"] == raw_key and j["variant"] == "slowmo"
                                for j in jobs[idx + 1:]
                            )
                            if (vid == "slowmo" or has_slowmo_later) and int(cfg.get("fps", 120)) < 120:
                                cfg["fps"] = 120
                            if job.get("archived_csgo_dir"):
                                self._log(f"Using archived CS2 build: {target_csgo_dir}")

                            can_single_pass = (not use_blur_job) and (not has_postfx_later) and (vid != "tight")
                            if can_single_pass:
                                _capture_cs2_raw(
                                    hl, cfg, target_csgo_dir, user_cfg_dir, ffmpeg, work_dir,
                                    keep_awake, self.cancel_event, self._log,
                                    direct_final_out=out_path, gpu_enc=gpu_enc,
                                )
                            else:
                                trimmed_mp4, cap_res = _capture_cs2_raw(
                                    hl, cfg, target_csgo_dir, user_cfg_dir, ffmpeg, work_dir,
                                    keep_awake, self.cancel_event, self._log,
                                )
                                if vid in ("live", "fragmovie") or raw_key not in raw_cache:
                                    raw_cache[raw_key] = (trimmed_mp4, cap_res)
                                src_for_post = (
                                    _stitch_tight_segments(trimmed_mp4, hl, ffmpeg, work_dir, self._log)
                                    if vid == "tight"
                                    else trimmed_mp4
                                )
                                _postprocess_trimmed(
                                    src_for_post, out_path, cap_res, cfg, ffmpeg, blur_cli, gpu_enc,
                                    work_dir, self.cancel_event, self._log,
                                )
                        elapsed = round(time.time() - t_job0, 1)
                        self._log(f"Finished {job['label']} in {elapsed:.1f}s -> {os.path.basename(out_path)}")
                        with self.lock:
                            self.state["jobs"][idx]["status"] = "done"
                            self.state["jobs"][idx]["output_path"] = out_path
                            self.state["jobs"][idx]["elapsed_s"] = elapsed
                            self.state["completed_files"].append(out_path)
                    except RenderCancelled:
                        with self.lock:
                            self.state["jobs"][idx]["status"] = "cancelled"
                        self._log("Render cancelled; CS2 configs restored.")
                        break
                    except Exception as e:
                        elapsed = round(time.time() - t_job0, 1)
                        self._log(f"ERROR on {job['label']}: {e}")
                        with self.lock:
                            self.state["jobs"][idx]["status"] = "failed"
                            self.state["jobs"][idx]["error"] = str(e)
                            self.state["jobs"][idx]["elapsed_s"] = elapsed
                            self.state["failed_count"] = sum(1 for j in self.state["jobs"] if j["status"] == "failed")

                # If user switched Steam Beta away from initial_beta during this batch, guide them back cleanly!
                if not self.cancel_event.is_set():
                    cur_after = read_steam_app_state(main_csgo_dir, steam_path).get("beta_key", "")
                    if cur_after.lower() != initial_beta.lower():
                        self._wait_for_steam_beta(
                            initial_beta, None, main_csgo_dir, steam_path, branches, 0, is_restore_step=True
                        )
        finally:
            shutil.rmtree(work_dir, ignore_errors=True)
            done_n = 0
            fail_n = 0
            with self.lock:
                self.state["running"] = False
                self.state["waiting_for_build"] = None
                done_n = sum(1 for j in self.state["jobs"] if j["status"] == "done")
                fail_n = sum(1 for j in self.state["jobs"] if j["status"] == "failed")
                self.state["failed_count"] = fail_n
                if not self.cancel_event.is_set():
                    fail_txt = f" ({fail_n} failed)" if fail_n else ""
                    self.state["status_line"] = f"Complete — {done_n}/{len(jobs)} clip(s){fail_txt} saved to {output_dir}"
            if not self.cancel_event.is_set() and settings.get("notify_done", True) and len(jobs) > 0:
                summary = f"Finished {done_n}/{len(jobs)} clip(s)" + (f" ({fail_n} failed)" if fail_n else "")
                notify_windows("CS2 Clipper", summary)
