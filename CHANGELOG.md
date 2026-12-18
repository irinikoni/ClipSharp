# Changelog

All notable changes to **CS2 Clipper** are documented in this file.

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
