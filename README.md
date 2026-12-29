<div align="center">
  <img src="docs/icon.png" alt="ClipSharp" width="64" height="64" />
  <h1>ClipSharp</h1>
  <p><strong>Native Windows app for CS2 demo scanning, highlight triage, and POV clip rendering.</strong></p>
  <p>
    <img src="https://img.shields.io/badge/platform-Windows%20x64-1f2937?style=flat-square&labelColor=0b0e14" alt="Platform" />
    <img src="https://img.shields.io/badge/build-Native%20AOT-f59e0b?style=flat-square&labelColor=0b0e14" alt="Build" />
    <img src="https://img.shields.io/badge/exe-25.4%20MB-10b981?style=flat-square&labelColor=0b0e14" alt="EXE Size" />
    <img src="https://img.shields.io/badge/runtime-none-10b981?style=flat-square&labelColor=0b0e14" alt="Runtime" />
    <img src="https://img.shields.io/badge/tests-360%20passing-38bdf8?style=flat-square&labelColor=0b0e14" alt="Tests" />
    <img src="https://img.shields.io/badge/license-MIT-94a3b8?style=flat-square&labelColor=0b0e14" alt="License" />
  </p>
  <p>
    <img src="https://img.shields.io/badge/game-CS2-f59e0b?style=flat-square&labelColor=0b0e14&logo=counterstrike&logoColor=white" alt="game: CS2" />
    <img src="https://img.shields.io/badge/video-FFmpeg-10b981?style=flat-square&labelColor=0b0e14&logo=ffmpeg&logoColor=white" alt="video: FFmpeg" />
    <img src="https://img.shields.io/badge/GPU-NVENC%20%7C%20AMF%20%7C%20QSV-10b981?style=flat-square&labelColor=0b0e14&logo=nvidia&logoColor=white" alt="GPU: NVENC | AMF | QSV" />
    <img src="https://img.shields.io/badge/share-Discord-38bdf8?style=flat-square&labelColor=0b0e14&logo=discord&logoColor=white" alt="share: Discord" />
    <img src="https://img.shields.io/badge/sign--in-Steam%20QR-38bdf8?style=flat-square&labelColor=0b0e14&logo=steam&logoColor=white" alt="sign-in: Steam QR" />
    <img src="https://img.shields.io/badge/telemetry-none-94a3b8?style=flat-square&labelColor=0b0e14" alt="telemetry: none" />
  </p>
</div>

<p align="center">
  Part of the <a href="https://github.com/irinikoni/csharp-suite"><strong>CS# Suite</strong></a> alongside <a href="https://github.com/irinikoni/CoachSharp"><strong>CoachSharp</strong></a>. No Python, Node, or .NET runtime required. One standalone Win64 executable with embedded WebView2, offline fonts, and 53 CS2 Panorama SVG icons.
</p>

<p align="center">
  <img src="docs/screenshots/app-demos.png" alt="ClipSharp Demos list with highlights, versions and the render bar" width="100%" />
</p>

<details open>
  <summary><strong>More screenshots (sample data)</strong></summary>
  <br />
  <p><strong>Settings</strong></p>
  <img src="docs/screenshots/app-settings.png" alt="Settings for Steam, video, motion blur, HUD, paths and Discord" width="100%" />
  <br /><br />
  <p><strong>Archive</strong></p>
  <img src="docs/screenshots/app-archive.png" alt="Archive tab with saved CS2 versions, duplicate files and the demo vault" width="100%" />
</details>


---

## Quick Start
1. Download **`ClipSharp.exe`** and **`SHA256SUMS.txt`** from the **Releases** page (or fork/build from source below).
   - Unsigned builds trigger Windows SmartScreen once: click **More info -> Run anyway**, or verify the SHA-256 checksum first (see [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)).
2. Open **`ClipSharp.exe`**. The first start walks you through three steps: finding CS2, installing the video tools with one click (no admin rights needed), and adding your matches. ClipSharp moves the replays you downloaded in CS2 into its archive folder, so CS2 can't delete them.
3. Press **Check for new matches**, or drop demo files on the window (`.dem`, `.dem.gz`, `.dem.bz2`, `.zip`). To have matches downloaded from Steam, sign in under **Settings, Matches**.
4. In **Demos**, tick the rounds you want. The row opens and shows the kills, the versions you can make (normal, X-ray, fragmovie, cinematic, slow motion) and lets you start or end the clip earlier or later. Then press **Render**.
5. In **Exports**, watch, trim, copy or delete a clip, make a 20 or 50 MB copy, or send it to Discord.

---

## Key Features
- **Fast Source 2 `.dem` parsing:** `DemoFile.Game.Cs` reads CS2 replays in under a second, tracks name changes and Unicode aliases, filters teamkills, checks `1vX` clutches, and tags smokes, wallbangs, blinds, noscopes, and air kills.
- **CS2 stays open between takes:** extra versions and re-renders reuse the running `cs2.exe`. Changing demo, resolution or graphics preset restarts it.
- **Steam Demo Sync & Value Gate:** Native WebSocket/GC client for QR sign-in and demo URL resolution (works with your own Web API key or the optional Cloudflare Worker proxy in `proxy/worker.js`). Keeps `3K+`, `1v2+` clutches, and high-score special `2K` rounds while preserving telemetry in SQLite before deleting discarded `.dem` files.
- **CS2 GSI & Discord Webhooks:** Local Game State Integration listener triggers match-end sync automatically when a game finishes, and finished clips can auto-post to a Discord webhook (`20/50/100 MB` limits).
- **Hardware auto-tuning & low RAM:** Boots with `HardwareAutoTuner` (parallel scan sizing + NVENC/AMF/QSV detection), trims working-set memory after scans and when hidden to tray (`K32EmptyWorkingSet`), and switches WebView2 to low-memory mode when unfocused or minimized.
- **Zero localhost HTTP server:** Serves UI assets (`app.clipsharp.local`), MP4 range streaming (`videos.clipsharp.local`), and thumbnails (`thumbs.clipsharp.local`) through WebView2 virtual hosts with strict IPC origin verification.

---

## Clip versions
Toggle any combination per highlight. **`Cine`**, **`0.5x`**, and **`Tight`** reuse the base capture without launching CS2 again.

| Version | What it does | Extra CS2 run? |
| --- | --- | --- |
| **Live** | Live-accurate HUD, natural colors, 49% equal motion blur | Yes (base) |
| **X-Ray** | Live HUD with spectator X-Ray outlines | Yes |
| **LowFlash** | 30% flash opacity + X-Ray for blind kills | Yes |
| **Frag** | Killfeed-only HUD, radar off, punchy color grade + 75% Gaussian blur | Yes |
| **Cine** | Live HUD with stronger saturation, contrast, and 75% Gaussian blur | No |
| **0.5x** | Half-speed slow motion from high-FPS raw capture | No |
| **Tight** | Cuts `>18s` quiet gaps between kills automatically | No |

---

## Older Demos & Multi-Build Archive
When Valve bumps the CS2 demo protocol, older `.dem` files need a matching Steam checkpoint build. ClipSharp checks each demo's protocol and picks the best available route automatically:

1. **Compatible active or archived build first:** Plays immediately if your live CS2 install or a verified snapshot folder matches the demo protocol.
2. **Download missing files** (**Download** next to the version): picks the closest saved version and, with the pinned `DepotDownloader 3.4.0` tool, downloads only what differs. Identical files are shared through **NTFS hardlinks** (never with your live Steam folder), each file is checked with SHA-1, and nothing downloads until you confirm.
3. **Use Steam instead:** no extra sign-in. ClipSharp walks you through Steam's `Properties -> Betas` switch and saves that version.

> If QR login is used for DepotDownloader, its refresh token lives in DepotDownloader's own Windows isolated storage, separate from ClipSharp's Steam login. ClipSharp stores only the account name, never the token.

---

## Safety & Privacy
- **100% local and offline by default:** No analytics, no telemetry, no crash uploads. The update checker in **Setup** only hits GitHub when you click **Check for updates**.
- **DPAPI-encrypted secrets:** Steam refresh token, Match Auth Code, optional Web API key, and Discord webhook URL are encrypted to the current Windows user.
- **Crash-safe CS2 config backups:** `cs2_video.txt` and temporary configs are backed up to `%LOCALAPPDATA%\ClipSharp\config_backup\` (preserving Read-Only flags) and restored after every render or on next launch after a crash.
- **Offline playback only:** Launches CS2 with `-insecure` strictly for local demo playback. Never patches game binaries and never kills an active match without asking.

---

## Building from Source
Requires **Windows 10/11 (x64)**, **.NET 10 SDK**, and **Visual Studio Build Tools (C++ Desktop workload)** for Native AOT:

```powershell
# Run all 360 unit and regression tests
dotnet test ClipSharp.sln --nologo -v minimal

# Run Debug build
dotnet run --project src/ClipSharp.App

# Publish standalone Native AOT binary (dist/ClipSharp/ClipSharp.exe)
dotnet publish src/ClipSharp.App/ClipSharp.App.csproj -c Release -r win-x64 -p:PublishAot=true --nologo -o dist/ClipSharp

# Verify checksum
Get-FileHash .\dist\ClipSharp\ClipSharp.exe -Algorithm SHA256
```

## Companion App
Coaching, 2D spray training, interactive maps, and the live round-end overlay live in [**CoachSharp**](https://github.com/irinikoni/CoachSharp). Both apps share the same SQLite database (`matches.db`) and demo archive so CoachSharp automatically pauses its own demo watcher whenever ClipSharp is running.

---

## License & Notices
- Licensed under the [MIT License](LICENSE).
- Forked from [`paigedjj/cs2-clipper`](https://github.com/paigedjj/cs2-clipper).
- See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for NuGet, font, and Valve CS2 Panorama icon attributions.
- See [ARCHITECTURE.md](ARCHITECTURE.md), [CHANGELOG.md](CHANGELOG.md), [CONTRIBUTING.md](CONTRIBUTING.md), and [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for technical and release details.
