<div align="center">
  <img src="docs/icon.png" alt="ClipSharp" width="64" height="64" />
  <h1>ClipSharp</h1>
  <p><strong>Native Windows app for CS2 demo scanning, highlight triage, POV clip rendering, and lossless demo archiving.</strong></p>
  <p>
    <img src="https://img.shields.io/badge/platform-Windows%20x64-1f2937?style=flat-square&labelColor=0b0e14" alt="Platform" />
    <img src="https://img.shields.io/badge/build-Native%20AOT-f59e0b?style=flat-square&labelColor=0b0e14" alt="Build" />
    <img src="https://img.shields.io/badge/exe-25.2%20MB-10b981?style=flat-square&labelColor=0b0e14" alt="EXE Size" />
    <img src="https://img.shields.io/badge/runtime-none-10b981?style=flat-square&labelColor=0b0e14" alt="Runtime" />
    <img src="https://img.shields.io/badge/tests-345%20passing-38bdf8?style=flat-square&labelColor=0b0e14" alt="Tests" />
    <img src="https://img.shields.io/badge/license-MIT-94a3b8?style=flat-square&labelColor=0b0e14" alt="License" />
  </p>
</div>

<p align="center">
  Part of the <a href="https://github.com/irinikoni/csharp-suite"><strong>CS# Suite</strong></a> alongside <a href="https://github.com/irinikoni/CoachSharp"><strong>CoachSharp</strong></a>. No Python, Node, or .NET runtime required. One standalone Win64 executable with embedded WebView2, offline fonts, and 53 CS2 Panorama SVG icons.
</p>

<p align="center">
  <img src="docs/screenshots/emu-demos.png" alt="ClipSharp Demos view with highlight badges, inline tick nudging, protocol tags, variant toggles, and CoachSharp handoff" width="100%" />
</p>

<details>
  <summary><strong>More previews (Exports &amp; Archive / Demo Vault)</strong></summary>
  <br />
  <p><strong>Exports Theater &amp; Discord Delivery</strong></p>
  <img src="docs/screenshots/emu-exports.png" alt="ClipSharp Exports theater player with sibling A/B variants and Discord compression actions" width="100%" />
  <br /><br />
  <p><strong>Multi-Build Archive, Hardlink Health &amp; Lossless Demo Vault</strong></p>
  <img src="docs/screenshots/emu-archive.png" alt="ClipSharp Archive view showing NTFS hardlink savings, Archive Health repair, and Lossless Demo Vault" width="100%" />
</details>

---

## Quick Start
1. Download **`ClipSharp.exe`** and **`SHA256SUMS.txt`** from the **Releases** page (or build from source below).
   - Unsigned builds trigger Windows SmartScreen once: click **More info -> Run anyway**, or verify the SHA-256 checksum first (see [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)).
2. Open **`ClipSharp.exe`**. First launch opens the **Setup** modal to install recording tools over HTTPS into `%LOCALAPPDATA%\ClipSharp\deps` (no admin needed for FFmpeg):
   - **`blur + FFmpeg` (recommended):** Installs [`f0e/blur`](https://github.com/f0e/blur/releases) (`blur-cli`, portable VapourSynth/SVP, FFmpeg, and VC++ Redistributable).
   - **`FFmpeg only`:** Lightweight 60/30 FPS output without motion blur.
3. Click **Scan** for local demos, drag and drop `.dem` files (`.dem`, `.dem.gz`, `.dem.bz2`, and `.zip` auto-extract), or hit **Sync** to pull recent matchmaking matches via Steam QR sign-in.
4. Pick highlights in **Demos**, nudge clip start/end bounds (`-10s` to `+15s`) inline, toggle **Variants** (`Live`, `X-Ray`, `LowFlash`, `Frag`, `Cine`, `0.5x`, `Tight`), pick an export preset (`Local only`, `+ Discord 20 MB`, `+ Discord 50 MB`), and click **Render**.
5. Review finished clips in **Exports** with the theater player, draggable timeline scrubber, sibling A/B switching, **Copy** (`CF_HDROP` for pasting straight into Discord), **20 MB / 50 MB** compression, or **Discord** webhook upload.

---

## Key Features
- **Fast Source 2 `.dem` parsing:** `DemoFile.Game.Cs` reads CS2 replays in under a second, tracks name changes and Unicode aliases, filters teamkills, checks `1vX` clutches, and tags smokes, wallbangs, blinds, noscopes, and air kills.
- **Inline Start/End Tick Nudge:** Adjust pre- and post-clip padding (`-10s` to `+15s`) per highlight with live duration previews. Nudges persist across rescans and preserve interior dead-time cuts (`AutoCutDeadTime`).
- **Fast 5s No-Blur Death Review Clips:** Dedicated `review` variant (`-4s` to `+1s`, no blur, keeps active `RenderRes`/`Stretch`) triggered directly from CoachSharp's Maps inspector, reusing warm persistent CS2 sessions (`~10s` warm, `~25s` cold) without marking the match as rendered.
- **Opt-In Lossless Demo Vault (`.dem.gz`):** Compress non-highlight or older demos with atomic temp writes, `Flush(true)`, and full decompress SHA-256 verification before removing the raw `.dem`. Restore any vaulted demo in 1-3 seconds, or enable **Vault instead of delete** in Settings.
- **Archive Hardlink Health & Safe Move:** Scan logical vs. unique on-disk GiB across `anchors\` and `pool\`, collapse duplicate inodes via SHA-256-verified NTFS hardlinks (skipping mutable runtime files, `overlays\`, and live Steam), and rename/move the archive on the same volume with atomic DB/settings rollback.
- **Persistent render sessions & Steam Demo Sync:** Keep CS2 open between takes, sync matchmaking demos via native WebSocket/GC QR login, and trigger post-match syncs automatically via local CS2 GSI.
- **Bidirectional CoachSharp integration:** Supports CLI deep-links (`--open-match`, `--demo`, `--render-death`) and warm-instance wake signals, swaps the CoachSharp banner to **Open CoachSharp** when installed, and adds a **Coach** button on match rows.
- **Zero localhost HTTP server:** Serves UI assets (`app.clipsharp.local`), MP4 range streaming (`videos.clipsharp.local`), and thumbnails (`thumbs.clipsharp.local`) through WebView2 virtual hosts with strict IPC origin verification.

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
| **Review** | Fast no-blur 5s death-review clip (`-4s` to `+1s`) triggered from CoachSharp | Yes (reuses warm CS2) |

---

## Older Demos & Multi-Build Archive
When Valve bumps the CS2 demo protocol, older `.dem` files need a matching Steam checkpoint build. ClipSharp checks each demo's protocol and picks the best available route automatically:

1. **Compatible active or archived build first:** Plays immediately if your live CS2 install or a verified snapshot folder matches the demo protocol.
2. **Automatic delta snapshot (`Auto Delta`):** Picks the closest compatible build, plans a SHA-1-verified delta using the optional pinned `DepotDownloader 3.4.0` tool, reuses identical files via **0-byte NTFS hardlinks** (never hardlinks to your live Steam folder), and waits for confirmation before downloading a single byte.
3. **Guided Steam snapshots:** No extra login needed. Guides you through Steam's `Properties -> Betas` switch and saves a verified local snapshot.

> If QR login is used for DepotDownloader, its refresh token lives in DepotDownloader's own Windows isolated storage, separate from ClipSharp's Steam login. ClipSharp stores only the account name, never the token.

---

## Safety & Privacy
- **100% local and offline by default:** No analytics, no telemetry, no crash uploads. The update checker in **Setup** only hits GitHub when you click **Check Updates**.
- **DPAPI-encrypted secrets:** Steam refresh token, Match Auth Code, optional Web API key, and Discord webhook URL are encrypted to the current Windows user.
- **Crash-safe CS2 config backups:** `cs2_video.txt` and temporary configs are backed up to `%LOCALAPPDATA%\ClipSharp\config_backup\` (preserving Read-Only flags) and restored after every render or on next launch after a crash.
- **Offline playback only:** Launches CS2 with `-insecure` strictly for local demo playback. Never patches game binaries and never kills an active match without asking.

---

## Building from Source
Requires **Windows 10/11 (x64)**, **.NET 10 SDK**, and **Visual Studio Build Tools (C++ Desktop workload)** for Native AOT:

```powershell
# Run all 345 unit and regression tests
dotnet test ClipSharp.sln --nologo -v minimal

# Run Debug build
dotnet run --project src/ClipSharp.App

# Publish standalone Native AOT binary (dist/ClipSharp/ClipSharp.exe)
dotnet publish src/ClipSharp.App/ClipSharp.App.csproj -c Release -r win-x64 -p:PublishAot=true --nologo -o dist/ClipSharp

# Verify checksum
Get-FileHash .\dist\ClipSharp\ClipSharp.exe -Algorithm SHA256
```

## Companion App
Coaching, Source 2 movement/duel/entry drills, multi-level interactive radars, and the live DPI-aware GSI overlay live in [**CoachSharp**](https://github.com/irinikoni/CoachSharp). Both apps share the same SQLite database (`matches.db`) and demo archive so CoachSharp automatically pauses its own demo watcher whenever ClipSharp is running.

---

## License & Notices
- Licensed under the [MIT License](LICENSE).
- Forked from [`paigedjj/cs2-clipper`](https://github.com/paigedjj/cs2-clipper).
- See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for NuGet, font, and Valve CS2 Panorama icon attributions.
- See [ARCHITECTURE.md](ARCHITECTURE.md), [CHANGELOG.md](CHANGELOG.md), [CONTRIBUTING.md](CONTRIBUTING.md), and [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for technical and release details.
