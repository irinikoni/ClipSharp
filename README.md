<div align="center">

<img src="docs/icon.png" alt="CS2 Clipper" width="64" height="64" />

# CS2 Clipper

**Lightweight Windows desktop app for scanning Counter-Strike 2 demos and rendering smooth, Discord-ready POV highlight clips.**

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20x64-181a1f?style=flat-square&labelColor=2c313c)
![Size](https://img.shields.io/badge/portable%20EXE-~8%20MB-d98a2b?style=flat-square&labelColor=2c313c)
![Runtime](https://img.shields.io/badge/runtime-Python%203.11%2B%20stdlib%20(zero%20pip%20deps)-181a1f?style=flat-square&labelColor=2c313c)
![License](https://img.shields.io/badge/license-MIT-4ea864?style=flat-square&labelColor=2c313c)

</div>

<p align="center">
  <img src="docs/screenshots/demos.png" alt="CS2 Clipper Demos view showing scanned highlights, variants, and per-clip trim" width="100%" />
</p>

---

## Quick Start

1. Download **`CS2Clipper-Win64.zip`** (or standalone **`CS2Clipper.exe`**) from the **Releases** page on the right sidebar.
   - Fits directly under Discord's free 10 MB upload cap (~7.8 MB ZIP) with no Python installation required.
   - Because the EXE is unsigned, Windows SmartScreen may prompt once: click **More info → Run anyway** (or verify `SHA256SUMS.txt` / build from source below).
2. Double-click **`CS2Clipper.exe`**. On a fresh PC, the **Setup** modal opens automatically to install recording tools over HTTPS with SHA-256 verification:
   - **Recommended — `blur + FFmpeg + VC++`:** Installs [`f0e/blur`](https://github.com/f0e/blur/releases) (`blur-cli`, portable VapourSynth/SVP, FFmpeg, and VC++ Redistributable; triggers one Windows UAC prompt).
   - **Lightweight — `FFmpeg only`:** No admin rights required; crisp 60/30 FPS clips without motion blur.
3. Click **Sync Steam** to sign in via Steam Mobile App QR, review your recent Premier / Competitive / Wingman scoreboards, and download only the matches you played well in — or click **Scan Demos** / **`+ .dem`** / **drag & drop** Valve, FACEIT, or ESEA demos (`.dem`, `.dem.gz`, `.dem.bz2`, and `.zip` auto-extract automatically).
4. Pick any player with the searchable **Player** dropdown, optionally switch **Min** to `2K+ (Clutches/Special)`, check the rounds you want, toggle extra **Variants** (including **`Tight`** dead-gap auto-cut) or tweak per-clip **Lead / Tail** trim under **Kills**, and click **Render Selected**.
5. Preview clips in **Exports** (with thumbnails, sibling variant A/B switching, and lossless **Quick Trim**), hit **Discord 10 MB** / **25 MB** for strict 2-pass compression, and click **Copy File** to paste the MP4 straight into Discord (`Ctrl+V`).

---

## Key Features

- **Selective Steam Demo Sync:** Read-only Steam Mobile QR sign-in (rendered 100% locally offline, zero passwords/API keys, DPAPI-encrypted session with one-click Sign Out) lets you browse your recent Premier, Competitive, and Wingman scoreboards (`W/L`, `K-A-D`, KD, MVPs, HS%, lobby players), filter or click **Select Good Games**, and download + auto-extract only the matches worth clipping directly into `replays/`.
- **Fast Source 2 `.dem` Parser:** Multi-core Snappy parser tracking full `userinfo` string tables (`CreateStringTable` + `UpdateStringTable` bit-streams), name changes, Unicode/stylized aliases, teamkill exclusion, accurate T/CT `1vX` clutch verification, and compact per-round action ticks (`weapon_fire`, `player_hurt`, `player_blind`, utility, bomb) across Valve MM, Premier, FACEIT, and ESEA demos.
- **Smart Action-Based Trim & Dead-Gap Auto-Cut (`Tight`):** Automatically tightens quiet angle holds while preserving active skirmish context, and stitches active segments cleanly across `>18s` dead gaps in spread-out Aces without relaunching CS2.
- **Live-Accurate Default Preset:** `120 FPS` capture → `600 FPS` SVP → `60 FPS` (`49%` equal motion blur), maxed fast visuals (2× MSAA, High particles), live rotating radar, alive-count top bar, TrueView ON, demo crosshair, optional EBU R128 loudness normalization, and automatic GPU encoding (**NVIDIA NVENC**, **AMD AMF**, or **Intel QuickSync**, with CPU `libx264` fallback).
- **30 FPS Lightweight Mode:** Optional 30 FPS capture & output for lower-spec PCs or smaller files, plus peak-bitrate-capped GPU encoding to prevent 40–60 Mbps clip bloat.
- **Exports & Discord Workflow:** Auto-cached JPEG thumbnails, sibling variant A/B switcher, inline lossless **Quick Trim** (`ffmpeg -c copy`), strict async 2-pass `libx264` Discord 10 MB / 25 MB compression (with automatic 720p30 downscaling for long clips), one-click **Copy File** (`CF_HDROP`), **`Rendered ✓`** badges, and one-click **Retry Failed**.
- **Zero-Bloat Architecture:** Uses pure `ctypes` native Windows dialogs & notifications (no Tcl/Tk), zero runtime third-party Python packages, and vanilla HTML/CSS/JS inside an Edge/Chrome/Brave/Vivaldi `--app` window (**~8 MB** single-file EXE).

---

## Clip Variants

Each selected highlight can export any combination of variants. **`Cine`**, **`0.5x`**, and **`Tight`** reuse the captured raw master automatically without launching CS2 a second time.

| Variant | Description | Extra CS2 Launch? |
|---|---|---|
| **Live** | Live-accurate default HUD, natural colors, 49% equal motion blur | Yes (base capture) |
| **X-Ray** | Live HUD with spectator X-Ray outlines (ideal for smoke & wallbang kills) | Yes |
| **LowFlash** | 30% flashbang opacity + X-Ray so blind kills stay visible | Yes |
| **Frag** | Killfeed-only HUD, radar off, vibrant color grade + 75% Gaussian blur | Yes |
| **Cine** | Same HUD as Live with +18% saturation, +6% contrast & 75% Gaussian blur | No (reuses master) |
| **0.5x** | Half-speed smooth slow-motion rendered from the high-FPS raw capture | No (reuses master) |
| **Tight** | Automatically cuts `>18s` quiet gaps between kills into a punchy highlight | No (reuses master) |

---

## Older Demos & Multi-Build Archiving

Valve engine updates periodically change the CS2 demo protocol, requiring a matching Steam Beta checkpoint build to play older demos. CS2 Clipper automatically detects each demo's required build (including legacy builds without `playdemo start=/end=`) and supports two workflows:

1. **Guided Steam Beta Switching (Zero Extra Disk Space):** Groups selected clips by CS2 build, warns before starting, watches Steam while you change `Properties → Betas`, resumes rendering automatically, and reminds you to switch back to `None (Live)` before playing matchmaking.
2. **Multi-Build Archiver (`Settings → Install / Archive Builds`):** Keeps multiple CS2 checkpoint builds side-by-side so old demos render immediately without switching Steam Betas. On NTFS drives, identical VPK files (≥ 1 MB) across sibling archived builds are SHA-256 verified and **hardlinked automatically** (reducing extra builds from ~66 GB down to ~4–12 GB each; never hardlinks to your live Steam CS2 folder). Supports both **Guided Steam Snapshots** (no login) and optional **`SteamRE/DepotDownloader`** unattended downloads with 1× Steam Mobile QR sign-in.

<details>
<summary><strong>More Screenshots (Settings &amp; Multi-Build Archiver)</strong></summary>

<br />

**Settings**
![CS2 Clipper Settings](docs/screenshots/settings.png)

**Multi-Build Archiver**
![CS2 Clipper Multi-Build Archiver](docs/screenshots/archiver.png)

</details>

---

## Cross-PC Config Safety & Security

- **Crash-safe CS2 config restoration:** `cs2_video.txt` and temporary configs are backed up to `%LOCALAPPDATA%\CS2Clipper\config_backup\` (preserving Read-Only flags) and restored automatically even after a crash or power loss.
- **Stretched resolution enforcement:** Automatically sets `"setting.aspectratiomode" "0"` (4:3 Normal) for stretched resolutions (`1280×1024`, `1280×960`, `1440×1080`, etc.) and restores your original video config afterwards.
- **Offline & VAC-safe playback:** Launches CS2 strictly with `-insecure` for local demo playback only; never modifies game binaries or Steam internal files, and never kills a running CS2 match without asking.
- **Display-sleep & alt-tab safe:** Keeps Windows display awake via `PowerCreateRequest` (preventing HDMI/DP audio-reset crashes) and sets `snd_mute_losefocus 0` / `engine_no_focus_sleep 0` so CS2 can render cleanly behind open windows.
- **Hardened localhost server:** Binds strictly to `127.0.0.1` on an ephemeral port and enforces a per-launch random session token (`X-CS2C-Token`) + localhost `Origin` validation on all `POST` endpoints.

---

## Running & Building from Source

Requires **Windows 10/11 (x64)** and **Python 3.11+**. Runtime has **zero third-party pip dependencies**:

```powershell
# Run directly from source
python main.py

# Run automated unit & security tests
python -m unittest discover -s tests -v

# Build standalone portable EXE + Win64 ZIP + SHA256SUMS.txt
pip install -r requirements-dev.txt
python build_exe.py
```

Pushing a version tag (`git tag v2.1.0 && git push --tags`) triggers [`.github/workflows/release.yml`](.github/workflows/release.yml) on `windows-latest` to test, build, hash, and publish a GitHub Release automatically.

---

## License & Notices

- Licensed under the [MIT License](LICENSE).
- See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for attributions (`snappy.dll`, `f0e/blur`, `FFmpeg`, `SteamRE/DepotDownloader`), [CHANGELOG.md](CHANGELOG.md) for version history, and [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines.
