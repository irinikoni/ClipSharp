<p align="center">
  <img src="docs/icon.png" alt="CS2 Clipper" width="64" height="64" />
</p>

<h1 align="center">CS2 Clipper</h1>
<p align="center"><strong>Native Windows desktop app for scanning Counter-Strike 2 demos, rendering smooth POV clips, and reviewing offline coaching stats.</strong></p>

<p align="center">
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-1f2937?style=flat-square&labelColor=0b0e14" alt="Platform" />
  <img src="https://img.shields.io/badge/build-Native%20AOT%20Win64-f59e0b?style=flat-square&labelColor=0b0e14" alt="Build" />
  <img src="https://img.shields.io/badge/exe-~24.5%20MB%20%2F%20~10.9%20MB%20zip-10b981?style=flat-square&labelColor=0b0e14" alt="Size" />
  <img src="https://img.shields.io/badge/runtime-none%20required-10b981?style=flat-square&labelColor=0b0e14" alt="Runtime" />
  <img src="https://img.shields.io/badge/tests-225%20passing-38bdf8?style=flat-square&labelColor=0b0e14" alt="Tests" />
  <img src="https://img.shields.io/badge/license-MIT-94a3b8?style=flat-square&labelColor=0b0e14" alt="License" />
</p>

No Python, no Node, no `.NET` runtime needed on your PC. Everything runs inside one standalone Win64 executable backed by embedded Microsoft Edge WebView2, bundled offline fonts (`Barlow`, `Barlow Condensed`, `JetBrains Mono`), and 53 official CS2 Panorama SVG weapon/equipment icons.

<p align="center">
  <img src="docs/screenshots/demos.png" alt="CS2 Clipper Demos view with official CS2 weapon icons, highlight badges, and protocol tags" width="100%" />
</p>

<details>
  <summary><strong>More screenshots (Coach, Spray Pattern &amp; Settings)</strong></summary>
  <p><strong>Coach</strong></p>
  <img src="docs/screenshots/coach.png" alt="CS2 Clipper Coach view with 6 pillars, Focus Drills, dot-plot trends, and weapon stats" width="100%" />
  <p><strong>Spray Pattern</strong></p>
  <img src="docs/screenshots/spray.png" alt="CS2 Clipper Spray Pattern visualizer comparing actual pull-down path against ideal CS2 pattern" width="100%" />
  <p><strong>Settings</strong></p>
  <img src="docs/screenshots/settings.png" alt="CS2 Clipper Settings view" width="100%" />
</details>

---

## Quick Start
1. Download **`CS2Clipper-Win64.zip`** (or **`CS2Clipper.exe`**) from the **Releases** page.
   - Fits in a ~10.9 MB ZIP with zero sidecar installers.
   - Unsigned builds trigger Windows SmartScreen once: click **More info -> Run anyway**, or verify `SHA256SUMS.txt` (see [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)).
2. Open **`CS2Clipper.exe`**. First launch opens the **Setup** modal to install recording tools over HTTPS into `%LOCALAPPDATA%\CS2Clipper\deps` (no admin needed for FFmpeg):
   - **`blur + FFmpeg` (recommended):** Installs [`f0e/blur`](https://github.com/f0e/blur/releases) (`blur-cli`, portable VapourSynth/SVP, FFmpeg, and VC++ Redistributable).
   - **`FFmpeg only`:** Lightweight 60/30 FPS output without motion blur.
3. Click **Scan** for local demos, drag and drop `.dem` files (`.dem`, `.dem.gz`, `.dem.bz2`, and `.zip` auto-extract), or hit **Sync** to pull recent matchmaking matches via Steam QR sign-in.
4. Pick highlights in **Demos**, hover any row to toggle **Variants** (`Live`, `X-Ray`, `LowFlash`, `Frag`, `Cine`, `0.5x`), pick an export preset (`Local only`, `+ Discord 20 MB`, `+ Discord 50 MB`) in the bottom bar, and click **Render**.
5. Review finished clips in **Exports** with the centered theater player, draggable timeline scrubber, sibling A/B switching, **Copy** (`CF_HDROP` for pasting straight into Discord), **20 MB / 50 MB** compression, or **Discord** webhook upload.

---

## Key Features
- **Fast Source 2 `.dem` parsing:** `DemoFile.Game.Cs` reads CS2 replays in under a second, tracks name changes and Unicode aliases, filters teamkills, checks `1vX` clutches, and tags smokes, wallbangs, blinds, noscopes, and air kills.
- **Persistent render sessions:** Keep CS2 open at the main menu between takes so extra variants and re-renders reuse the running `cs2.exe` process instead of relaunching every time. Changing demos, resolution, or graphics preset recycles the session cleanly.
- **Offline Coach & Spray Lab:** Single-pass stats saved to SQLite (`player_match_stats`), even for low-value demos deleted right after scanning. Includes a date-range picker, 6 color-coded pillars (`Aim`, `Movement`, `Spray`, `Utility`, `Opening`, `Teamplay`), clickable metric definitions with exact formulas and recent match chips, Focus Drills linking straight to Steam Workshop maps (`Recoil Master`, `CSStats Training`, `Yprac Hub`, `Aim_Rush`), interactive dot-plot trends with X-axis scrubbing, and a **Spray Pattern** viewer comparing your `EyeAngles` pull-down path against measured CS2 `1.41.9.0` ideal patterns (**AK-47**, **M4A1-S**, **M4A4**).
- **Steam Demo Sync & Value Gate:** Native WebSocket/GC client for QR sign-in and demo URL resolution (works with your own Web API key or the optional Cloudflare Worker proxy in `proxy/worker.js`). Keeps `3K+`, `1v2+` clutches, and high-score special `2K` rounds while saving stats from discarded demos before deleting the `.dem`.
- **CS2 GSI & Discord Webhooks:** Local Game State Integration listener triggers match-end sync automatically when a game finishes, and finished clips can auto-post to a Discord webhook (`20/50/100 MB` limits).
- **Hardware auto-tuning & low RAM:** Boots with `HardwareAutoTuner` (parallel scan sizing + NVENC/AMF/QSV detection), trims working-set memory after scans and when hidden to tray (`K32EmptyWorkingSet`), and switches WebView2 to low-memory mode when unfocused or minimized. Closing via `X` exits cleanly; the 4th titlebar button hides headless to the tray.
- **Zero localhost HTTP server:** Serves UI assets (`app.cs2clipper.local`), MP4 range streaming (`videos.cs2clipper.local`), and thumbnails (`thumbs.cs2clipper.local`) through WebView2 virtual hosts with strict IPC origin verification and **56** source-generated JSON routes.

---

## Clip Variants
Toggle any combination per highlight. **`Cine`**, **`0.5x`**, and **`Tight`** reuse the base capture without launching CS2 again.

| Variant | What it does | Extra CS2 run? |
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
When Valve bumps the CS2 demo protocol, older `.dem` files need a matching Steam checkpoint build. CS2 Clipper checks each demo's protocol and picks the best available route automatically:

1. **Compatible active or archived build first:** Plays immediately if your live CS2 install or a verified snapshot folder matches the demo protocol.
2. **Automatic delta snapshot (`Auto Delta`):** Picks the closest compatible build, plans a SHA-1-verified delta using the optional pinned `DepotDownloader 3.4.0` tool, reuses identical files via **0-byte NTFS hardlinks** (never hardlinks to your live Steam folder), and waits for confirmation before downloading a single byte.
3. **Guided Steam snapshots:** No extra login needed. Guides you through Steam's `Properties -> Betas` switch and saves a verified local snapshot.

> If QR login is used for DepotDownloader, its refresh token lives in DepotDownloader's own Windows isolated storage, separate from CS2 Clipper's Steam login. CS2 Clipper stores only the account name, never the token.

---

## Safety & Privacy
- **100% local and offline by default:** No analytics, no telemetry, no crash uploads. The update checker in **Setup** only hits GitHub when you click **Check Updates**.
- **DPAPI-encrypted secrets:** Steam refresh token, Match Auth Code, optional Web API key, and Discord webhook URL are encrypted to the current Windows user.
- **Crash-safe CS2 config backups:** `cs2_video.txt` and temporary configs are backed up to `%LOCALAPPDATA%\CS2Clipper\config_backup\` (preserving Read-Only flags) and restored after every render or on next launch after a crash.
- **Offline playback only:** Launches CS2 with `-insecure` strictly for local demo playback. Never patches game binaries and never kills an active match without asking.

---

## Building from Source
Requires **Windows 10/11 (x64)**, **.NET 10 SDK**, and **Visual Studio Build Tools (C++ Desktop workload)** for Native AOT:

```powershell
# Run all 225 unit and regression tests (190 Core + 35 App)
dotnet test CS2Clipper.sln --nologo -v minimal

# Run Debug build
dotnet run --project src/CS2Clipper.App

# Publish standalone Native AOT binary (dist/CS2Clipper/CS2Clipper.exe)
dotnet publish src/CS2Clipper.App/CS2Clipper.App.csproj -c Release -r win-x64 -p:PublishAot=true --nologo -o dist/CS2Clipper

# Verify the compiled binary end-to-end against any local .dem
.\dist\CS2Clipper\CS2Clipper.exe --selftest-demo path\to\match.dem
```

Pushing a version tag (`git tag v2.1.0 && git push --tags`) runs [`.github/workflows/release.yml`](.github/workflows/release.yml) on `windows-latest` to check JS syntax, run tests, compile Native AOT, generate `SHA256SUMS.txt`, and publish the GitHub Release.

## Optional Cloudflare Worker Proxy
If friends do not want to create their own Steam Web API key, deploy `proxy/worker.js` once and paste the `https://...workers.dev` URL into **Settings -> Proxy URL**:

```powershell
cd proxy
npx wrangler secret put STEAM_WEB_API_KEY
npx wrangler deploy
```

## Optional Legacy Blueprints
`blueprints/pack_*.json` holds optional fallback metadata for compatibility labels and checkpoint grouping. You do not need to fill depot `2347770`/`2347771` manifest IDs: Auto Delta pins current branch manifests directly from Steam, and Guided uses Steam betas.

---

## License & Notices
- Licensed under the [MIT License](LICENSE).
- See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for NuGet, font, recoil-table, and Valve CS2 Panorama icon attributions.
- See [ARCHITECTURE.md](ARCHITECTURE.md), [CHANGELOG.md](CHANGELOG.md), [CONTRIBUTING.md](CONTRIBUTING.md), and [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for technical and release details.
