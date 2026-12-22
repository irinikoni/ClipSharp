<div align="center">
  <img src="docs/icon.png" alt="ClipSharp" width="64" height="64" />
  <h1>ClipSharp</h1>
  <p><strong>CS2 demo scanner, highlight picker, POV clip renderer, and replay vault for Windows and Linux.</strong></p>
  <p>
    <img src="https://img.shields.io/badge/platform-Windows%20x64%20%7C%20Linux%20x64-1f2937?style=flat-square&labelColor=0b0e14" alt="Platform" />
    <img src="https://img.shields.io/badge/ui-Avalonia%20Skia-f59e0b?style=flat-square&labelColor=0b0e14" alt="UI" />
    <img src="https://img.shields.io/badge/build-Native%20AOT-f59e0b?style=flat-square&labelColor=0b0e14" alt="Build" />
    <img src="https://img.shields.io/badge/exe-25.3%20MB%20(AOT)-10b981?style=flat-square&labelColor=0b0e14" alt="EXE Size" />
    <img src="https://img.shields.io/badge/runtime-none-10b981?style=flat-square&labelColor=0b0e14" alt="Runtime" />
    <img src="https://img.shields.io/badge/footprint-%3C26%20MB%20%7C%20~60--90%20MB%20RAM-10b981?style=flat-square&labelColor=0b0e14" alt="Footprint" />
    <img src="https://img.shields.io/badge/tests-360%20passing-38bdf8?style=flat-square&labelColor=0b0e14" alt="Tests" />
    <img src="https://img.shields.io/badge/license-MIT-94a3b8?style=flat-square&labelColor=0b0e14" alt="License" />
  </p>
  <p>
    <img src="https://img.shields.io/badge/game-CS2-f59e0b?style=flat-square&labelColor=0b0e14&logo=counterstrike&logoColor=white" alt="game: CS2" />
    <img src="https://img.shields.io/badge/video-FFmpeg-10b981?style=flat-square&labelColor=0b0e14&logo=ffmpeg&logoColor=white" alt="video: FFmpeg" />
    <img src="https://img.shields.io/badge/demos-.dem%20%7C%20.gz%20%7C%20.bz2%20%7C%20.zip-f59e0b?style=flat-square&labelColor=0b0e14" alt="demos: .dem | .gz | .bz2 | .zip" />
    <img src="https://img.shields.io/badge/share-Discord-38bdf8?style=flat-square&labelColor=0b0e14&logo=discord&logoColor=white" alt="share: Discord" />
    <img src="https://img.shields.io/badge/sign--in-Steam%20QR-38bdf8?style=flat-square&labelColor=0b0e14&logo=steam&logoColor=white" alt="sign-in: Steam QR" />
    <img src="https://img.shields.io/badge/telemetry-none-94a3b8?style=flat-square&labelColor=0b0e14" alt="telemetry: none" />
  </p>
</div>

<p align="center">
  Part of the <a href="https://github.com/irinikoni/csharp-suite"><strong>CS# Suite</strong></a> alongside <a href="https://github.com/irinikoni/CoachSharp"><strong>CoachSharp</strong></a>. Grab the exe and run it. Compiled with .NET 10 Native AOT, so there is no Python, Node, or .NET runtime to install.
</p>

<p align="center">
  <img src="docs/screenshots/demos.png" alt="ClipSharp Demos view showing scanned CS2 demos, multi-kill badges, weapons, and variant status" width="100%" />
</p>

<details>
  <summary><strong>More previews (Exports &amp; Archive / Demo Vault)</strong></summary>
  <br />
  <p><strong>Exports Theater &amp; Discord Delivery</strong></p>
  <img src="docs/screenshots/emu-exports.png" alt="ClipSharp Exports theater player with sibling A/B variants and Discord compression actions" width="100%" />
  <br /><br />
  <p><strong>Multi-Build Archive, Hardlink Health &amp; Lossless Demo Vault</strong></p>
  <img src="docs/screenshots/emu-archive.png" alt="ClipSharp Archive view showing NTFS hardlink savings, Archive Health repair, and Lossless Demo Vault" width="100%" />
  <br /><br />
  <p><strong>Settings</strong></p>
  <img src="docs/screenshots/app-settings.png" alt="ClipSharp settings for Steam, video, motion blur, HUD, paths and Discord" width="100%" />
</details>

---

## Getting started
1. Download `ClipSharp.exe` and `SHA256SUMS.txt` from the **Releases** page, or build from source below. Unsigned builds trigger Windows SmartScreen once (click **More info -> Run anyway**, or check the SHA-256 hash first per [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md)).
2. Open `ClipSharp.exe`. First launch pops up the Setup modal so you can pull recording tools over HTTPS into `%LOCALAPPDATA%\ClipSharp\deps`. Pick `blur + FFmpeg` for motion blur (`f0e/blur`, portable VapourSynth/SVP, FFmpeg, and VC++ Redistributable) or `FFmpeg only` for lightweight 60/30 FPS output without admin rights.
3. Hit **Scan** for local demos, drag and drop `.dem` / `.dem.gz` / `.dem.bz2` / `.zip` files onto the window, or click **Sync** to pull matchmaking games via Steam QR login.
4. Pick your rounds in **Demos**, nudge clip start or end padding (`-10s` to `+15s`) inline if a kill came early or late, toggle variants, choose a Discord size target, and hit **Render**.
5. Watch finished clips in **Exports** with A/B sibling switching, copy the MP4 straight to your clipboard (`CF_HDROP`) to paste into Discord, compress to 20 MB or 50 MB, or post to a Discord webhook.

---

## What it does
ClipSharp reads Source 2 `.dem` files with `DemoFile.Game.Cs` in under a second, tracking player renames and Unicode tags, filtering teamkills, checking `1vX` clutches, and tagging wallbangs, smokes, blinds, noscopes, and air kills. When you render multiple takes, it can keep `cs2.exe` parked at the main menu so extra variants do not waste 25 seconds relaunching the game. Changing demos, resolution, or video presets restarts the session cleanly.

You can adjust start and end padding right on each highlight row (`-10s` to `+15s`), and those nudges stick across rescans without breaking `AutoCutDeadTime` gaps. Clicking a death dot in CoachSharp also queues a 5-second no-blur `review` clip (`-4s` to `+1s`) that reuses a warm CS2 session (`~10s` warm, `~25s` cold) and leaves the match's rendered status untouched.

Old non-highlight demos do not have to get deleted anymore. The opt-in **Demo Vault** compresses raw `.dem` files into `.dem.gz` using atomic temp writes, `Flush(true)`, and full decompress SHA-256 verification before removing the original, or you can flip **Vault instead of delete** in Settings. Restoring a vaulted demo takes a couple of seconds and runs automatically if you later ask for a death clip.

The **Archive** tab tracks logical vs. on-disk GiB across `anchors\` and `pool\`, collapses duplicate inodes with SHA-256-verified NTFS hardlinks (skipping mutable runtime files, `overlays\`, and your live Steam folder), and lets you move the archive on the same drive with automatic SQLite and settings rollback if anything fails. Steam sync uses a native WebSocket/GC client with QR login (your own Web API key or the optional Cloudflare Worker in `proxy/worker.js`), and local GSI triggers match-end syncs when a game wraps up. There is no localhost HTTP server either: UI assets (`app.clipsharp.local`), MP4 range streaming (`videos.clipsharp.local`), and thumbnails (`thumbs.clipsharp.local`) run through WebView2 virtual hosts with origin checks.

---

## Clip variants
Toggle any mix per highlight. `Cine`, `0.5x`, and `Tight` reuse the base capture without launching CS2 again.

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

## Older demos and multi-build archives
Valve bumps the CS2 demo protocol fairly often, which breaks playback on older `.dem` files unless you have a matching checkpoint build. ClipSharp checks the protocol header and picks the cheapest path automatically. If your live CS2 install or an archived snapshot already matches, it plays right away. Otherwise, **Auto Delta** picks the closest local build, plans a SHA-1-verified delta with pinned `DepotDownloader 3.4.0`, hardlinks every unchanged file at 0 bytes (never touching your live Steam directory), and waits for your confirmation before downloading anything. If you would rather not sign into DepotDownloader, **Guided Steam snapshots** walk you through Steam's `Properties -> Betas` switch instead.

> When you use QR login in DepotDownloader, its refresh token stays inside DepotDownloader's own Windows isolated storage. ClipSharp stores only the account name.

---

## Safety and privacy
Everything runs locally with no analytics, telemetry, or crash uploads. The update checker in **Setup** only talks to GitHub when you click **Check Updates**. Steam refresh tokens, Match Auth Codes, optional Web API keys, and Discord webhook URLs are encrypted to your Windows user via DPAPI. Before any render touches `cs2_video.txt` or temporary configs, ClipSharp backs them up to `%LOCALAPPDATA%\ClipSharp\config_backup\` (keeping Read-Only flags intact) and restores them when the job finishes or on next launch after a crash. CS2 only ever runs with `-insecure` for offline demo playback, and ClipSharp never kills an active match without asking.

---

## Building from source
Requires Windows 10/11 (x64), .NET 10 SDK, and Visual Studio Build Tools (C++ Desktop workload) for Native AOT:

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

## Companion app
Coaching, Source 2 movement and entry drills, multi-level radars, and the live GSI overlay live in [**CoachSharp**](https://github.com/irinikoni/CoachSharp). Both apps share `matches.db` and the same demo archive, support CLI deep-links (`--open-match`, `--demo`, `--render-death`), and hand off automatically when both are installed.

---

## License and notices
- Licensed under the [MIT License](LICENSE).
- Forked from [`paigedjj/cs2-clipper`](https://github.com/paigedjj/cs2-clipper).
- See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for NuGet, font, and Valve CS2 Panorama icon attributions.
- See [ARCHITECTURE.md](ARCHITECTURE.md), [CHANGELOG.md](CHANGELOG.md), [CONTRIBUTING.md](CONTRIBUTING.md), and [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for technical and release details.
