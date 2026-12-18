"""Default preset, variant definitions, and persistent user settings for CS2 Clipper."""

import copy
import json
import os


def get_app_data_dir() -> str:
    base = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    path = os.path.join(base, "CS2Clipper")
    os.makedirs(path, exist_ok=True)
    return path


def get_default_output_dir() -> str:
    return os.path.join(os.path.expanduser("~"), "Videos", "CS2 Clips")


# Exact proven live-accurate fast-maxed default preset
DEFAULT_SETTINGS = {
    # Paths & scanning
    "csgo_dir_override": "",
    "extra_cs2_builds": [],          # Optional archived CS2 game/csgo folders for multi-era rendering
    "builds_archive_dir": "",        # Optional root folder for auto-archived CS2 builds (NTFS hardlink dedup)
    "extra_demos": [],               # Persisted manually added external .dem files (FACEIT / Downloads)
    "output_dir": get_default_output_dir(),
    "scan_limit": 20,
    "min_kills": 3,
    "lead_sec": 4.5,
    "tail_sec": 4.0,
    "smart_trim": True,              # Action-based dynamic lead/tail using gunfire/hurt/blind/util/bomb events
    "tight_gap_sec": 18.0,           # Dead-gap threshold (sec) between kills for Tight auto-cut variant

    # HUD, Radar & Live Accuracy
    "radar": "live",                 # live | off | spectator
    "hud": "alive-count",            # alive-count | full | killfeed-only | none
    "trueview": True,
    "show_trueview_badge": False,
    "xray": False,
    "flash_opacity": 1.0,
    "win_panel": True,
    "show_chat": True,
    "show_build_info": False,
    "overhead_mode": 2,              # 0=off, 1=pips, 2=pips+names, 3=+equip
    "real_names": True,
    "real_avatars": True,
    "match_crosshair": True,
    "show_loadout": True,
    "team_hud_color": False,
    "mute_music": False,

    # Graphics, Resolution & Performance
    "graphics_preset": "max-fast",   # max-fast (2x MSAA, High particles) | max-ultra (4x MSAA, Very High) | user (keep in-game)
    "render_res": "auto",            # auto | 1280x1024 | 1280x960 | 1440x1080 | 1920x1080 | 2560x1440
    "stretch": "1920x1080",          # 1920x1080 | 2560x1440 | none
    "fps": 120,                      # 60 | 120 | 240
    "bitrate": 0,                    # 0 = auto (45 Mbps >=120fps, 35 Mbps 60fps)

    # Motion Blur & Encoding
    "blur": True,
    "blur_amount": 0.49,
    "blur_output_fps": 60,
    "blur_interp_fps": 600,          # 600 (fast) | 1200 (ultra)
    "blur_block_size": 16,           # 16 (fast) | 8 (fine)
    "blur_interpolate": True,
    "blur_weighting": "equal",       # equal | gaussian
    "gpu_encode": True,
    "background_cs2": True,          # Keep CS2 borderless window behind open apps (no focus steal)
    "quality": 16,                   # CRF / QP base (14..23)
    "discord_mb": 0,                 # 0 = off, or 10 / 25
    "loudnorm": False,               # Optional EBU R128 audio loudness normalization (-14 LUFS)
    "notify_done": True,             # Windows desktop notification when batch render finishes
}

VARIANT_DEFINITIONS = {
    "live": {
        "id": "live",
        "name": "Live POV",
        "short": "Live POV",
        "description": "Your exact default live-accurate preset (round radar, alive count, full flash, smooth motion blur).",
        "needs_cs2": True,
        "suffix": "live",
    },
    "xray": {
        "id": "xray",
        "name": "X-Ray POV",
        "short": "X-Ray",
        "description": "Adds spectator X-Ray outlines — awesome for smoke kills and wallbangs (renders fast at 60->600->60 FPS).",
        "needs_cs2": True,
        "suffix": "xray",
    },
    "lowflash_xray": {
        "id": "lowflash_xray",
        "name": "Low-Flash + X-Ray",
        "short": "Low-Flash",
        "description": "Reduces flashbang opacity to 30% + X-Ray so viewers can actually see blind kills connect.",
        "needs_cs2": True,
        "suffix": "lowflash_xray",
    },
    "fragmovie": {
        "id": "fragmovie",
        "name": "Clean Fragmovie",
        "short": "Fragmovie",
        "description": "Killfeed-only HUD, no radar, vibrant color grade, and lush 75% Gaussian motion blur.",
        "needs_cs2": True,
        "suffix": "fragmovie",
    },
    "cinematic": {
        "id": "cinematic",
        "name": "Cinematic Grade",
        "short": "Cinematic",
        "description": "Vibrant color pop + 75% Gaussian blur generated instantly from the Live POV raw capture (no extra CS2 run).",
        "needs_cs2": False,
        "suffix": "cinematic",
    },
    "slowmo": {
        "id": "slowmo",
        "name": "0.5x Slow-Mo",
        "short": "0.5x Slow-Mo",
        "description": "Buttery half-speed 60 FPS slow-mo generated instantly from the raw capture (best for rapid multikills).",
        "needs_cs2": False,
        "suffix": "slowmo",
    },
    "tight": {
        "id": "tight",
        "name": "Tight Cut",
        "short": "Tight",
        "description": "Automatically cuts >18s quiet gaps between kills into a punchy highlight (reuses raw capture, no extra CS2 run).",
        "needs_cs2": False,
        "suffix": "tight",
    },
}


def settings_path() -> str:
    return os.path.join(get_app_data_dir(), "settings.json")


def load_settings() -> dict:
    cfg = copy.deepcopy(DEFAULT_SETTINGS)
    p = settings_path()
    if os.path.isfile(p):
        try:
            with open(p, "r", encoding="utf-8") as f:
                saved = json.load(f)
            if isinstance(saved, dict):
                for k, v in saved.items():
                    if k in cfg:
                        cfg[k] = v
        except Exception:
            pass
    return cfg


def save_settings(new_settings: dict) -> dict:
    cfg = load_settings()
    for k, v in new_settings.items():
        if k in DEFAULT_SETTINGS:
            cfg[k] = v
    # Clamp numeric fields safely (scan_limit == 0 means scan ALL available demos)
    raw_lim = int(cfg["scan_limit"])
    cfg["scan_limit"] = 0 if raw_lim <= 0 else max(1, min(500, raw_lim))
    cfg["min_kills"] = max(1, min(5, int(cfg["min_kills"])))
    cfg["lead_sec"] = max(1.0, min(20.0, float(cfg["lead_sec"])))
    cfg["tail_sec"] = max(1.0, min(15.0, float(cfg["tail_sec"])))
    cfg["tight_gap_sec"] = max(6.0, min(45.0, float(cfg.get("tight_gap_sec", 18.0))))
    cfg["smart_trim"] = bool(cfg.get("smart_trim", True))
    cfg["loudnorm"] = bool(cfg.get("loudnorm", False))
    cfg["notify_done"] = bool(cfg.get("notify_done", True))
    cfg["flash_opacity"] = max(0.0, min(1.0, float(cfg["flash_opacity"])))
    cfg["overhead_mode"] = max(0, min(3, int(cfg["overhead_mode"])))
    cfg["fps"] = int(cfg["fps"]) if int(cfg["fps"]) in (30, 60, 120, 240) else 120
    cfg["blur_amount"] = max(0.0, min(1.5, float(cfg["blur_amount"])))
    cfg["blur_output_fps"] = int(cfg["blur_output_fps"]) if int(cfg["blur_output_fps"]) in (30, 60) else 60
    cfg["blur_interp_fps"] = int(cfg["blur_interp_fps"]) if int(cfg["blur_interp_fps"]) in (480, 600, 1200) else 600
    cfg["blur_block_size"] = int(cfg["blur_block_size"]) if int(cfg["blur_block_size"]) in (8, 16, 32) else 16
    cfg["quality"] = max(12, min(28, int(cfg["quality"])))
    cfg["discord_mb"] = max(0, min(100, int(cfg["discord_mb"])))

    with open(settings_path(), "w", encoding="utf-8") as f:
        json.dump(cfg, f, indent=2)
    return cfg


_PRESERVE_ON_RESET_KEYS = (
    "csgo_dir_override",
    "extra_cs2_builds",
    "builds_archive_dir",
    "extra_demos",
    "output_dir",
)


def reset_settings(preserve_paths: bool = True) -> dict:
    """Reset render/HUD/blur preset to defaults while preserving machine-specific paths & archived builds."""
    prev = load_settings() if preserve_paths else {}
    cfg = copy.deepcopy(DEFAULT_SETTINGS)
    if preserve_paths:
        for k in _PRESERVE_ON_RESET_KEYS:
            if k in prev:
                cfg[k] = prev[k]
    with open(settings_path(), "w", encoding="utf-8") as f:
        json.dump(cfg, f, indent=2)
    return cfg
