# Changelog

All notable changes to **CS2 Clipper** are documented in this file.

## [2.1.0] - 2026-12-19

### Added
- **Selective Steam Demo Sync (`Sync Steam`):** Sign in once via official Steam Mobile App QR code (rendered 100% locally offline via pure-Python ISO/IEC 18004 QR encoder — no password, no Steam API key, Windows DPAPI-encrypted session with one-click Sign Out), browse your recent **Premier**, **Competitive**, and **Wingman** scoreboards (`W/L/T`, score, your `K-A-D`, KD, MVPs, HS%, and lobby players), use **`Select Good Games`** / **`Select Wins`** / **`Good only`** / player search filters to skip rough games, and download + auto-extract only the demos you want straight into `replays/` (preserving original match timestamps & auto-scanning on finish).

### Fixed
- **Thumbnail Disconnect Handling:** Silently ignore client socket resets (`ConnectionResetError` / `BrokenPipeError`) while streaming cached clip thumbnails.

## [2.0.0] - 2026-12-18

Lightweight architecture merge combining the best ideas from community C#/.NET rewrites directly into the ~8 MB single-file portable build:

### Added
- **Smart Action-Based Dynamic Lead/Tail (`smart_trim`):** Demo parser now tracks compact per-round action ticks (`weapon_fire`, `player_hurt`, `player_blind`, utility, bomb plant/defuse) so quiet angle holds trim tightly while active skirmishes keep full context (`demo_cache_v5.json`).
- **Dead-Gap Auto-Cut (`Tight` Variant):** Highlights with quiet stretches (`>18s` configurable) between kills automatically suggest **`Tight`**, stitching active kill clusters cleanly from the captured raw master without relaunching CS2.
- **Smart `2K+ (Clutches/Special)` Filter:** Surfaces `1v2+` clutches and special smoke/wallbang/blind/noscope/fast-2HS `2K`s without flooding the list with normal `2K` rounds.
- **Exports Tab Upgrades:**
  - Auto-generated cached JPEG thumbnails (`GET /api/thumb`) in the clip list.
  - Inline lossless **Quick Trim** (`ffmpeg -c copy` In/Out cuts in ~0.2s) right below the preview player.
  - Quick **Sibling Variant A/B Switcher** (`Live` / `Frag` / `Tight` / `0.5x` / `10 MB`) preserving playback timestamp.
- **Demos Tab Productivity:** Clickable green **`Rendered ✓`** badge jumping straight to already-exported clips, clutch tags (`_1v3`) in smart filenames, one-click **`Retry Failed`** in the render bar, and full-window **Drag & Drop** import for `.dem`, `.dem.gz`, `.dem.bz2`, and `.zip`.
- **Optional EBU R128 Audio Loudness Normalization (`loudnorm`):** Toggle in Settings to normalize clip volume to `-14 LUFS` for balanced Discord/YouTube playback.
- **Native Win32 Polish:** Single-instance relaunch focuses the existing window (`SetForegroundWindow`), rolling `%LOCALAPPDATA%\CS2Clipper\app.log` diagnostic log, and non-blocking Windows desktop notification on render completion.

### Fixed
- **2026 Steam Sharded `appinfo_*.vdf` Discovery:** `detect_cs2_beta_branches()` now scans both legacy `appcache\appinfo.vdf` and 2026 Steam sharded `appcache\appinfo\appinfo_*.vdf`.
- **Branch Date Bleed & Protocol Boundary Fixes:** Anchored `(DD-Mon-YYYY)` date regex forward-only so adjacent beta branches never inherit neighboring dates, tightened `is_protocol_compatible()` checkpoint boundaries, switched `engine2.dll` `start=` scan to 1 MB chunked streaming, and hardened `delete_archived_build()` against archive container/external folders.

## [1.1.0] - 2026-12-18

### Added
- **Native Windows Win32 Helpers (`win_native.py`):** Replaced `tkinter.filedialog` with pure `ctypes` COM `IFileOpenDialog` and `comdlg32.GetOpenFileNameW`, dropping the standalone EXE & ZIP under **8 MB** (fits inside free Discord 10 MB uploads).
- **Compressed Demo Auto-Extraction:** `+ .dem` now accepts `.dem.gz`, `.dem.bz2` (FACEIT), and `.zip` archives using Python stdlib (`gzip`/`bz2`/`zipfile`) with Source 2 header validation, and persists manually added demos across restarts.
- **One-Click Copy File & Delete Clip:** Exports tab now supports copying the rendered MP4 directly to the Windows clipboard (`CF_HDROP` — press `Ctrl+V` into Discord or Explorer) and deleting clips safely.
- **Per-Clip Lead / Tail Trim:** Expanded `Kills` timelines include inline Lead (s) and Tail (s) overrides that update ticks and estimated clip length live.
- **Searchable Player Picker:** Filterable combobox supporting 200+ players and Unicode aliases with keyboard navigation (`↑`/`↓`/`Enter`/`Esc`).
- **30 FPS Capture & Output Support:** Stable 30 FPS option for lower-spec PCs alongside 60/120/240 FPS capture.
- **Automated Multi-Build Archiver:** Guided Steam Snapshot and optional `SteamRE/DepotDownloader` (QR sign-in) modes with SHA-256 NTFS hardlink deduplication across sibling archived builds.
- **Legacy Beta Build Range Capture:** Automatic detection of older CS2 builds without `playdemo start=/end=` using VConsole `demo_goto` seeking + `disconnect` finalization.
- **Stretched 4:3/5:4 Aspect Enforcement:** Automatically enforces `setting.aspectratiomode "0"` (4:3 Normal) for stretched resolutions (`1280x1024`, `1280x960`, `1440x1080`, etc.).
- **Custom Multi-Res Icon & PE Version Info:** Embedded tactical crosshair `.ico` (also served at `/favicon.ico`) and Windows file metadata.
- **Single-Instance Guard & Startup Cleanup:** Prevents duplicate launches via `instance.json` + `/api/ping`, adds Brave & Vivaldi `--app` support, and cleans stale `%TEMP%\cs2clipper_*` and CS2 temp artifacts on startup.

### Changed
- **Demo Parser Overhaul (`demo_scanner.py`):** Full `CSVCMsg_CreateStringTable` + `CSVCMsg_UpdateStringTable` bit-stream parsing, time-indexed player slot history (BOT overwrite protection), fixed JSON cache int-key hydration for accurate teamkill filtering and T/CT 1vX clutch detection, and fast event-ID pre-filtering.
- **Encoding & Compression (`recorder.py`):**
  - Strict 2-pass `libx264` Discord 10 MB / 25 MB compression (async with live progress) with automatic 720p30 downscaling for long clips.
  - Peak bitrate caps on hardware encoders (`h264_amf` `vbr_peak`, `h264_nvenc`, `h264_qsv`, and `libx264`) to prevent 40–60 Mbps file bloat.
  - Stream-copied audio (`-c:a copy`) during preroll trim and single-pass FFmpeg trim+scale+encode when motion blur is off.
- **Safe Reset Defaults:** Preserves machine-specific paths (`output_dir`, `csgo_dir_override`, `extra_cs2_builds`, `builds_archive_dir`, `extra_demos`) when resetting settings.
- **Toolbar Persistence:** `Scan Limit` and `Min Kills` auto-save on change; skipped/unreadable demo counts are shown subtly with hover details.

### Security
- **Localhost API Hardening:** Per-launch random session token (`X-CS2C-Token`) + localhost `Origin` validation on all `POST` endpoints, directory-only validation on `/api/builds/open-folder`, strict path-traversal guards on clip actions, and RFC 9110 HTTP `Range` parsing.

## [1.0.0] - 2026-12-17

### Added
- Initial standalone Windows desktop release with CS2 demo scanning, multikill/clutch scoring, VConsole2 POV locking, `blur-cli` motion blur pipeline, Guided Steam Beta switching, and crash-safe CS2 config backup/restore.
