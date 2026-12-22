/* ==================== SETTINGS ==================== */
const SETTING_KEYS = [
  "graphics_preset", "fps", "blur_output_fps", "render_res", "stretch", "quality", "discord_mb", "gpu_encode", "background_cs2",
  "blur", "blur_amount", "blur_interp_fps", "blur_block_size", "blur_weighting", "blur_interpolate",
  "lead_sec", "tail_sec", "radar", "hud", "overhead_mode", "flash_opacity",
  "trueview", "show_trueview_badge", "xray", "win_panel", "real_names",
  "real_avatars", "match_crosshair", "show_loadout", "show_chat", "show_build_info", "team_hud_color", "mute_music",
  "output_dir", "csgo_dir_override", "archive_root", "proxy_url",
  "keep_min_kills", "keep_clutch_1vx", "keep_min_score", "delete_demo_after_render", "vault_instead_of_delete", "include_warmup",
  "loudnorm", "smart_trim", "auto_cut_dead_time", "auto_snapshot_live",
  "keep_cs2_open", "session_idle_minutes",
  "auto_sync_enabled", "auto_sync_interval_minutes", "launch_on_boot",
  "gsi_enabled", "gsi_port", "discord_webhook_max_mb", "discord_webhook_auto_post",
];

function renderGsiStatus(gsi) {
  const el = $("gsi-status-label");
  if (!el) return;
  if (!gsi || !gsi.running) {
    el.textContent = gsi?.error ? `Error: ${gsi.error}` : "Off";
    return;
  }
  if (gsi.error) {
    el.textContent = `:${gsi.port} (${gsi.error})`;
    return;
  }
  if (gsi.last_heartbeat_utc) {
    const map = gsi.current_map || "menu";
    const phase = gsi.current_phase ? ` (${gsi.current_phase})` : "";
    el.textContent = `Live · ${map}${phase}`;
  } else {
    el.textContent = gsi.config_installed ? `Listening on 127.0.0.1:${gsi.port}` : `:${gsi.port} (config not installed)`;
  }
}

async function refreshGsiStatus() {
  try {
    const gsi = await ipc("gsi.status");
    renderGsiStatus(gsi);
  } catch { }
}

function syncDependentSettings() {
  const blurOn = $("cfg-blur").checked;
  $("blur-dependent-group").classList.toggle("is-disabled", !blurOn);
  $("blur-dependent-group").querySelectorAll("input, select").forEach((el) => { el.disabled = !blurOn; });

  const keepOpen = $("cfg-keep_cs2_open").checked;
  $("row-idle-minutes").classList.toggle("is-disabled", !keepOpen);
  $("cfg-session_idle_minutes").disabled = !keepOpen;

  const autoSyncOn = $("cfg-auto_sync_enabled").checked;
  $("row-sync-interval").classList.toggle("is-disabled", !autoSyncOn);
  $("cfg-auto_sync_interval_minutes").disabled = !autoSyncOn;

  const gsiOn = $("cfg-gsi_enabled").checked;
  $("row-gsi-port").classList.toggle("is-disabled", !gsiOn);
  $("cfg-gsi_port").disabled = !gsiOn;
}

function updateSettingsDirty() {
  if (!state.settingsSnapshot) return;
  const dirty = JSON.stringify(collectSettingsForm()) !== state.settingsSnapshot;
  $("settings-dirty-pill").classList.toggle("hidden", !dirty);
}

function populateSettingsForm(s) {
  if (!s) return;
  for (const k of SETTING_KEYS) {
    const el = $(`cfg-${k}`);
    if (!el) continue;
    if (el.type === "checkbox") el.checked = Boolean(s[k]);
    else el.value = String(s[k] ?? "");
  }
  $("val-quality").textContent = String(s.quality);
  $("val-blur_amount").textContent = Number(s.blur_amount).toFixed(2);
  $("val-flash_opacity").textContent = Number(s.flash_opacity).toFixed(2);
  syncDependentSettings();
  state.settingsSnapshot = JSON.stringify(collectSettingsForm());
  $("settings-dirty-pill").classList.add("hidden");
}

function collectSettingsForm() {
  const out = {};
  const saved = state.status?.settings || {};
  for (const k of SETTING_KEYS) {
    const el = $(`cfg-${k}`);
    if (!el) continue;
    if (el.type === "checkbox") out[k] = el.checked;
    else if (["fps", "blur_output_fps", "quality", "discord_mb", "blur_interp_fps", "blur_block_size", "overhead_mode", "keep_min_kills", "keep_clutch_1vx", "keep_min_score", "session_idle_minutes", "auto_sync_interval_minutes", "gsi_port", "discord_webhook_max_mb"].includes(k)) {
      const n = parseInt(el.value, 10);
      out[k] = Number.isFinite(n) ? n : (saved[k] ?? 0);
    }
    else if (["blur_amount", "flash_opacity", "lead_sec", "tail_sec"].includes(k)) {
      const f = parseFloat(el.value);
      out[k] = Number.isFinite(f) ? f : (saved[k] ?? 0);
    }
    else out[k] = el.value;
  }
  return out;
}

function bindEvents() {
  // Top-edge & top-corner frameless resize handles
  $("resize-top").addEventListener("mousedown", (e) => { if (e.button === 0) ipc("window.dragTop"); });
  $("resize-tl").addEventListener("mousedown", (e) => { if (e.button === 0) ipc("window.dragTopLeft"); });
  $("resize-tr").addEventListener("mousedown", (e) => { if (e.button === 0) ipc("window.dragTopRight"); });

  // Open external https:// and steam:// links via system default browser / Steam client
  document.addEventListener("click", (e) => {
    const link = e.target && e.target.closest ? e.target.closest("[data-open-url]") : null;
    if (!link) return;
    e.preventDefault();
    ipc("shell.openUrl", { url: link.dataset.openUrl }).catch((err) => toast(err.message, 4000, "err"));
  });

  // Custom frameless titlebar: drag, double-click maximize, window controls
  const titlebar = $("titlebar");
  const isInteractiveTopbar = (target) => target && target.closest && target.closest("button, input, select, a, .win-controls, .env-pill");
  titlebar.addEventListener("mousedown", (e) => {
    if (e.button !== 0 || e.detail !== 1 || isInteractiveTopbar(e.target)) return;
    ipc("window.drag");
  });
  if (typeof ResizeObserver !== "undefined") {
    new ResizeObserver(() => {
      const bar = $("render-bar");
      const scroller = $("main-scroll");
      if (!bar || !scroller) return;
      scroller.style.paddingBottom = bar.classList.contains("hidden")
        ? "24px"
        : `${Math.max(86, bar.offsetHeight + 24)}px`;
    }).observe($("render-bar"));
  }
  titlebar.addEventListener("dblclick", (e) => {
    if (isInteractiveTopbar(e.target)) return;
    ipc("window.toggleMaximize");
  });
  $("btn-win-tray").addEventListener("click", () => ipc("window.minimizeToTray"));
  $("btn-win-min").addEventListener("click", () => ipc("window.minimize"));
  $("btn-win-max").addEventListener("click", () => ipc("window.toggleMaximize"));
  $("btn-win-close").addEventListener("click", () => ipc("window.close"));

  // Single delegated handler for every dynamically rendered action button.
  // Untrusted values (paths, branch names) travel via data-* attributes, never
  // interpolated into JS source, so quotes/backslashes cannot break or inject.
  document.addEventListener("click", (e) => {
    const el = e.target && e.target.closest ? e.target.closest("[data-action]") : null;
    if (!el) return;
    const d = el.dataset;
    switch (d.action) {
      case "open-cs2-steam": window.openCs2InSteam(); break;
      case "browse-csgo": window.browseCsgoDir(); break;
      case "install-dep": window.installDep(d.mode); break;
      case "delete-build": window.deleteArchivedBuild(d.csgoDir); break;
      case "remove-extra": window.removeExtraBuild(d.csgoDir, d.deleteFiles === "true"); break;
      case "auto-branch": {
        const proto = parseInt(d.protocol, 10);
        window.startAutomaticBranch(d.branchName, Number.isFinite(proto) ? proto : 0);
        break;
      }
      case "guided-branch": {
        const proto = parseInt(d.protocol, 10);
        window.startGuidedBranch(d.branchName, Number.isFinite(proto) ? proto : 0);
        break;
      }
      case "trigger-scan": window.triggerScan(); break;
      case "set-min-kills": {
        const n = parseInt(d.kills, 10);
        if (Number.isFinite(n)) window.setMinKills(n);
        break;
      }
      case "reset-filters": window.resetFilters(); break;
      case "vault-restore": window.restoreVaultDemo(d.matchId); break;
      case "vault-ledger": {
        const proto = parseInt(d.protocol, 10);
        window.vaultMatchDemo(d.matchId, d.demoPath, Number.isFinite(proto) ? proto : 0, el);
        break;
      }
    }
  });

  document.querySelectorAll(".tab").forEach((btn) => {
    btn.addEventListener("click", () => {
      document.querySelectorAll(".tab").forEach((b) => { b.classList.remove("active"); b.setAttribute("aria-selected", "false"); });
      document.querySelectorAll(".view").forEach((v) => v.classList.remove("active"));
      btn.classList.add("active");
      btn.setAttribute("aria-selected", "true");
      $(`view-${btn.dataset.tab}`).classList.add("active");
      if (btn.dataset.tab === "clips") refreshClips();
      else unloadClipVideo();
      if (btn.dataset.tab === "packs") { refreshPacks(); refreshVault(); refreshLedger(); }
      if (btn.dataset.tab === "settings") refreshGsiStatus();
    });
  });

  $("toast").addEventListener("click", () => $("toast").classList.add("hidden"));

  document.querySelectorAll("[data-close-modal]").forEach((bd) => {
    bd.addEventListener("click", () => {
      const id = bd.dataset.closeModal;
      if (id === "modal-qr") {
        stopPolling("qrPolling");
        if (state.qrCloseTimer) { clearTimeout(state.qrCloseTimer); state.qrCloseTimer = null; }
      }
      if (id === "modal-cs2") clearRenderAcquisition();
      closeModalEl(id);
    });
  });

  document.querySelectorAll(".hl-table th.sortable").forEach((th) => {
    th.addEventListener("click", () => {
      const sort = th.dataset.sort;
      if (!sort) return;
      state.sortBy = sort;
      $("sel-sort").value = sort;
      renderHighlights();
    });
  });

  $("btn-open-setup").addEventListener("click", openSetupModal);
  $("btn-warnings-pill").addEventListener("click", (e) => {
    e.stopPropagation();
    $("warnings-popover").classList.toggle("hidden");
  });
  document.addEventListener("click", (e) => {
    if (!e.target.closest("#warn-pill-wrap")) $("warnings-popover").classList.add("hidden");
  });
  $("btn-close-setup").addEventListener("click", () => closeModalEl("modal-setup"));
  $("btn-recheck-deps").addEventListener("click", async () => {
    try { await refreshStatus(false); renderDepsModal(); toast("Re-checked."); }
    catch (e) { toast(`Check failed: ${e.message}`, 4000, "err"); }
  });
  $("btn-check-updates")?.addEventListener("click", async () => {
    const out = $("update-status");
    if (!out) return;
    out.textContent = "Checking GitHub Releases...";
    try {
      const ctrl = new AbortController();
      const timer = setTimeout(() => ctrl.abort(), 8000);
      const resp = await fetch("https://api.github.com/repos/irinikoni/ClipSharp/releases/latest", { signal: ctrl.signal });
      clearTimeout(timer);
      if (!resp.ok) { out.textContent = resp.status === 404 ? "No releases published yet." : `Check failed (${resp.status}).`; return; }
      const data = await resp.json();
      const tag = String(data.tag_name || "").replace(/^v/i, "");
      if (!tag) { out.textContent = "No release tag found."; return; }
      const url = String(data.html_url || "https://github.com/irinikoni/ClipSharp/releases");
      out.innerHTML = `Latest: <a class="ext-link" href="#" data-open-url="${esc(url)}">v${esc(tag)} ↗</a>`;
    } catch {
      out.textContent = "Offline or GitHub unreachable.";
    }
  });
  $("sel-export-preset")?.addEventListener("change", async (e) => {
    const mb = parseInt(e.target.value || "0", 10);
    try {
      const saved = await ipc("settings.save", { discord_mb: Number.isFinite(mb) ? mb : 0 });
      if (saved?.settings && state.status) state.status.settings = saved.settings;
      if ($("cfg-discord_mb")) $("cfg-discord_mb").value = String(mb);
      toast(mb > 0 ? `Auto-compress copy: ${mb} MB` : "Keeping the full file only", 2200, "ok");
    } catch (err) { toast(`Couldn't save: ${err.message}`, 4000, "err"); }
  });
  $("btn-steam-qr").addEventListener("click", openQrModal);
  $("btn-close-qr").addEventListener("click", () => {
    stopPolling("qrPolling");
    if (state.qrCloseTimer) { clearTimeout(state.qrCloseTimer); state.qrCloseTimer = null; }
    closeModalEl("modal-qr");
  });
  $("btn-steam-logout").addEventListener("click", async () => {
    try { await ipc("steam.logout"); await refreshStatus(false); toast("Signed out."); }
    catch (e) { toast(`Couldn't sign out: ${e.message}`, 4000, "err"); }
  });
  $("btn-save-auth").addEventListener("click", async () => {
    const pErr = proxyUrlError();
    if (pErr) { toast(pErr, 5000, "err"); $("cfg-proxy_url").focus(); return; }
    try {
      const proxyVal = $("cfg-proxy_url").value.trim();
      await ipc("steam.auth.save", {
        match_auth_code: $("sec-match_auth_code").value,
        steam_web_api_key: $("sec-steam_web_api_key").value,
        proxy_url: proxyVal,
      });
      $("sec-match_auth_code").value = "";
      $("sec-steam_web_api_key").value = "";
      if (state.status?.settings) state.status.settings.proxy_url = proxyVal;
      await refreshStatus(false);
      toast("Sign-in saved.", 2500, "ok");
    } catch (e) { toast(`Couldn't save sign-in: ${e.message}`, 5000, "err"); }
  });

  $("btn-sync-now").addEventListener("click", startMatchSync);
  $("btn-sync-cancel").addEventListener("click", () => ipc("sync.cancel").catch((e) => toast(e.message, 4000, "err")));
  $("btn-refresh-packs").addEventListener("click", () => refreshPacks().catch((e) => toast(e.message, 4000, "err")));
  $("btn-refresh-vault").addEventListener("click", () => refreshVault().catch((e) => toast(e.message, 4000, "err")));
  $("btn-vault-bulk").addEventListener("click", () => openVaultBulkModal());
  $("btn-vault-bulk-cancel").addEventListener("click", () => closeModalEl("modal-vault-bulk"));
  $("btn-vault-bulk-confirm").addEventListener("click", () => confirmVaultBulk());
  $("btn-refresh-ledger").addEventListener("click", () => refreshLedger().catch((e) => toast(e.message, 4000, "err")));
  $("btn-snapshot-live").addEventListener("click", async () => {
    try {
      const r = await ipc("archive.snapshot.live");
      toast(r.message, 4500);
      refreshPacks().catch(() => {});
    } catch (e) { toast(`Couldn't save that version: ${e.message}`, 5000, "err"); }
  });
  $("btn-add-extra-build").addEventListener("click", async () => {
    try {
      const r = await ipc("archive.extra.add");
      if (r.added) { toast(`Added version: ${r.csgo_dir}`, 3500, "ok"); refreshPacks().catch(() => {}); }
    } catch (e) { toast(`Couldn't add the folder: ${e.message}`, 5000, "err"); }
  });
  $("btn-open-steam-cs2").addEventListener("click", () => ipc("steam.openCs2").catch((e) => toast(e.message, 4000, "err")));
  $("btn-archive-skip").addEventListener("click", () => ipc("archive.guided.skip").catch((e) => toast(e.message, 4000, "err")));
  $("btn-archive-cancel").addEventListener("click", () => ipc("archive.guided.cancel").catch((e) => toast(e.message, 4000, "err")));
  $("btn-archive-auto-confirm").addEventListener("click", async () => {
    const btn = $("btn-archive-auto-confirm");
    btn.disabled = true;
    try {
      await ipc("archive.automatic.confirm");
      btn.classList.add("hidden");
    } catch (e) {
      toast(e.message, 5000, "err");
      btn.disabled = false;
    }
  });
  $("btn-archive-auto-guided").addEventListener("click", () => {
    const row = $("archive-auto-row");
    const protocol = parseInt(row.dataset.protocol || "0", 10);
    clearRenderAcquisition();
    window.startGuidedBranch(row.dataset.branchName || "", Number.isFinite(protocol) ? protocol : 0);
    toast("Waiting for Steam to download that version.");
  });
  $("btn-archive-gc").addEventListener("click", async () => {
    try {
      const r = await ipc("archive.gc");
      toast(`Cleaned ${r.deleted_files} file(s) (${(r.reclaimed_bytes / 1e9).toFixed(2)} GB).`, 3000, "ok");
      refreshPacks().catch(() => {});
    } catch (e) { toast(`Couldn't clean up: ${e.message}`, 4000, "err"); }
  });
  $("btn-health-scan")?.addEventListener("click", () => window.scanArchiveHealth());
  $("btn-health-repair")?.addEventListener("click", () => window.repairArchiveHardlinks());
  $("btn-archive-move")?.addEventListener("click", () => window.moveArchiveSameVolume());
  $("btn-archive-move-browse")?.addEventListener("click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "archive", initial_dir: $("inp-archive-move-dst").value });
      if (res.result) $("inp-archive-move-dst").value = res.result;
    } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
  });
  $("btn-archive-move-copy")?.addEventListener("click", async () => {
    const cmd = $("archive-move-cmd")?.textContent || "";
    if (!cmd) return;
    try {
      await navigator.clipboard.writeText(cmd);
      toast("Command copied.", 2200, "ok");
    } catch { toast("Select and copy the command manually.", 3000, "err"); }
  });

  $("btn-scan").addEventListener("click", () => triggerScan().catch((e) => toast(e.message, 4000, "err")));
  $("btn-add-demo").addEventListener("click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "demo" });
      if (res.result && res.result.length) {
        const skipNote = res.skipped > 0 ? ` (${res.skipped} skipped)` : "";
        toast(`Added ${res.result.length} demo(s)${skipNote}.`, 3500, res.skipped > 0 ? "info" : "ok");
        startPolling("scanPolling", pollScanStatus, 400);
      } else if (res.skipped > 0) {
        toast(`Skipped ${res.skipped} unreadable demo file(s).`, 5000, "err");
      }
    } catch (e) { toast(`Couldn't add the demo: ${e.message}`, 4000, "err"); }
  });

  $("sel-player").addEventListener("change", (e) => { state.playerQuery = e.target.value; refetchHighlightsInstant(); });
  $("sel-min-kills").addEventListener("change", (e) => { state.minKills = parseInt(e.target.value, 10); refetchHighlightsInstant(); });
  $("sel-filter").addEventListener("change", (e) => { state.activeFilter = e.target.value; renderHighlights(); });
  $("sel-sort").addEventListener("change", (e) => { state.sortBy = e.target.value; renderHighlights(); });
  $("inp-search").addEventListener("input", (e) => { state.searchQuery = e.target.value; renderHighlights(); });
  $("chk-all").addEventListener("change", (e) => {
    for (const h of getFilteredHighlights()) { if (e.target.checked) { if (!state.selected.has(h.id)) state.selected.set(h.id, new Set(["live"])); } else state.selected.delete(h.id); }
    renderHighlights();
  });
  $("btn-select-top5").addEventListener("click", () => { state.selected.clear(); for (const h of getFilteredHighlights().slice(0, 5)) state.selected.set(h.id, new Set(["live"])); renderHighlights(); });
  $("btn-select-top5-vars").addEventListener("click", () => { state.selected.clear(); for (const h of getFilteredHighlights().slice(0, 5)) state.selected.set(h.id, new Set(h.suggested_variants || ["live"])); renderHighlights(); });
  $("btn-clear-sel").addEventListener("click", () => { state.selected.clear(); renderHighlights(); });

  $("highlights-list").addEventListener("click", (e) => {
    const coachBtn = e.target.closest("[data-open-coach]");
    if (coachBtn) {
      e.preventDefault();
      e.stopPropagation();
      const mid = coachBtn.dataset.openCoach || "";
      ipc("suite.open_coach", { match_id: mid }).then((res) => {
        if (res?.action === "github") toast("CoachSharp isn't installed, so its GitHub page is open.", 3200);
        else toast("Opened match in CoachSharp.", 2500, "ok");
      }).catch((err) => toast(`CoachSharp error: ${err.message}`, 4000, "err"));
      return;
    }
    const vaultBtn = e.target.closest("[data-vault-match]");
    if (vaultBtn) {
      e.preventDefault();
      e.stopPropagation();
      const proto = parseInt(vaultBtn.dataset.vaultProto || "0", 10);
      window.vaultMatchDemo(vaultBtn.dataset.vaultMatch || "", vaultBtn.dataset.vaultPath || "", Number.isFinite(proto) ? proto : 0, vaultBtn);
      return;
    }
    const nudgeBtn = e.target.closest("[data-nudge-id]");
    if (nudgeBtn) {
      e.preventDefault();
      e.stopPropagation();
      nudgeHighlight(
        nudgeBtn.dataset.nudgeId || "",
        Number(nudgeBtn.dataset.dpre || 0),
        Number(nudgeBtn.dataset.dpost || 0),
        nudgeBtn.dataset.nudgeReset === "1"
      );
      return;
    }
    const chk = e.target.closest("[data-check]");
    if (chk) { toggleHighlight(chk.dataset.check, chk.checked); return; }
    const vb = e.target.closest(".var-btn");
    if (vb) { toggleVariant(vb.dataset.hid, vb.dataset.vid); return; }
    const tl = e.target.closest("[data-tl]");
    if (tl) { const id = tl.dataset.tl; if (state.expanded.has(id)) state.expanded.delete(id); else state.expanded.add(id); renderHighlights(); return; }
    const row = e.target.closest("tr.hl-row");
    if (row && row.dataset.rowId) toggleHighlight(row.dataset.rowId);
  });

  $("btn-render-start").addEventListener("click", () => startRender(false));
  $("btn-cs2-cancel").addEventListener("click", () => {
    clearRenderAcquisition();
    closeModalEl("modal-cs2");
  });
  $("btn-cs2-close-and-go").addEventListener("click", () => {
    if (state.retryAwaitingCs2) retryFailedRenders(true);
    else startRender(true, true);
  });
  $("btn-toggle-logs").addEventListener("click", () => $("render-logs").classList.toggle("hidden"));
  $("btn-render-retry").addEventListener("click", () => retryFailedRenders(false));
  $("btn-render-cancel").addEventListener("click", async () => {
    try {
      const st = await ipc("render.status");
      if (st.running) { await ipc("render.cancel"); toast("Cancelling..."); }
      else { state.wasRendering = false; $("render-bar-active").classList.add("hidden"); updateRenderBar(); }
    } catch (e) { toast(`Couldn't cancel: ${e.message}`, 4000, "err"); }
  });
  $("btn-close-session").addEventListener("click", async () => {
    try {
      const r = await ipc("render.cancel");
      $("session-note").textContent = "";
      $("btn-close-session").classList.add("hidden");
      stopPolling("renderPolling");
      toast(r.session_closed ? "CS2 closed and your settings are restored." : "ClipSharp has no CS2 open.");
      updateRenderBar();
    } catch (e) { toast(`Couldn't close CS2: ${e.message}`, 4000, "err"); }
  });

  $("inp-clip-search").addEventListener("input", (e) => { state.clipSearch = e.target.value; renderClipsList(); });
  $("btn-refresh-clips").addEventListener("click", refreshClips);
  $("btn-open-output-folder").addEventListener("click", () => ipc("clips.openFolder", {}).catch((e) => toast(e.message, 4000, "err")));
  $("btn-reveal-clip").addEventListener("click", () => { if (state.selectedClip) ipc("clips.openFolder", { name: state.selectedClip.name }).catch((e) => toast(e.message, 4000, "err")); });
  $("btn-copy-clip").addEventListener("click", async () => {
    if (!state.selectedClip) return;
    try {
      await ipc("clips.copy", { name: state.selectedClip.name });
      toast("Copied clip to clipboard.", 2500, "ok");
    } catch (err) { toast(`Couldn't copy: ${err.message}`, 4000, "err"); }
  });
  $("btn-discord-20").addEventListener("click", () => makeDiscordCopy(20));
  $("btn-discord-50").addEventListener("click", () => makeDiscordCopy(50));
  $("btn-discord-send").addEventListener("click", async () => {
    if (!state.selectedClip) return;
    const targetName = state.selectedClip.name;
    const note = $("discord-status");
    const actionIds = ["btn-copy-clip", "btn-discord-send", "btn-discord-20", "btn-discord-50", "btn-trim-apply", "btn-delete-clip"];
    actionIds.forEach((id) => { $(id).disabled = true; });
    note.textContent = "Uploading to Discord...";
    note.classList.remove("hidden");
    try {
      const res = await ipc("clips.discordSend", { name: targetName });
      const msg = res.compressed ? `Sent to Discord (${res.size_mb} MB, auto-compressed).` : `Sent to Discord (${res.size_mb} MB).`;
      if (state.selectedClip?.name === targetName) note.textContent = msg;
      toast(msg, 3500, "ok");
    } catch (e) {
      if (state.selectedClip?.name === targetName) note.textContent = `Error: ${e.message}`;
      toast(`Discord upload failed: ${e.message}`, 5000, "err");
    } finally {
      actionIds.forEach((id) => { $(id).disabled = false; });
    }
  });
  initTrimScrubber();
  $("btn-trim-set-in").addEventListener("click", () => {
    $("inp-trim-start").value = $("clip-video").currentTime.toFixed(1);
    updateTrimScrubber();
  });
  $("btn-trim-set-out").addEventListener("click", () => {
    $("inp-trim-end").value = $("clip-video").currentTime.toFixed(1);
    updateTrimScrubber();
  });
  $("btn-trim-apply").addEventListener("click", async () => {
    if (!state.selectedClip) return;
    const btn = $("btn-trim-apply");
    btn.disabled = true;
    const s = parseFloat($("inp-trim-start").value || "0");
    const e = parseFloat($("inp-trim-end").value || String($("clip-video").duration || 0));
    try {
      const res = await ipc("clips.trim", { name: state.selectedClip.name, start_s: s, end_s: e });
      toast(`Trimmed: ${res.name}`, 3500, "ok");
      await refreshClips();
    } catch (err) { toast(`Couldn't trim: ${err.message}`, 4000, "err"); }
    finally { btn.disabled = false; }
  });
  $("btn-delete-clip").addEventListener("click", async () => {
    if (!state.selectedClip) return;
    const targetName = state.selectedClip.name;
    if (!confirm(`Delete ${targetName}?`)) return;
    unloadClipVideo();
    try {
      await ipc("clips.delete", { name: targetName });
      state.selectedClip = null;
      $("player-wrap").classList.add("hidden");
      $("player-placeholder").classList.remove("hidden");
      toast("Deleted.");
      await refreshClips();
    } catch (e) {
      toast(`Couldn't delete: ${e.message}`, 4000, "err");
      await refreshClips();
    }
  });

  // #10 Drag-and-drop .dem / .dem.bz2 onto window via WebView2 postMessageWithAdditionalObjects
  window.addEventListener("dragover", (e) => {
    e.preventDefault();
    $("drop-overlay").classList.remove("hidden");
  });
  window.addEventListener("dragleave", (e) => {
    if (e.relatedTarget === null) $("drop-overlay").classList.add("hidden");
  });
  window.addEventListener("drop", (e) => {
    e.preventDefault();
    $("drop-overlay").classList.add("hidden");
    const files = Array.from(e.dataTransfer?.files || []);
    if (files.length && window.chrome.webview.postMessageWithAdditionalObjects) {
      window.chrome.webview.postMessageWithAdditionalObjects("drop", files);
    }
  });

  // Keyboard shortcuts (Esc close modal, Space play/pause, Ctrl+F search, Delete clip)
  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      if (!$("modal-qr").classList.contains("hidden")) {
        stopPolling("qrPolling");
        if (state.qrCloseTimer) { clearTimeout(state.qrCloseTimer); state.qrCloseTimer = null; }
        closeModalEl("modal-qr");
        return;
      }
      if (!$("modal-cs2").classList.contains("hidden")) { clearRenderAcquisition(); closeModalEl("modal-cs2"); return; }
      if (!$("modal-vault-bulk").classList.contains("hidden")) { closeModalEl("modal-vault-bulk"); return; }
      if (!$("modal-setup").classList.contains("hidden")) { closeModalEl("modal-setup"); return; }
      if (!$("warnings-popover").classList.contains("hidden")) { $("warnings-popover").classList.add("hidden"); return; }
    }
    if (isAnyModalOpen()) return;
    const tag = (document.activeElement?.tagName || "").toLowerCase();
    const typing = tag === "input" || tag === "textarea" || tag === "select";
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "f") {
      e.preventDefault();
      if ($("view-clips").classList.contains("active")) $("inp-clip-search").focus();
      else {
        document.querySelector('.tab[data-tab="highlights"]').click();
        $("inp-search").focus();
      }
      return;
    }
    if (typing) return;
    const clipsActive = $("view-clips").classList.contains("active");
    if (e.code === "Space" && clipsActive && state.selectedClip) {
      e.preventDefault();
      const v = $("clip-video");
      if (v.paused) v.play(); else v.pause();
    } else if (e.key === "Delete" && clipsActive && state.selectedClip) {
      $("btn-delete-clip").click();
    }
  });

  $("cfg-quality").addEventListener("input", (e) => ($("val-quality").textContent = e.target.value));
  $("cfg-blur_amount").addEventListener("input", (e) => ($("val-blur_amount").textContent = Number(e.target.value).toFixed(2)));
  $("cfg-flash_opacity").addEventListener("input", (e) => ($("val-flash_opacity").textContent = Number(e.target.value).toFixed(2)));
  $("cfg-blur").addEventListener("change", syncDependentSettings);
  $("cfg-keep_cs2_open").addEventListener("change", syncDependentSettings);
  $("cfg-auto_sync_enabled").addEventListener("change", syncDependentSettings);
  $("cfg-gsi_enabled").addEventListener("change", syncDependentSettings);
  $("btn-save-webhook").addEventListener("click", async () => {
    try {
      const maxMb = parseInt($("cfg-discord_webhook_max_mb").value || "20", 10);
      const res = await ipc("integrations.webhook.save", {
        url: $("sec-discord_webhook_url").value,
        max_mb: Number.isFinite(maxMb) ? maxMb : 20,
        auto_post: $("cfg-discord_webhook_auto_post").checked,
      });
      $("sec-discord_webhook_url").value = "";
      if (state.status?.settings) {
        state.status.settings.discord_webhook_max_mb = res.discord_webhook_max_mb;
        state.status.settings.discord_webhook_auto_post = res.discord_webhook_auto_post;
      }
      await refreshStatus(false);
      toast("Discord webhook saved.", 2500, "ok");
    } catch (e) { toast(`Couldn't save the webhook: ${e.message}`, 5000, "err"); }
  });
  $("btn-clear-webhook").addEventListener("click", async () => {
    try {
      await ipc("integrations.webhook.save", { clear: true });
      $("sec-discord_webhook_url").value = "";
      await refreshStatus(false);
      toast("Discord webhook cleared.", 2500, "ok");
    } catch (e) { toast(`Couldn't clear the webhook: ${e.message}`, 4000, "err"); }
  });
  $("btn-test-webhook").addEventListener("click", async () => {
    const btn = $("btn-test-webhook");
    btn.disabled = true;
    try {
      await ipc("integrations.webhook.test");
      toast("Webhook test message sent.", 3000, "ok");
    } catch (e) { toast(`Test failed: ${e.message}`, 5000, "err"); }
    finally { btn.disabled = false; }
  });
  $("view-settings").addEventListener("input", updateSettingsDirty);
  $("view-settings").addEventListener("change", updateSettingsDirty);
  $("btn-save-settings").addEventListener("click", async () => {
    const pErr = proxyUrlError();
    if (pErr) { toast(pErr, 5000, "err"); $("cfg-proxy_url").focus(); return; }
    const prevOutDir = state.status?.settings?.output_dir || "";
    const payload = collectSettingsForm();
    payload.scan_limit = parseInt($("sel-scan-limit").value || "20", 10);
    payload.min_kills = parseInt($("sel-min-kills").value || "3", 10);
    try {
      const res = await ipc("settings.save", payload);
      state.status.settings = res.settings;
      populateSettingsForm(res.settings);
      toast("Settings saved.", 2500, "ok");
      refreshGsiStatus();
      if (res.settings.output_dir !== prevOutDir) refreshClips();
      if (state.demosScanned > 0) refetchHighlightsInstant();
    } catch (e) {
      toast(`Couldn't save: ${e.message}`, 5000, "err");
    }
  });
  $("btn-reset-settings").addEventListener("click", async () => {
    if (!confirm("Reset settings to defaults?")) return;
    try {
      const res = await ipc("settings.reset");
      state.status.settings = res.settings;
      $("sel-scan-limit").value = String(res.settings.scan_limit || 20);
      $("sel-min-kills").value = String(res.settings.min_kills || 3);
      state.minKills = res.settings.min_kills || 3;
      populateSettingsForm(res.settings);
      toast("Reset to defaults.", 2500, "ok");
      if (state.demosScanned > 0) refetchHighlightsInstant();
    } catch (e) {
      toast(`Couldn't reset: ${e.message}`, 5000, "err");
    }
  });
  $("btn-browse-out").addEventListener("click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "folder", initial_dir: $("cfg-output_dir").value });
      if (res.result) { $("cfg-output_dir").value = res.result; updateSettingsDirty(); }
    } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
  });
  $("btn-browse-csgo").addEventListener("click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "csgo" });
      if (res.result) { $("cfg-csgo_dir_override").value = res.result; updateSettingsDirty(); await refreshStatus(false); }
    } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
  });
  $("btn-browse-archive").addEventListener("click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "archive", initial_dir: $("cfg-archive_root").value });
      if (res.result) { $("cfg-archive_root").value = res.result; updateSettingsDirty(); }
    } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
  });
}

init();

