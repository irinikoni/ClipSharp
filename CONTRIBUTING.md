# Contributing to CS2 Clipper

Thanks for your interest in contributing! CS2 Clipper is intentionally kept **lightweight, zero-dependency at runtime, and single-file portable** on Windows.

## Development Setup

Requirements:
- Windows 10 or 11 (64-bit)
- Python 3.11+ (tested on Python 3.13)
- Steam + Counter-Strike 2 (only required for live CS2 capture tests; unit tests run without CS2)

Run directly from source (no `pip install` required):

```powershell
python main.py
```

Or run headless on a fixed port for API debugging:

```powershell
python main.py --no-browser --port 8765
```

## Running Tests

```powershell
python -m unittest discover -s tests -v
```

## Building the Standalone EXE

Install the optional build tools and run `build_exe.py`:

```powershell
pip install -r requirements-dev.txt
python build_exe.py
```

Outputs:
- `dist\CS2Clipper.exe`
- `dist\CS2Clipper-Win64.zip`
- `dist\SHA256SUMS.txt`

## Project Layout

| Path | Role |
|---|---|
| `main.py` | CLI entry point (`--port`, `--no-browser`, multiprocessing freeze support) |
| `cs2clipper/app.py` | Single-instance guard, browser `--app` launcher, graceful shutdown loop |
| `cs2clipper/server.py` | Localhost HTTP API, session-token CSRF guard, RFC Range streaming |
| `cs2clipper/demo_scanner.py` | Source 2 `.dem` parser, string-table roster tracker, clutch/multikill scorer |
| `cs2clipper/recorder.py` | VConsole2 POV locking, CS2 capture, `blur-cli`/FFmpeg encoding, 2-pass Discord copy |
| `cs2clipper/cs2_env.py` | Steam/CS2 auto-detection, `SafeConfigGuard`, beta branch resolver, GPU probe |
| `cs2clipper/build_archiver.py` | Guided Steam snapshot & `DepotDownloader` archiver with NTFS hardlink dedup |
| `cs2clipper/dependencies.py` | HTTPS + SHA-256 verified dependency installer (`blur-cli`, FFmpeg, DepotDownloader) |
| `cs2clipper/win_native.py` | Pure `ctypes` Win32 file/folder dialogs, `CF_HDROP` clipboard, archive extractor |
| `cs2clipper/presets.py` | Default settings and persistent `%LOCALAPPDATA%\CS2Clipper\settings.json` store |
| `cs2clipper/web/` | Vanilla HTML/CSS/JS frontend (zero frameworks or build steps) |

## Design Guidelines

1. **Zero runtime third-party Python packages:** Stick to Python's standard library + `ctypes` Win32 APIs so the frozen executable stays under 10 MB.
2. **Never corrupt user CS2 configs:** Any change to `cs2_video.txt` or `cfg/` must go through `SafeConfigGuard` and be restorable even after a hard crash.
3. **Keep the UI flat and fast:** Vanilla HTML/CSS/JS with no bundlers, CDNs, or external fonts.
