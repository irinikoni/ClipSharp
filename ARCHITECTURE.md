# ClipSharp v2.1.0 - Overall Architecture

ClipSharp is a standalone Windows x64 desktop app compiled with **.NET 10 Native AOT** (`24.1 MiB`, `25,271,296 B`, single `.exe`, zero `.NET` or Python runtime required). It scans CS2 `.dem` replays, auto-fetches Valve Matchmaking demos using a **Leanest Value Gate**, runs offline Tier 1 + Tier 2 coaching analytics (including Spray Pattern overlays), keeps older CS2 checkpoint builds ready side-by-side via **0-byte NTFS hardlinks**, and captures/encodes high-FPS POV highlight clips via CS2's VConsole2 + FFmpeg / `blur-cli`.

---

## 1. High-Level Diagram

```mermaid
flowchart TD
    UI["WebView2 UI (wwwroot/)\nindex.html • app.js • styles.css"]
    HOST["ClipSharp.App (Raw Win32 + COM)\nMainWindow • WebView2Host • NativeDialogs\nNativeBootstrap • TaskbarProgress"]
    IPC["IpcBridge (thin JSON router)\n56 typed IPC methods • Origin-checked"]
    APPSVC["App Services\nAppServiceRegistry • Scan • Render • Archive\nSteam • Settings • Clips • Coach • GSI • Webhook"]

    subgraph CORE["ClipSharp.Core (Native AOT, Zero Reflection)"]
        CFG["Config & Diagnostics\nAppSettings • SettingsStore • AppLog\nVariantDefinitions • CoreJsonContext"]
        STEAM["Steam & Auto-Fetch\nSteamSessionManager (HTTPS QR + WS CM/GC)\nCs2GcMessages (Google.Protobuf)\nQrSvgEncoder • ShareCodeCodec\nMatchFetcherService"]
        DEMO["Demos, Value Gate & Coach\nDemoAnalyzer (DemoFile.Game.Cs)\nCoachingTelemetry • CoachingEngine • WorkshopCatalog\nDemoTriageService (.dem/.gz/.bz2/.zip)\nValueGatePolicy"]
        ARCH["Always-Ready Archive\nCasPoolManager (SHA-1 pool + NTFS hardlinks)\nGuidedSnapshotManager (guided + automatic delta)\nDeltaAcquisitionPlanner • DepotDownloaderBackend\nProtocolRouter • BlueprintService"]
        REC["Capture & Encode\nClipRecorderService • VConsoleClient\nRenderQueueService • DiscordCompressor\nHardwareEncoderProbe • BlurConfigWriter"]
        WIN["Win32 & Safety\nSteamEnvironment (appinfo*.vdf / steam.inf)\nHardwareAutoTuner (+ TrimWorkingSet)\nSafeConfigGuard • PowerRequestScope\nNativeMethods"]
        DB["SQLite Ledger\nMatchLedgerStore (matches.db)\nSecretStore (DPAPI secrets.dat)"]
    end

    EXT1["CS2 Client(s)\nLive + Archived Builds"]
    EXT2["FFmpeg / blur-cli\n(%LOCALAPPDATA%\\ClipSharp\\deps)"]
    EXT3["Steam Network\nAuth WebAPI • WS CM • GC 9147\nCloudflare Worker Proxy (optional)"]
    EXT4["Official DepotDownloader 3.4.0\nOptional per-user tool • pinned manifests/chunks"]

    UI <-->|"window.chrome.webview\npostMessage JSON"| HOST
    HOST <--> IPC
    IPC --> APPSVC
    APPSVC --> CFG & STEAM & DEMO & ARCH & REC & WIN & DB
    STEAM <--> EXT3
    REC <--> EXT1
    REC --> EXT2
    ARCH --> EXT1
    ARCH --> EXT4
```

---

## 2. Solution & Packaging Layout

```text
ClipSharp/
├── ClipSharp.sln
├── ARCHITECTURE.md
├── CHANGELOG.md
├── README.md
├── design-system/
│   └── MASTER.md               # Tactical HUD tokens, typography & anti-slop rules
├── blueprints/                 # Legacy checkpoint metadata (pack_2024..2026.json)
├── proxy/                      # Optional Cloudflare Worker for GetNextMatchSharingCode
│   ├── worker.js
│   └── wrangler.toml
├── src/
│   ├── ClipSharp.App/         # Win32 + WebView2 COM host + embedded assets (Native AOT)
│   │   ├── Services/           # Composition root + scan/render/archive/Steam/Coach/GSI/webhook owners
│   │   ├── IpcBridge.cs        # Thin JSON envelopes + 56-method router
│   │   ├── MainWindow*.cs      # Split partial Win32 host + Tray/Taskbar/Assets
│   │   ├── native/WebView2Loader.dll
│   │   └── wwwroot/            # index.html, styles.css, js/*.js (8 files), fonts/*.woff2, favicon.ico
│   └── ClipSharp.Core/        # Pure core library (no WinForms / SteamKit2 / protobuf-net)
├── tests/
│   ├── ClipSharp.Core.Tests/  # 190 xUnit unit & regression tests (serial: process-wide snapshot gate)
│   └── ClipSharp.App.Tests/   # 35 IPC protocol/DTO/settings/clip/render characterization tests
└── dist/ClipSharp/
    └── ClipSharp.exe          # Only file shipped (~23.9 MB raw / ~10.9 MB zip, Native AOT)
```

### Embedded Single-File Resources
`ClipSharp.App.csproj` embeds:
- `wwwroot/*` → extracted once per content SHA-256 stamp to `%LOCALAPPDATA%\ClipSharp\wwwroot\`
- `blueprints/*.json` → loaded in-memory as fallback metadata (overridable by disk/remote HTTPS)
- `native/WebView2Loader.dll` & `native/e_sqlite3.dll` → extracted & preloaded by `NativeBootstrap.Init()` into `%LOCALAPPDATA%\ClipSharp\native\` before any WebView2 or SQLite call
- `wwwroot/favicon.ico` → embedded PE `<ApplicationIcon>` and tray icon

### Runtime Dependencies (NuGet)
| Package | Purpose | Notes |
|---|---|---|
| `DemoFile.Game.Cs` `0.47.1` | Native Source 2 `.dem` parser | Trimmable, no `Reflection.Emit` |
| `Google.Protobuf` `3.22.1` | Coded-stream wire codec for Steam CM/GC | Zero reflection |
| `Microsoft.Data.Sqlite` `10.0.16` | Match/account/hash ledger (`matches.db`) | Uses embedded `e_sqlite3.dll` |
| `SharpCompress` `1.0.0` | `.dem.bz2` stream decompression | Trimmable |
| `System.Security.Cryptography.ProtectedData` `10.0.16` | Windows DPAPI secret encryption | Bound to current Windows user |

*(Zero `SteamKit2`, `protobuf-net`, `QRCoder`, `WinForms`, or managed `Microsoft.Web.WebView2` wrapper in the main app.)* Optional Auto Delta separately installs the official self-contained `DepotDownloader 3.4.0` under `%LOCALAPPDATA%\ClipSharp\deps`; its zip and executable SHA-256 hashes are pinned, and it is not a NuGet dependency of either project.

---

## 3. Core Subsystems

### 3.1 Win32 Host & WebView2 COM Layer (`ClipSharp.App`)
- **`Program.cs`**: Runs `NativeBootstrap.Init()`, initializes OLE STA (`OleInitialize`), handles `--selftest-demo <path>` CLI verification, enforces single-instance mutex (`Local\ClipSharp_SingleInstance`) focusing the existing window on relaunch, and calls `SafeConfigGuard.RecoverIfStale()`.
- **`MainWindow.cs`**: Raw Win32 `CreateWindowExW` frameless window (`980x620` min size, persisted bounds, 4 top-bar controls: `Tray · Min · Max · Close`), `Shell_NotifyIconW` system tray balloon notifications, `WM_TIMER`-driven `TaskbarProgress` (`ITaskbarList3` via `CoCreateInstance` + vtable slots `3/9/10`), and a `ConcurrentQueue<Action>` + `WM_APP_DISPATCH` UI thread marshaler. `X` / `Alt+F4` always exits fully (prompting if a render is running); the dedicated **Minimize to Tray** button disposes WebView2 and trims working set via `HardwareAutoTuner.TrimWorkingSet()`.
- **`WebView2Host.cs`**: Minimal unsafe COM wrapper over `WebView2Loader.dll` using verified `WebView2.h` (`1.0.4402.50`) IIDs & vtable slots, including `ICoreWebView2_19.put_MemoryUsageTargetLevel` (slot `120`) to drop WebView2 to low-memory mode on minimize/unfocus, plus lightweight `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` flags (extensions/sync/spellcheck/telemetry disabled, V8 old-space capped at `128 MB`, GPU decode intact). Exposes 3 virtual hosts (no open localhost HTTP port):
  - `https://app.clipsharp.local/` - UI assets (IPC origin strictly verified)
  - `https://videos.clipsharp.local/` - exported MP4 streaming with native range requests
  - `https://thumbs.clipsharp.local/` - cached JPEG export thumbnails
  - Release builds disable DevTools and default context menus.
- **`NativeDialogs.cs`**: `GetOpenFileNameW` multi-select demo picker (`.dem;*.dem.gz;*.dem.bz2;*.zip`), `SHBrowseForFolderW` folder picker, `OpenClipboard` text reader (for Share Code auto-seed), and `MessageBoxW`.
- **`IpcBridge.cs`**: Thin `postMessage` JSON envelopes and the **56-method** router using `JsonObject`/`JsonArray` (`Add(JsonNode?)` non-generic overload) and `CoreJsonContext` source-gen. Zero reflection serialization and zero `IL2026`/`IL3050` warnings.
- **`Services/`**: `AppServiceRegistry` owns shared dependencies, archive-root bundle swaps, startup versus user-operation reservations, and ordered disposal. `ScanService` owns the versioned scan worker and bounded parsed cache (`MaxParsedCacheEntries = 64`, dropping `PlayerStats` immediately after SQLite upsert and calling `HardwareAutoTuner.TrimWorkingSet()` post-scan); `RenderService` resolves highlights server-side and coordinates render workers; `CoachService`, `GsiService`, `DiscordWebhookService`, `AutoSyncService`, `ArchiveService`, `SteamService`, `SettingsService`, `ClipService`, `StatusService`, and `DialogService` own their respective adapters.

### 3.1.1 Offline Coaching & Spray Pattern Visualizer (`Core.Demos`, `wwwroot/`)
- **`CoachingTelemetry.cs` & `CoachingEngine.cs`**: Single-pass Tier 1 + Tier 2 telemetry persisted as JSON in SQLite `player_match_stats` (including zero-highlight demos discarded by triage). Tracks local rating, ADR, K/D, KAST, HS%, counter-strafing velocity (`≤34%` max standing speed), burst vs. spray accuracy, TTD, pre-aim error & pitch, hit regions, range bands, utility, opening duels, and per-weapon **spray buckets** (`bullets 1–15`: `EyeAngles` pull-down/horizontal compensation relative to bullet `#1`, filtering flicks `>22°`, plus per-bullet hits).
- **`COACH` View**: Date-range picker (`All time`, `Today`, `7/14/30/90/180/365d`, `This/Last month`, `This year`, `Custom From/Until`), clickable **8 KPIs + 6 Pillars** with an inline expandable inspector (definition, exact formula, tips, dot-plot, recent match chips), `?` **How it works** modal, instant zero-lag HUD trend tooltips with proximity X-axis scrubbing, expandable 6-chart Trends view (`Score`, `ADR`, `Strafe%`, `HS%`, `Pre-aim`, `TTD` with avg line, `min/avg/max`, W/L strip, date ticks), sortable `Weapons | Maps | Matches` tables with inline fill bars, and **Spray Pattern** tab overlaying user pull-down paths against measured CS2 `1.41.9.0` ideal compensation curves (**AK-47**, **M4A1-S**, **M4A4**).

### 3.2 Steam Auth, Auto-Fetch & Leanest Value Gate (`Core.Steam`, `Core.Demos`)
1. **QR Sign-In (`SteamSessionManager.cs` + `QrSvgEncoder.cs`)**:
   - Calls Steam WebAPI `IAuthenticationService/BeginAuthSessionViaQR/v1` and `PollAuthSessionStatus/v1` using raw protobuf coded streams.
   - Renders the challenge URL via pure-C# `QrSvgEncoder` (Byte mode, ECC-L, Versions 1–6 → `data:image/svg+xml;base64,...`).
   - Encrypts `SteamUsername` + `SteamRefreshToken` with Windows DPAPI (`secrets.dat`); parses `SteamId64` from the JWT `sub` claim.
2. **Share Code Crawl (`MatchFetcherService.cs` + `ShareCodeCodec.cs`)**:
   - Crawls forward from the last saved (or clipboard-detected) `CSGO-XXXXX-...` Share Code via either the **Cloudflare Worker proxy** (`proxy/worker.js`, keeping the Steam Web API key off friends' PCs) or an optional personal Steam Web API key.
3. **Game Coordinator Demo URL Resolution (`SteamSessionManager.cs` + `Cs2GcMessages.cs`)**:
   - Opens a raw `ClientWebSocket` to a Steam CM endpoint (`GetCMListForConnect/v1`), logs on with the refresh token (`EMsg 5514`), unpacks `EMsg.Multi` (`1`), sends `ClientGamesPlayed` (`742`) + `EMsgGCClientHello` (`4006`), waits for `EMsgGCClientWelcome` (`4004`), and requests `EMsgGCCStrike15_v2_MatchListRequestFullGameInfo` (`9147`) → `EMsgGCCStrike15_v2_MatchList` (`9139`).
   - On GC timeout (`null`), skips without marking `expired` so the next sync retries.
4. **Compressed Ingestion & Triage (`DemoTriageService.cs` + `DemoAnalyzer.cs` + `ValueGatePolicy.cs`)**:
   - Stream-extracts `.dem.bz2`, `.dem.gz`, and `.zip` into `%LOCALAPPDATA%\ClipSharp\extracted_demos\`, validates the 7-byte `PBDEMS2` header, and atomically moves into place.
   - `DemoAnalyzer` parses demos via `DemoFile.Game.Cs`, detects true server tickrate (`PacketEvents.SvcServerInfo.TickInterval` with `CsDemoParser.TickRate` fallback), handles `player_disconnect` in clutch tracking, tracks player aliases per `SteamId64`, and records action events (`WeaponFire`, `PlayerHurt`, `PlayerBlind`, grenades, bomb plant/defuse) for smart trimming.
   - **Leanest Value Gate**: Keeps matches with `3K+`, `1v2+` clutch win, or high-score special `2K` (`score >= 60`) in `archive\demos\<protocol>\`; immediately deletes low-value `.dem` blobs while recording metadata in `matches.db`.

### 3.3 Always-Ready Archive & Checkpoint Routing (`Core.Archive`, `Core.Win32`)
- **Zero-Config Branch Discovery (`SteamEnvironment.DetectCs2BetaBranches`)**:
  - Scans **both** legacy `appcache\appinfo.vdf` and 2026 Steam sharded `appcache\appinfo\appinfo_*.vdf` (e.g. `appinfo_2e.vdf`) to list Valve's published CS2 checkpoint branches and release dates.
  - Reads live `appmanifest_730.acf` (`BetaKey`, `StateFlags`, download progress) and warns with an **Open CS2 in Steam** button if CS2 is left on a Beta branch.
- **Automatic Nearest-Pack Delta (`GuidedSnapshotManager.Automatic.cs` + `DeltaAcquisitionPlanner.cs` + `DepotDownloaderBackend.cs`)**:
  - Ranks eligible archived bases by protocol distance to the pinned target, then fetches exact branch manifests through official DepotDownloader 3.4.0. Anonymous access is attempted first; Steam QR authorization is shown only if required. The tool package and executable are SHA-256 pinned and installed per user on demand. Its QR refresh token is stored in DepotDownloader's own Windows isolated storage, separately from ClipSharp's DPAPI `secrets.dat` and Steam logout. `DepotConsoleReader` decodes each output line as strict UTF-8 with a CP437 fallback, preserving the tool's `0xDB` QR blocks and quiet-zone rows.
  - Prior incomplete live/branch snapshots remain excluded from routing but may be read as repair bases during automatic acquisition. Opt-in discovery is read-only and never migrates/marks them. `IsComplete=false` and the default current-live fallback always use independent copies, never hardlinks; exact live matches are accepted only after Steam idle checks, and every staged file is rehashed before publish. The original incomplete destination is quarantined rather than deleted, and `fallback_reused_bytes` reports the live-copy portion separately in status/IPC and metadata.
  - Shows the base pack, base/live reused bytes separately, changed/missing data, and additional disk before confirmation. **No game file-data download starts before explicit confirmation.** A missing base is labeled as a full-build fallback, never as a minimal delta.
  - Hash-compares every candidate reuse file. Only verified unchanged, non-readonly, non-reparse files from complete archived bases are hardlinked into isolated staging; incomplete-base, changed/readonly, config/signature, and live-fallback files are independent copies. Mutable cfg/replay/movie paths and user-config flags are excluded, symlinks are rejected, and Steam must be known idle before staging and again before publish.
  - Uses grouped `-depot`/`-manifest` lists and an exact filelist to pin every target depot. Prior `.DepotDownloader` metadata is reused only from snapshots marked `delta_metadata=true`, enabling chunk reuse across shifted offsets without trusting arbitrary legacy metadata.
  - Verifies every target length/SHA-1 and the actual `steam.inf` protocol, rejects unexpected/reparse files, then writes the completion marker and atomically renames staging. Cleanup checks inode link counts and never clears read-only on shared hardlinks or recursively follows reparse points.
- **Guided Steam Snapshot (`GuidedSnapshotManager.cs` + `GuidedAcquisitionPlanner.cs`)**:
  - Zero-login path to archive any missing checkpoint: opens `steam://nav/games/details/730`, watches `appmanifest_730.acf` until the selected Beta finishes downloading, snapshots it via 0-byte NTFS hardlinks into `anchors\branch_<name>\`, and prompts to switch Betas back to `None`.
  - This remains the manual/fallback path when automatic download is not desired or Steam authorization cannot complete. The user selects the beta in Steam. Concurrent requests/stale callbacks are guarded, Done/Skip cannot bypass an active Steam restore write, and missing/unreadable manifests remain explicitly unknown and block resume/snapshot linking.
  - Completion requires the exact custom snapshot folder to have a valid marker, executable payload, and readable `steam.inf` protocol matching the marker. Existing, incomplete, mismatched, and insufficient-space results are distinguished instead of reporting false success. Repeated render-attempt keys are rejected before another worker is reserved.
- **Auto-Snapshot Live CS2 (`CasPoolManager.TrySnapshotLiveCs2`)**:
  - On startup (if free drive space `>= 20%`), creates a 0-byte NTFS hardlink snapshot of live CS2 (`anchors\live_<proto>\`) before Valve updates break older demos.
  - Steam update state and patch version are checked before and after linking. A versioned `snapshot.complete` marker is written only after success; older trees must pass explicit mutable-directory/patch validation before migration, and incomplete trees are never stamped complete. Discovery skips migration while the snapshot gate is busy so status polls do not stall behind a hardlink pass; a later poll retries.
- **SHA-1 CAS Pool & Safety Guards (`CasPoolManager.cs`)**:
  - Immutable read-only SHA-1 `pool\`, hardlink trees in `anchors\`/`overlays\`, `nlink == 1` garbage collection.
  - `DeleteArchivedBuildSafe` strictly refuses to delete live Steam CS2, any `steamapps\common\counter-strike global offensive` path, the Archive Root, container directories (`pool`, `anchors`, `overlays`, `staging`, `demos`), or external folders outside Archive Root.
- **Archive Health (`ArchiveHealthService.cs`)**:
  - Scan and **Repair Hardlinks** find identical files across `anchors\`, `pool\` and the live CS2 install by size, then SHA-256, and merge them into one on-disk copy. Mutable runtime files, `steam.inf`, snapshot markers and `overlays\` are excluded.
  - The copy that stays on disk anyway wins: one that live CS2 (or an overlay) already uses, then the pool, then by name. A file is never moved off such a copy, because that would free nothing.
  - Live CS2 files of 1 MiB and up can be shared; they are only read or used as the link source, never replaced. Repair needs Steam to be idle, re-checks that before each group that uses a live file, rehashes both files, and confirms the new link points at the hashed file before replacing anything.
- **Demo Vault (`DemoVaultService.cs`)**:
  - Opt-in lossless `.dem.gz` under `vault\<protocol>\` (about 70% of the raw size). The archive is decompressed and compared by SHA-256, and every step that can fail runs before the raw demo is deleted. After that the archive is never rolled back, because it is the only copy.
- **Protocol Compatibility Router (`ProtocolRouter.cs`)**:
  - Exact checkpoint rule: build `X` can play demo `D` iff `X >= D`, no Valve checkpoint branch `B` satisfies `D <= B < X`, and `X - D <= 25` (or `<= 10` without branch info).
  - Routes in order: live CS2 (including a compatible override) → closest compatible archived build → `needs_branch_<ver>` → blueprint metadata → `incompatible`. When a compatible Steam checkpoint exists but is not archived, `render.start` prepares its automatic nearest-pack delta and resumes after confirmed download and verification; Guided remains available as a fallback. Multiple required checkpoints are sequential, and repeated attempt keys are rejected before another worker is reserved.

### 3.4 Smart Clip Trim, Capture & Encoding Pipeline (`Core.Recording`)
- **Action-Aware Dynamic Padding (`DemoAnalyzer.ComputeSmartBounds`)**:
  - Quiet holds trim tightly (`~2.2s` lead / `~2.0s` tail); active fights/utility expand lead/tail up to user caps (`6.5s` / `5.0s`).
  - Splits kill gaps `>18s` into tight `ClipSegment` clusters and stitches them via FFmpeg concat jump-cut (`_tight`).
- **Crash-Safe Config Guard (`SafeConfigGuard.cs`)**:
  - Gives each render its own backup directory, refuses to overwrite pending backups, verifies restored bytes/Read-Only flags before deleting a backup, and makes verified restoration mandatory for render success.
  - Backs up `cs2_video.txt` and convars, clears/restores Read-Only flags, enforces `setting.aspectratiomode` (`"0"` for 4:3/5:4, `"2"` for 16:10, `"1"` for 16:9), and preserves user quality/MSAA settings under the `"user"` preset.
- **CS2 Capture (`ClipRecorderService.cs` + `VConsoleClient.cs`)**:
  - Clamps capture resolution to primary monitor size (even dims, min `640x480`).
  - Scans `engine2.dll` for `"start="` to detect inline `playdemo start=/end=` support; falls back to VConsole `demo_goto` seek + retry for older Valve checkpoint builds.
  - Pushes CS2 windows behind other apps (`HWND_BOTTOM`, `background_cs2`).
  - Watches VConsole for incompatible/error markers (`>3.5s` kill-switch), playback shutdown hangs (`>25s`), and closed-VConsole hangs (`>10s`), retrying transient failures once.
  - Caches raw temp capture across variants (e.g. `live` → `slowmo`) to avoid relaunching CS2.
- **Encoding & Post-Processing**:
  - Batch-by-protocol ordering (`RenderQueueService.cs`) + one-click **Retry Failed**.
  - Optional `blur-cli` motion blur pipeline, EBU R128 audio loudness normalization (`loudnorm=I=-14:TP=-1.5:LRA=11`), smart readable filenames (`inferno_R6_2K_1v2_Scout_player_tight.mp4`), `Output FPS` (`60`/`30`), and automatic GPU→CPU `libx264` fallback.
  - **`DiscordCompressor.cs`**: Strict 2-pass `libx264` compression (`995,000 * targetMb`, adaptive audio `64/96/128` kbps, smart `540p/720p/30fps` scaling, tight retry), plus cached JPEG thumbnail generation and instant lossless inline trim (`ffmpeg -c copy`).

---

## 4. Local Storage & Logs

All app data lives under `%LOCALAPPDATA%\ClipSharp\`:
- `settings.json` - user settings (atomic temp-write; `Reset(preservePaths: true)` keeps paths/archive/proxy)
- `secrets.dat` - DPAPI-encrypted Steam refresh token, Match Auth Code, optional Web API key
- `matches.db` - SQLite WAL ledger (`accounts`, `matches`, `file_hash_cache`, `archive_packs`)
- `app.log` - rolling 1 MB diagnostic log (`app.log.1` rotation) + global crash handler
- `wwwroot/` & `native/` - extracted embedded assets (content-stamped)
- `thumbs/` - cached export thumbnails
- `extracted_demos/` - cached `.dem` files extracted from `.gz`/`.bz2`/`.zip`
- `deps/` - per-user `blur-cli` & `FFmpeg` installs over HTTPS; SHA-256 is checked against the publisher digest when available and explicitly reported as unverified otherwise
- `config_backup/<render-id>/` - independent pending crash-recovery backups; removed only after verified restoration
