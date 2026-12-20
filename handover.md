# HANDOVER - CS2 Clipper: Persistent Render Sessions (fast re-takes)

**Prepared for:** Gemini Helium (next agent on this project)
**Prepared by:** Mistral Vibe session, 2026-12-19 (evening/night, local WEST = UTC+1)
**Commit containing all of this work:** `653c901` - "Add persistent render sessions: re-render replays without closing CS2"
**Installed binary:** `dist\CS2Clipper\CS2Clipper.exe`, SHA-256 `e4cae9124a435faf26f24387a2e21079b734d6fac8dca49f517f3d7b809b9fe3`
**Test status at handover:** 191/191 passing (42 App + 149 Core, includes 6 new session tests)

---

## 1. Why this document exists

The user asked for a feature: *"If a replay is rendered multiple times (x-ray, cine, frag etc.) don't close and re-open the app. Merely roll back the replay, change the parameters/settings/UI within the replay. record."*

This document hands over everything needed to continue work on this codebase without rediscovering it: what was built, every patch by file, every bug that went wrong during development, root causes, fixes, the exact verification evidence, the environment/tooling quirks of this machine, and what remains unverified.

---

## 2. Project layout (where things live)

| Thing | Path |
|---|---|
| Repo root | `<repo-root>\CS2ClipperNet` |
| App source | `src\CS2Clipper.App` (WinForms-free Native AOT host, WebView2 UI, IPC bridge) |
| Core source | `src\CS2Clipper.Core` (recording, demos, archive, config, win32, steam) |
| Tests | `tests\CS2Clipper.Core.Tests`, `tests\CS2Clipper.App.Tests` |
| Runnable app | `dist\CS2Clipper\CS2Clipper.exe` (Native AOT, ~24 MB) |
| AOT publish output | `dist\CS2Clipper-depotfix\` (staging dir used by the publish bat) |
| App data | `%LOCALAPPDATA%\CS2Clipper\` (`app.log` timestamps are **UTC**) |
| User settings | `%LOCALAPPDATA%\CS2Clipper\settings.json` |
| Render outputs | `%USERPROFILE%\Videos\CS2 Clips\` |
| CS2 install (live) | `<steam-lib>\steamapps\common\Counter-Strike Global Offensive\` |
| CS2 user config | `<steam>\userdata\<account-id>\730\local\cfg\cs2_video.txt` |
| Archive anchors | `<archive-root>\anchors\` |
| Demos | `<archive-root>\demos\<protocol>\` + live replays dir `<cs2>\game\csgo\replays\` |
| ffmpeg/ffprobe | `%LOCALAPPDATA%\CS2Clipper\deps\ffmpeg\` |
| UI automation scripts | `<temp>\cs2-batch\scripts\` (see §9) |
| Publish bat | `<temp>\publish.bat` |
| Exe backups | `<temp>\backup\` |

---

## 3. What was delivered (feature summary)

**Persistent render sessions ("Keep CS2 open after rendering").** After a render batch, CS2 is left running at the main menu with its VConsole connection and config backup held. Rendering the same replay again:

1. re-uses the **same cs2.exe process** (no relaunch, no app restart),
2. execs a **freshly written cfg built from the CURRENT UI settings** - the cfg's `playdemo` line **is** the replay rollback (it restarts the demo and seeks to the highlight),
3. records a new take, finalizes the MP4 by stopping playback (`disconnect`), probes/trims/encodes exactly like a single take.

Mismatches (different CS2 build dir, resolution, graphics preset, **or a different demo file**) automatically **recycle** the session: close old session (quit + config restore + temp cleanup) → launch fresh. Explicit close paths: **Close CS2** button, render cancel when idle, app shutdown, idle timeout (default 30 min, configurable 1–1440). Setting OFF (`keep_cs2_open: false`) preserves the classic single-take behavior byte-for-byte.

Verified end-to-end through the actual app UI (see §7): a 4-variant batch (Live, X-Ray, Cine, Frag) rendered as 4 sequential takes on **one PID (~20 min)**, all clips full-decode exit 0, each variant's look provably applied (pairwise SSIM 0.67–0.83).

---

## 4. Architecture of the session

```
AppServiceRegistry (owns ONE RenderSessionManager for the app lifetime)
   │  _renderSessions - registry-level on purpose: survives settings-save bundle swaps
   ▼
ServicesBundle (recreated on every settings save)
   └── ClipRecorderService(..., sessions: _renderSessions)
         └── RenderQueueService(recorder)
               └── RunBatchAsync → per item/variant → CaptureAndEncodeAsync
                     └── CaptureRawFromCs2Async(..., session: s.KeepCs2Open ? _sessions : null)
                           ├── session == null → classic single-take path (unchanged)
                           └── session != null → session.BeginTakeAsync(h, s, ...)
                                 ├── reuse (compatible) → ExecTakeAsync: write ace_render_takeN.cfg
                                 │   from CURRENT settings, vc.SendCommand("exec ...") - playdemo
                                 │   restarts the demo = the rollback; NO process launch
                                 └── else → CloseAsync(old) + LaunchFreshAsync (full launch path)
                           monitor loop drives the take via the session's VConsoleClient
                           take end (range: "Demo playback finished" / legacy: end tick)
                              → vc.SendCommand("disconnect") → takeEnded = true
                           post-loop → session.CompleteTakeAsync(...)
                              → WaitForPlayableMp4Async (ffprobe poll + disconnect re-sends)
                              → probe rawDur/fps → same trimS/timeline formulas as single-take
                              → File.Move raw into workDir → CS2 idles at main menu
```

Key invariants preserved from the pre-existing codebase:

- **Client-echoed render fields are never trusted**; settings are re-read server-side per take. The per-take cfg is rebuilt from current settings every take, which is what makes "change settings, render again" work.
- **Trim/timeline math is identical to single-take**: `trimS = round(max(0, rawDur − demoRenderFrames/effFps) + 0.5, 2)` (fallback 4.0 when the render-frames line is unavailable - the normal case on legacy builds), timeline origin via `ClipRecorderService.ComputeTimelineStartTick`.
- **SafeConfigGuard rules unchanged**: `Backup()` refuses on a pending backup; `TryRestore()` refuses while **any** CS2 process runs (this is why config-restore unit tests fail while the game is up - environmental, by design).
- Session cfgs differ from single-take cfgs in exactly two ways: `demo_quitafterplayback 0` and **no trailing `quit`** on the playdemo line.

---

## 5. File-by-file patch inventory (commit `653c901`)

### 5.1 `src/CS2Clipper.Core/Config/AppSettings.cs` (modified)
Added two settings (JSON round-trip `Clone()` picks them up automatically):
- `keep_cs2_open` (bool, **default true**) - master switch for persistent sessions.
- `session_idle_minutes` (int, **default 30**) - idle auto-close timer, clamped 1–1440 at use.

### 5.2 `src/CS2Clipper.Core/Recording/RenderSessionManager.cs` (NEW, 598 lines)
The core of the feature. Owns: `Process? _proc`, `VConsoleClient? _vc`, `SafeConfigGuard? _cfgGuard`, session metadata (`_csgoDir`, `_cs2Exe`, `_cfgDir`, `_ffmpeg`, `_demoRel`, `_sourceDemo`, `_copiedDemo`, `_movieDir`, `_conlogPath`, `_graphicsPreset`, `_rw/_rh`, `_supportsRange`, `_takeCounter`), `_recording`, `_lastActiveUtc`, `_idleMinutes`, `_idleTimer`.

Public/internal surface:
- `SessionTakeContext` record - everything the monitor loop needs for one take: `Proc, Vc, RawMp4, MovieDir, ConlogPath, CfgPath, ExpectedSkipTick, SupportsRange, LiveCmds, SlotIdx, LaunchedFresh, VcCursorStart`.
- `BeginTakeAsync(h, s, csgoDir, cs2Exe, cfgDir, ffmpeg, rw, rh, log, ct)` - gated by `SemaphoreSlim _takeGate`; decides reuse vs recycle via `IsCompatibleLocked` (build dir + rw/rh + graphics preset + **source demo path**, all case-insensitive); sets `_recording`, arms idle timer.
- `ExecTakeAsync` (reuse path) - captures `vc.LineCount` into `VcCursorStart` **before** sending `demo_resume` + `exec ace_render_takeN.cfg`; deletes/recreates `movie_ace_tmp`; writes the take cfg from current settings; increments `_takeCounter`.
- `LaunchFreshAsync` (recycle/fresh path) - `SafeConfigGuard.Backup()` + `ApplyVideoOverrides` + demo copy (if outside csgo dir) + cfg write + process launch (`-steam -insecure -novid -vconsole -windowed -noborder -w -h -condebug +exec ace_render_tmp.cfg`) + VConsole connect (35 s). **Wrapped in an outer try/catch that undoes everything on failure** (kill proc, dispose vc, `TryRestore`, delete cfg + copied demo, dispose guard) - see Bug 2.
- `BuildTakeCfg(...)` (internal static) - builds one take's cfg: `BuildConvarList(s)` + `demo_quitafterplayback` + `host_framerate` + playdemo line (`start=/end=` only when range-capable). Unit-tested.
- `CompleteTakeAsync(ctx, h, s, demoRenderFrames, workDir, log, ct)` - `WaitForPlayableMp4Async` → probe → trimS/timeline (same formulas as single-take) → move raw to `workDir\clip_raw.mp4` → `_recording = false`, re-arm idle timer → push CS2 window behind. **No demo_gototick/demo_pause rollback** (after `disconnect` no demo is loaded; CS2 sits at the main menu and the next take's playdemo is the rollback) - see Bug 6.
- `WaitForPlayableMp4Async(ffmpeg, path, vc, log, ct, timeout=90s)` (internal static) - polls `DiscordCompressor.ProbeDurationAndFpsAsync` every 500 ms until the MP4 has a readable duration (moov atom present); **re-sends `disconnect` every 4 s**; returns false on timeout → caller throws (fail loud, never encode a corrupt raw).
- `WaitForFileStableAsync` (internal static) - size-stability wait, retained for other callers; **not** sufficient for finalization (see Bug 5).
- `CloseAsync(reason, log)` - snapshot state under lock, clear it, then `disconnect` → `quit` → wait 10 s → `KillAndWait` → `vc.Dispose` → `guard.TryRestore()` (logs error if unverified, retains backup) → delete `ace_render_*.cfg`, console.log, copied demo, movie dir → dispose guard.
- `IsCompatible(...)` (internal static) - pure function over session fields vs requested fields; unit-tested including the demo-identity requirement.
- Idle timer - `ArmIdleTimerLocked` computes `due = idle − (now − _lastActiveUtc)` (min 1 s); the callback **re-arms** when it fires mid-take or early (see Bug 3); on expiry calls `CloseAsync("idle timeout")`.
- `HasActiveSession` / `ProcessId` / `SessionDemoDescription` / `IsRecording` / `OwnsProcess(pid)` - all lock-guarded; `OwnsProcess` is what lets `IsForeignCs2Running()` exempt our own session.

### 5.3 `src/CS2Clipper.Core/Win32/SteamEnvironment.cs` (modified)
Added `GetCs2ProcessIds()` - enumerates running cs2 process IDs (used by `IsForeignCs2Running`).

### 5.4 `src/CS2Clipper.Core/Recording/VConsoleClient.cs` (modified)
Added `LineCount` property (lock-protected `_lines.Count`). Required so a re-take can start its monitor cursor at the right position (see Bug 7). Wire protocol reference: 12-byte header `CMND`/`PRNT` + version u16 BE + flags u16 + total length u16 BE + flags u16, then UTF-8 payload NUL-terminated; port 127.0.0.1:29000.

### 5.5 `src/CS2Clipper.Core/Recording/ClipRecorderService.cs` (modified, largest diff)
- Constructor takes optional `RenderSessionManager? sessions = null` (5th param).
- New passthroughs: `HasOpenSession`, `OpenSessionProcessId`, `OpenSessionDemo`, `CloseOpenSessionAsync(reason, log)`, `IsForeignCs2Running()` (true if any cs2 PID is not owned by the session).
- `CaptureRawFromCs2Async(...)` gained `RenderSessionManager? session = null` (last param). Session branches:
  - pre-loop side effects (demo copy, cfg write, movie dir, `SafeConfigGuard`) guarded `if (session == null)` - the session owns those;
  - attempt loop: session branch calls `session.BeginTakeAsync(...)` (attempt 2 closes the session first, then fresh launch); single-take branch unchanged;
  - **monitor cursor**: `int cursor = session != null ? takeCtx!.VcCursorStart : 0;` (Bug 7 fix);
  - range end: on "Demo playback finished" → `vc.SendCommand("disconnect")` + `takeEnded = true` (was `endmovie`);
  - legacy end-tick: session branch sends `disconnect` + `takeEnded = true` (single-take still sends `disconnect`+`quit`);
  - kill sites in the loop guarded `if (session == null)` (never kill the persistent process from the loop; the catch closes the session instead);
  - post-loop: `if (session != null && takeEnded) break;` before the raw-file-exists check (a still-growing file must not be misread as a crashed take);
  - success: `session.CompleteTakeAsync(takeCtx, h, s, demoRenderFrames, workDir, log, ct)` returns `(rawPath, trimS, timelineStartTick)`;
  - catch: `session.CloseAsync($"take failed: {ex.Message}")` before propagating;
  - finally: single-take cleanup guarded `if (session == null)`.
- Call site in `CaptureAndEncodeAsync`: `CaptureRawFromCs2Async(..., s.KeepCs2Open ? _sessions : null)`.

### 5.6 `src/CS2Clipper.Core/Recording/RenderQueueService.cs` (modified)
- `IsCs2RunningSafe()` is now an instance method delegating to `_recorder.IsForeignCs2Running()` (try/catch → true on error).
- Passthroughs: `HasOpenSession`, `OpenSessionProcessId`, `CloseOpenSessionAsync`, `IsForeignCs2Running()`. (`IsRunning` already existed - do not re-add.)
- `RenderQueueSnapshot` gained `[JsonPropertyName("session_open")] bool SessionOpen`, `("session_demo") string? SessionDemo`, `("session_pid") int? SessionPid`, populated in `GetSnapshot()` from the recorder.

### 5.7 `src/CS2Clipper.App/Services/RenderService.cs` (modified)
- `StartAsync`: computes `ownSessionOpen = bundle.Queue.HasOpenSession && !bundle.Queue.IsForeignCs2Running()`; the up-front `IsCs2Running()` check is skipped when our own session is open (unless `allow_close_cs2` was passed, in which case the session is closed first, then `SteamEnvironment.CloseCs2Async()`). This is what stops the "CS2 is running" modal from appearing on every re-take.
- `Cancel()` → **`CancelAsync()`**: cancels the queue; when no batch is running and a session is open, also closes the session; returns `{ cancelled, session_closed }`.

### 5.8 `src/CS2Clipper.App/IpcBridge.cs` (modified)
`"render.cancel" => await _render.CancelAsync(),` (was sync `_render.Cancel()`).

### 5.9 `src/CS2Clipper.App/Services/AppServiceRegistry.cs` (modified)
- `private readonly RenderSessionManager _renderSessions = new();` - **registry-level field** so the session survives settings-save bundle swaps (`ReplaceBundleLocked` must NOT close it).
- Passed into `new ClipRecorderService(Dependencies, Ledger, router, pool.DemosDir, _renderSessions)` in `CreateServicesBundle`.
- `DisposeCoreAsync`: after `Task.WhenAll(pending)` (workers + queue/fetcher/guided cancels), awaits `svc.Queue.Completion` capped at 20 s, **then** `_renderSessions.CloseAsync("app shutdown", ...)` - sequenced, not parallel (Bug 4). The whole block sits in a try whose `finally` disposes Steam/Ledger/startup CTS (mind the try/finally structure if editing here - an earlier edit of mine briefly orphaned a `finally`).

### 5.10 `src/CS2Clipper.App/wwwroot/index.html` (modified)
- Settings fieldset: `cfg-keep_cs2_open` checkbox ("Keep CS2 open after rendering (instant re-takes…)") + `cfg-session_idle_minutes` number input (1–240).
- Render bar idle div: `session-note` span + `btn-close-session` button ("Close CS2", initially `hidden`).

### 5.11 `src/CS2Clipper.App/wwwroot/app.js` (modified)
- `SETTING_KEYS` += `"keep_cs2_open", "session_idle_minutes"`; `collectSettingsForm` parses `session_idle_minutes` as int.
- `pollRenderOnce`: writes the session note (`CS2 kept open (pid N - demo) - change settings and Render again for an instant re-take (no relaunch).`); toggles `btn-close-session` visibility; `showActive = st.running || (!st.session_open && jobs && state.wasRendering)` - **when a session is open and no batch runs, the IDLE bar is shown** so "Render Selected" stays one click away (Bug 8); finish toast "Render finished - CS2 kept open for an instant re-take."; else-branch calls `updateRenderBar()` so the bar hides again after the session closes.
- `updateRenderBar`: keeps the bar visible when `session-note` has text even with zero selection.
- `btn-render-cancel` handler: running → `render.cancel` (cancel batch); not running → **only hides the active bar** (reverted to original behavior - it must NOT kill the session; Bug 8).
- New `btn-close-session` handler → `ipc("render.cancel")` → toast "CS2 session closed; config restored."

### 5.12 `tests/CS2Clipper.Core.Tests/RenderSessionManagerTests.cs` (NEW, 106 lines, 6 tests)
1. `SessionTakeCfg_NeverQuits_AndDisablesQuitAfterPlayback` - session cfg has `demo_quitafterplayback 0`, no ` quit`, range playdemo line with start/end.
2. `SingleTakeCfg_StillQuits_AndEnablesQuitAfterPlayback` - classic cfg unchanged (`demo_quitafterplayback 1`, `no_unique_dir quit`, no start= on legacy).
3. `TakeCfg_AppliesCurrentSettings_NotStaleOnes` - fps 240 → `host_framerate 240`, `framerate 240`, `bitrate 45`.
4. `FreshManager_HasNoActiveSession` - null/false defaults, `OwnsProcess` false.
5. `AppSettings_Clone_RoundTrips_SessionProps` - clone preserves both new props; defaults true/30.
6. `Compatibility_RequiresSameDemo_NotJustSameBuild` - same everything → true; different demo/preset/resolution/csgoDir → false; case-insensitive path match → true.

### 5.13 Docs & binary
- `CHANGELOG.md`, `ARCHITECTURE.md` - feature + fix entries.
- `dist\CS2Clipper\CS2Clipper.exe` - rebuilt Native AOT binary, SHA-256 `e4cae912…b9fe3`.

---

## 6. Bug journal - what went wrong, root cause, fix

### Bug 1 - Session compatibility ignored WHICH demo was loaded (found in code review, pre-deploy)
- **Symptom (would-be):** render match A, then render match B → the re-take exec would re-record **match A** (the session's `_demoRel`), silently producing wrong clips.
- **Root cause:** `IsCompatibleLocked` checked only csgoDir/resolution/preset; `ExecTakeAsync` reuses the session's stored demo path.
- **Fix:** added `_sourceDemo` (full path of the demo the session launched with); `IsCompatible` (internal static) now requires `Matches(_sourceDemo, PathSafety.FullPath(h.DemoPath))`; `BeginTakeAsync` computes the requested source path before the lock. Unit test `Compatibility_RequiresSameDemo_NotJustSameBuild` pins it. **Live-verified:** rendering Dust2 R12 while the Inferno session was open recycled to a new PID (21320).

### Bug 2 - Config guard leak on launch failure (code review, pre-deploy)
- **Symptom (would-be):** any throw after `guard.Backup()` (demo missing, copy failure, cfg write failure, `Process.Start` failure, VConsole timeout) left the user's `cs2_video.txt` overridden with a pending backup and **no live session to restore it**.
- **Fix:** `LaunchFreshAsync` restructured: everything after `Backup()` inside one try; catch kills the half-launched process, disposes VConsole, `guard.TryRestore()`, deletes the cfg + copied demo, disposes the guard, rethrows.

### Bug 3 - Idle timer never re-armed (code review, pre-deploy)
- **Symptom (would-be):** the one-shot `Timer` fired mid-take (while `_recording`), returned early, and was never re-armed → the session would never idle-close.
- **Fix:** `ArmIdleTimerLocked` computes due time from `_lastActiveUtc`; the callback re-arms when busy or when not yet due.

### Bug 4 - App shutdown raced the render queue (code review, pre-deploy)
- **Symptom (would-be):** `DisposeCoreAsync` closed the session in parallel with `Queue.CancelAsync()` - could kill CS2 out from under a live monitor loop mid-take.
- **Fix:** shutdown now awaits all worker cancels, then `Queue.Completion` (20 s cap), **then** closes the session. **Live-verified:** app.log shows `Closing the persistent CS2 session (app shutdown)...` → `Restored original CS2 configs.` with no cs2 process left.

### Bug 5 - Raw MP4 not finalized before probe/encode (first live render)
- **Symptom:** render "succeeded" through capture, then auto-cut ffmpeg crashed: `moov atom not found … Error opening input file …\clip_raw.mp4`, exit code `-1094995529`. Timeline probe showed `rawDur=` (empty).
- **Root cause:** single-take mode gets MP4 finalization for free (the cfg ends with `quit`; process exit flushes the moov atom). Session mode ended the take with `endmovie` while the game stayed alive, and the size-stability wait (`WaitForFileStableAsync`) returned after ~750 ms of stable size - long before CS2 wrote the moov atom.
- **First fix attempt (insufficient):** `WaitForPlayableMp4Async` polling ffprobe + re-sending `endmovie` every 4 s, 90 s timeout, fail-loud. **This failed live**: after 90 s of re-sends the file never became playable.
- **Final fix:** see Bug 6 - the command itself was wrong.

### Bug 6 - `endmovie` is IGNORED by current CS2 builds (empirical experiment)
- **Experiment:** `scripts\probe_endmovie.py` launched CS2 with a no-quit recording cfg and drove VConsole directly (Python, with a **continuous PRNT reader thread** - without it CS2 stalls when the TCP buffers fill; this also explained an earlier experiment stall). Results:
  - `endmovie`: file kept **growing** (287 MB → 356 MB over 30 s), never playable. The command is a no-op in this build.
  - `disconnect`: file stopped growing and became **playable within 5 s**, process still alive. `quit` afterward also flushed (control).
- **Fix:** every session take-end path now sends `disconnect` (range: on "Demo playback finished"; legacy: at end tick); `WaitForPlayableMp4Async` re-sends `disconnect`; `CloseAsync` sends `disconnect`+`quit` (dropped the useless `endmovie`); the post-take `demo_gototick`/`demo_pause` "visual rollback" was removed (no demo is loaded after disconnect - CS2 idles at the main menu; the next take's playdemo is the rollback). Failure message updated to "playback stop did not complete".
- **Live-verified:** take logs show `Reached end tick 51157 - finalizing MP4...` → `Raw capture finalized (moov atom present) - probing timeline...` → `Timeline probe: rawDur=67.89s …` → encode → [OK].

### Bug 7 - Re-take monitor re-processed the previous take's VConsole history (second live render)
- **Symptom:** in-batch re-take (job 2, xray) failed after 92 s: `The raw capture 'take2_raw.mp4' was not finalized by CS2 within the timeout`. The render log contained **negative timestamps** (`[-314.6s]`, `[-101.9s]`).
- **Root cause:** the monitor loop started at `cursor = 0` on the **reused** `VConsoleClient`, whose buffer still held all of take 1's lines. Take 1's old `Demo playback finished` line spuriously fired the session disconnect handler during take 2's demo load, aborting take 2's `startmovie` before recording began - so `take2_raw.mp4` was never written. (Negative timestamps = old lines with timestamps before the take-2 monitor's `t0`.)
- **Fix:** `VConsoleClient.LineCount` property; `SessionTakeContext.VcCursorStart` captured in `ExecTakeAsync` **before** `demo_resume`/`exec` are sent (so no take-2 lines are skipped either); monitor cursor = `takeCtx.VcCursorStart` for session takes, `0` for fresh launches (new client, empty buffer - same as the classic path).
- **Live-verified:** the 4-variant batch ran 4 sequential takes on one PID with all jobs [OK].

### Bug 8 - UI flow fought the feature (found via my own test script)
- **Symptom:** the pre-existing `render.ps1` automation clicked the render bar's **Close** button before each render; Close was wired (by me, initially) to kill the idle session → the next render relaunched CS2 (new PID). Additionally, while a session was open the **active** bar stayed visible, hiding the "Render Selected" button - the user could not actually start a re-take without clicking Close first.
- **Fix:** `btn-render-cancel` (not running) reverts to its original job - hide the active bar only. Session closing moved to an explicit **Close CS2** button (`btn-close-session`) in the idle bar. `pollRenderOnce` now shows the **idle** bar (Render Selected + session note + Close CS2) whenever a session is open and no batch runs.
- **Live-verified:** after each batch the idle bar showed `CS2 kept open (pid N - demo)`, `Close CS2`, and `Render Selected`; the 4-variant batch and all re-takes were started with zero Close clicks.

### Bug 9 - Self-inflicted config corruption during manual experimentation (environment)
- **What happened:** my standalone `probe_endmovie.py` experiment launched CS2 at 1280x720 **without** the app's SafeConfigGuard; CS2 persisted 1280x720 into the user's `cs2_video.txt` on quit. My first restore attempt used PowerShell `-replace` with `"\t"` - PowerShell does **not** interpret `\t`, so literal backslash-t text was written into the file; CS2 then rewrote parts of it (1280x1024), and the app parsed the garbage and launched a render at 1280x1024.
- **Fix:** rewrote `cs2_video.txt` cleanly via Python with **real tabs + CRLF**, restoring the original 1920x1440 (verified with `cat -A` showing `^I` tabs); app status returned to `player (11 demos, 1920x1440)`.
- **Lesson for the next agent:** any manual CS2 launch must back up `cs2_video.txt` (and the other `SafeConfigGuard.TrackedFiles`) first, or better: do experiments through the app. Never edit Valve keyvalues files with PowerShell `\t` escapes.

### Non-bug: config-restore unit tests fail while CS2 is running
`SafeConfigGuard_Restores_Content_And_ReadOnly_Flag` (and one related test) failed during the session because `TryRestore()` deliberately refuses while **any** CS2 process is alive (a live game could rewrite the files). Environmental, by design - the suite passes 191/191 whenever no CS2 process is up. Do not "fix" this by weakening the guard.

---

## 7. Verification evidence log (all through the actual app UI)

### 7.1 Three takes, one process (revision-1 objective)
- Take 1 (Live): launched CS2 **PID 28416** (20:38:55); [OK] 317s; output `…_tight_copy7.mp4`.
- Take 2 (Live re-take) + Take 3 (X-Ray): same batch, same **PID 28416** (StartTime unchanged at 20:47/20:52/20:57 checks); outputs `…_copy8.mp4`, `…_xray.mp4`.
- All three: ffprobe clean (h264 1920x1080@60 + aac, ~30 s, ~89 MB) + **full decode exit 0**.
- SSIM: live-vs-xray **0.757** (setting change applied) vs live-vs-live-retake **0.919** (same settings).

### 7.2 Four-variant batch, one process (revision-2 objective)
- Batch: Live + X-Ray + Cine + Frag on Inferno R7; CS2 **PID 12652** (21:19:03) unchanged across checks at 21:19/21:24/21:29/21:34/21:39.
- Job pills: `[OK] live 366s`, `[OK] xray 196s` (re-take speedup visible), `[OK] cinematic 321s`, fragmovie completed; idle bar returned with `CS2 kept open (pid 12652 - replays/match730_003811040645573771560_0820076835_390.dem)`.
- Outputs `…_copy10.mp4` (live), `…_copy2_xray.mp4`, `…_cinematic.mp4`, `…_fragmovie.mp4` - all **full-decode exit 0** (re-verified at handover).
- Pairwise SSIM: live/xray 0.728, live/cinematic 0.725, cinematic/fragmovie 0.828, xray/fragmovie 0.673 - every variant visibly distinct.

### 7.3 Safety paths
- **Different demo recycles:** Dust2 R12 render while the Inferno session (PID 28416) was open → old session closed, **new PID 21320**, session note switched to the Dust2 demo; output `dust2_…_copy5.mp4` decode exit 0.
- **Close CS2 button:** clicked → `cs2 processes remaining: NONE`, button + note cleared, `cs2_video.txt` intact at 1920x1440 with real tabs.
- **App shutdown:** app.log `Closing the persistent CS2 session (app shutdown)...` → `Restored original CS2 configs.`; no processes left.
- **Setting OFF regression:** `keep_cs2_open: false` → render [OK] 333s, "Batch render complete." with **no** kept-open suffix, no cs2 process afterward, output `…_copy9.mp4`. Setting re-enabled afterwards (`"keep_cs2_open": true` in settings.json).
- **Fail-loud path:** before the disconnect fix, a take that could not finalize was rejected with a clear error instead of encoding a corrupt file (app.log `Render failed … take1_raw.mp4 was not finalized …`).

### 7.4 Test suite
`dotnet test` at handover: **Passed 42/42 (App) + 149/149 (Core) = 191/191**, 0 warnings on build. Run tests only when no CS2 process is up (see Bug note in §6).

---

## 8. Build, publish, install procedure (exact)

```bash
# 1. Build + test (Git Bash)
cd <repo-root>/CS2ClipperNet
dotnet build src/CS2Clipper.App/CS2Clipper.App.csproj --nologo -v q
dotnet test --nologo -v q        # expect 42 + 149 passing; run with NO cs2 process up

# 2. AOT publish (~50 s incremental) - via the existing bat (sets vswhere PATH + vcvarsall)
cmd //c <temp>/publish.bat
#    output: dist\CS2Clipper-depotfix\ ; watch for PUBLISH_EXIT=0

# 3. Close the running app (WM_CLOSE), wait, verify no CS2Clipper/cs2 processes
powershell -NoProfile -File <temp>/close-app.ps1

# 4. Backup + install + relaunch
cd <repo-root>/CS2ClipperNet/dist
cp CS2Clipper/CS2Clipper.exe <temp>/backup/CS2Clipper.exe.<tag>.bak
cp CS2Clipper-depotfix/CS2Clipper.exe CS2Clipper/CS2Clipper.exe
sha256sum CS2Clipper/CS2Clipper.exe
cmd //c "cd /d <repo-root>\CS2ClipperNet\dist\CS2Clipper && start "" CS2Clipper.exe"
```

Notes:
- `tools.process.start` runs via MSYS bash: `/c` gets path-mangled - use `cmd //c C:/path/file.bat` with forward slashes.
- The publish bat calls `vcvarsall.bat` from `C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\` and needs the vswhere PATH fix already present in the bat.
- After relaunch the app re-parses demos on startup (~1–2 min; watch `Demos (0)` → `Demos (19)` in the UI before automating).

---

## 9. UI automation & monitoring cookbook (scripts in `…\Temp\cs2-batch-20261219\scripts\`)

- `UiApp.psm1` - `Get-AppWindow`, `Get-AllUi`, `Find-UiById`, `Invoke-Ui` (InvokePattern works without focus), `Select-Highlight`, `Start-SelectedRender`, `Read-UiText`.
- **Window handling:** something else on this machine periodically minimizes/covers the app (another AI agent - HermesAgent - runs here; do not interfere with its windows). Restore with `ShowWindow(hwnd, 9)` + `SetForegroundWindow` before clicking; negative coordinates = minimized.
- **WebView2 UIA quirks:** the Document element's Name sometimes exposes the whole page text, sometimes only `CS2 Clipper`. Highlight rows are `ControlType.DataItem` with names like `Inferno R7 03-28 00:38 LIVE TIGHT`. Render-bar text is best read via `TextPattern.DocumentRange.GetText(-1)` on elements under `render-bar` (`inspect-render.ps1` does this). Selecting a variant **re-renders the row** - re-find elements after every click.
- `render2.ps1` - select row+variant and click Render Selected **without** touching the Close button (use this, not the older `render.ps1`, for session work).
- `render-multivariant.ps1` - selects X-Ray+Cine+Frag on one row (re-finds elements per click) and renders one batch; dismisses a finished batch's active bar first (Close now only hides the bar).
- `inspect-render.ps1` - dumps render-bar texts/buttons (job pills, status line, session note).
- `read-batch-log.ps1` / `read-full-log.ps1` - read the render log `<pre>` via TextPattern (must toggle `btn-toggle-logs` first; the log element is inside the active bar, which is hidden while the idle bar shows).
- `click-close-session.ps1`, `check-session-settings.ps1`, `disable-keep-open.ps1` / `enable-keep-open.ps1` - session UI checks.
- `probe_endmovie.py` - the VConsole experiment harness (Python; **keep the continuous reader thread**). Reuse it for any future engine-command experiments, and back up `cs2_video.txt` first.
- `verify_clip.py` - ffprobe + full decode + SHA + contact sheet for outputs.
- Monitoring pattern that worked: `sleep` in bash + `Get-Process cs2 | Select Id,StartTime` (track **StartTime**, not just PID - cs2.exe can spawn transient child processes) + `inspect-render.ps1` for job pills.

---

## 10. Known limitations & unverified paths (honest list)

1. **Range-capable builds (`SupportsPlaydemoRange == true`) were not live-verified with sessions.** The live install (Beta 1.41.4.1, proto 14141) is legacy-seek only, so all live verification used the legacy path. The range path sends `disconnect` on "Demo playback finished" and should finalize the same way, but this needs one verification render on a range-capable anchor (e.g. `live_14202` / branch_1.42.0.1) before trusting it.
2. **Idle-timeout auto-close was not live-verified** (would need a 30-min wait or a 1-minute `session_idle_minutes` setting). The re-arm logic is unit-reviewed but not exercised live.
3. **Slowmo (`0.5x`, ReusesRawCapture) with sessions** was not explicitly re-verified this session; the raw-reuse logic was not modified, but a live check is advisable.
4. **Hype compose with an open session** was not explicitly re-verified; it flows through the same queue/recorder, so it should inherit session behavior.
5. **Legacy trimS remains the 4.0 s fallback** (no render-frames line before the end-tick disconnect) - identical to the pre-existing single-take legacy behavior; not a regression, but the timeline sidecar origin is correspondingly less precise on legacy.
6. `render.ps1` (the oldest script) still clicks Close before rendering - harmless now (Close only hides the bar), but prefer `render2.ps1`.
7. ~48 GB of old quarantined staging dirs remain in `<archive_root>\staging\` (flagged to the user earlier; not cleaned - ask before deleting).
8. Background auto-snapshot acquisition logs warnings while Steam is mid-update (`Steam is updating CS2…`, delta SHA mismatches on `change.vpk`) - pre-existing, fails safe, unrelated to rendering.

## 11. Suggested next steps for Gemini Helium

1. Verify a **range-capable** session take (anchor `live_14202` or `branch_1.42.0.1`) end-to-end, including the timeline sidecar origin for Collage.
2. Live-verify the **idle timeout** with `session_idle_minutes = 1`.
3. Live-verify **slowmo** and one **Hype compose** while a session is open.
4. Consider surfacing session state in the Hype tab and the render estimate bar (variants now re-use one process, so multi-variant batches are much cheaper than the old estimate assumes).
5. If touching `DisposeCoreAsync`, preserve the try/finally structure (Steam/Ledger disposal lives in the `finally`).
6. Keep the trust rules: never trust client-echoed render fields; rebuild per-take cfg from server-side settings; keep `IsCompatible` including the demo identity.

## 12. Security/privacy notes

- Steam Web API key, share codes, and auth codes were provided in the original goal text - **do not copy them into documents, logs, or commits**. Auth state lives in the app's own storage (`…\AppData\Local\CS2Clipper\` and DepotDownloader isolated storage); QR login is the fallback.
- The app's standing rule holds: browser-supplied paths/ticks/identities are never trusted; everything is re-resolved server-side.

---

## 13. Session statistics

- This goal (persistent render sessions): 458,597 tokens, 8,495 s active (~2 h 21 min), goal revisions 1→3, marked complete.
- Prior goal (Inferno R7 fix, 14/14 batch, demo-grab, Auto Delta, newest update, Hype): 6,574,069 tokens, completed earlier the same day (commits `4c7e999`, `daf9db8`, `e851f2b`, `7f22d79`).
- This handover's code: commit `653c901` (15 files, +1056/−111), binary SHA-256 `e4cae9124a435faf26f24387a2e21079b734d6fac8dca49f517f3d7b809b9fe3`.
