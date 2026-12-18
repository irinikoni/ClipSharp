# Third-Party Notices

CS2 Clipper is licensed under the MIT License (see `LICENSE`). Below are the third-party components bundled in this repository or optionally downloaded at runtime by the user.

## Bundled in Repository

### Snappy (`cs2clipper/bin/snappy.dll`)
- **Project:** Google Snappy (<https://github.com/google/snappy>)
- **License:** BSD-3-Clause
- **Usage:** Native 64-bit Windows library used via `ctypes` to accelerate Snappy packet decompression when parsing CS2 Source 2 `.dem` files. If absent, CS2 Clipper automatically falls back to its pure-Python Snappy implementation in `cs2clipper/demo_scanner.py`.

## Optional Runtime Downloads (Not Bundled in Repository)

When triggered explicitly by the user inside the **Setup** or **Install / Archive Builds** UI, CS2 Clipper downloads official releases over HTTPS with SHA-256 verification into `%LOCALAPPDATA%\CS2Clipper\deps\`:

### blur (`f0e/blur`)
- **Project:** <https://github.com/f0e/blur>
- **Usage:** Motion blur & frame interpolation (`blur-cli.exe`, VapourSynth/SVP, bundled FFmpeg).

### FFmpeg Essentials Build (`Gyan.dev`)
- **Project:** <https://www.gyan.dev/ffmpeg/builds/> / <https://ffmpeg.org/>
- **License:** GPL-3.0 (depending on build configuration)
- **Usage:** Lightweight FFmpeg-only video trimming, scaling, hardware encoding, and 2-pass Discord compression.

### DepotDownloader (`SteamRE/DepotDownloader`)
- **Project:** <https://github.com/SteamRE/DepotDownloader>
- **License:** GPL-2.0
- **Usage:** Optional unattended downloader for archiving legacy CS2 Steam Beta checkpoint builds. Never invoked unless explicitly selected by the user.
