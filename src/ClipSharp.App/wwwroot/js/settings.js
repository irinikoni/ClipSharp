/* ==================== SETTINGS ==================== */
const SETTING_KEYS = [
  "graphics_preset", "fps", "blur_output_fps", "render_res", "stretch", "quality", "discord_mb", "gpu_encode", "background_cs2",
  "blur", "blur_amount", "blur_interp_fps", "blur_block_size", "blur_weighting", "blur_interpolate",
  "lead_sec", "tail_sec", "radar", "hud", "overhead_mode", "flash_opacity",
  "trueview", "show_trueview_badge", "xray", "win_panel", "real_names",
  "real_avatars", "match_crosshair", "show_loadout", "hide_spec_panel", "show_chat", "show_build_info", "team_hud_color", "mute_music", "player_voices", "reshade_look",
  "output_dir", "csgo_dir_override", "archive_root", "proxy_url",
  "keep_min_kills", "keep_clutch_1vx", "keep_min_score", "delete_demo_after_render", "vault_instead_of_delete", "include_warmup",
  "loudnorm", "smart_trim", "auto_cut_dead_time", "auto_snapshot_live",
  "keep_cs2_open", "session_idle_minutes",
  "auto_sync_enabled", "auto_sync_interval_minutes", "launch_on_boot",
  "gsi_enabled", "gsi_port", "discord_webhook_max_mb", "discord_webhook_auto_post",
];
const TEXT_KEYS = new Set(["graphics_preset", "render_res", "stretch", "blur_weighting", "radar", "hud", "reshade_look", "output_dir", "csgo_dir_override", "archive_root", "proxy_url"]);
/** Changing one of these changes the highlight list itself. */
const LIST_KEYS = new Set(["lead_sec", "tail_sec", "include_warmup", "smart_trim", "auto_cut_dead_time"]);

function renderGsiStatus(gsi) {
  const el = $("gsi-status-label");
  if (gsi?.error) { el.textContent = `Not working: ${gsi.error}`; el.className = "bad"; return; }
  el.className = "good";
  el.textContent = !gsi?.running ? "" : gsi.last_heartbeat_utc ? "Connected to CS2." : "Waiting for CS2. Restart CS2 once if it's open.";
}

async function refreshGsiStatus() {
  try { renderGsiStatus(await ipc("gsi.status")); } catch { }
}

function setRowEnabled(rowId, on) {
  const row = $(rowId);
  row.classList.toggle("is-disabled", !on);
  row.querySelectorAll("input, select").forEach((el) => { el.disabled = !on; });
}

function syncDependentSettings() {
  setRowEnabled("blur-dependent-group", $("cfg-blur").checked);
  setRowEnabled("row-idle-minutes", $("cfg-keep_cs2_open").checked);
  setRowEnabled("row-sync-interval", $("cfg-auto_sync_enabled").checked);
  setRowEnabled("row-gsi-port", $("cfg-gsi_enabled").checked);
  setRowEnabled("row-vault-instead", $("cfg-delete_demo_after_render").checked);
}

function showRangeValues() {
  $("val-quality").textContent = $("cfg-quality").value;
  $("val-blur_amount").textContent = `${Math.round(Number($("cfg-blur_amount").value) * 100)}%`;
  $("val-flash_opacity").textContent = `${Math.round(Number($("cfg-flash_opacity").value) * 100)}%`;
}

function populateSettingsForm(s) {
  if (!s) return;
  for (const k of SETTING_KEYS) {
    const el = $(`cfg-${k}`);
    if (el.type === "checkbox") el.checked = Boolean(s[k]);
    else el.value = String(s[k] ?? "");
  }
  showRangeValues();
  syncDependentSettings();
}

function readSetting(key) {
  const el = $(`cfg-${key}`);
  if (el.type === "checkbox") return el.checked;
  if (TEXT_KEYS.has(key)) return el.value.trim();
  const n = parseFloat(el.value);
  return Number.isFinite(n) ? n : state.status?.settings?.[key] ?? 0;
}

function showSaveState(text, bad = false) {
  $("save-state").textContent = text;
  $("save-state").classList.toggle("bad", bad);
}

let saveQueue = Promise.resolve();
/** Saves right away, one change after the other. Resolves to false (and puts the old value back) if it was refused. */
function saveSettings(patch, quiet = false) {
  saveQueue = saveQueue.then(async () => {
    const before = state.status?.settings || {};
    try {
      const res = await ipc("settings.save", patch);
      if (state.status) state.status.settings = res.settings;
      populateSettingsForm(res.settings);
      showSaveState("Saved.");
      if ("output_dir" in patch) refreshClips();
      if ("csgo_dir_override" in patch || "archive_root" in patch) await refreshStatus(false);
      if ("gsi_enabled" in patch || "gsi_port" in patch) setTimeout(refreshGsiStatus, 400);
      if (state.demosScanned > 0 && Object.keys(patch).some((k) => LIST_KEYS.has(k))) refetchHighlightsInstant();
      return true;
    } catch (e) {
      populateSettingsForm(before);
      showSaveState("Not saved.", true);
      if (!quiet) toast(`Couldn't save that: ${e.message}`, 5000, "err");
      return false;
    }
  });
  return saveQueue;
}

async function saveSecret(inputId, method, field, savedText) {
  const el = $(inputId);
  const value = el.value.trim();
  if (!value) return;
  try {
    await ipc(method, { [field]: value });
    el.value = "";
    await refreshStatus(false);
    showSaveState("Saved.");
    toast(savedText, 3500, "ok");
  } catch (e) { toast(`Couldn't save that: ${e.message}`, 5000, "err"); }
}

async function browseInto(key, mode) {
  try {
    const res = await ipc("dialog.browse", { mode, initial_dir: $(`cfg-${key}`).value });
    if (!res.result) return;
    $(`cfg-${key}`).value = res.result;
    if (await saveSettings({ [key]: res.result })) renderHighlights();
  } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
}

async function addDemos() {
  try {
    const res = await ipc("dialog.browse", { mode: "demo" });
    const added = res.result?.length || 0;
    if (added) watchScan();
    if (added || res.skipped > 0) toast(addedDemosText(added, res.skipped), 4500, added ? "ok" : "err");
  } catch (e) { toast(`Couldn't add the demo: ${e.message}`, 4000, "err"); }
}

async function checkForUpdates() {
  const out = $("update-status");
  out.textContent = "Checking...";
  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 8000);
    const resp = await fetch("https://api.github.com/repos/irinikoni/ClipSharp/releases/latest", { signal: ctrl.signal });
    clearTimeout(timer);
    if (!resp.ok) { out.textContent = resp.status === 404 ? "There are no releases yet." : "GitHub didn't answer. Try again later."; return; }
    const data = await resp.json();
    const tag = String(data.tag_name || "").replace(/^v/i, "");
    const url = String(data.html_url || "https://github.com/irinikoni/ClipSharp/releases");
    out.innerHTML = tag ? `Newest release: <a href="#" data-open-url="${esc(url)}">version ${esc(tag)}</a>` : "There are no releases yet.";
  } catch {
    out.textContent = "Couldn't reach GitHub. Are you online?";
  }
}

/* ==================== GETTING AROUND ==================== */
/** Settings and Archive are one page each; this jumps to a part of it. */
function activatePane(id) {
  $(id)?.scrollIntoView({ block: "start" });
}

function openSettings(pane, focusId = null) {
  activateTab("settings");
  activatePane(pane);
  if (focusId) $(focusId)?.focus();
}

const openTabs = { clips: () => refreshClips(), packs: () => { refreshPacks(); refreshVault(); refreshLedger(); }, settings: () => { refreshGsiStatus(); loadToolSizes(); showSaveState("Changes save by themselves."); } };

function showTab(btn) {
  document.querySelectorAll(".tab").forEach((b) => {
    b.classList.toggle("active", b === btn);
    b.setAttribute("aria-selected", String(b === btn));
  });
  document.querySelectorAll(".view").forEach((v) => v.classList.toggle("active", v.id === `view-${btn.dataset.tab}`));
  $("main-scroll").scrollTop = 0;
  setLookMap(btn.dataset.tab === "highlights" && !state.showBest ? openMatch()?.map : "");
  if (btn.dataset.tab !== "clips") unloadClipVideo();
  openTabs[btn.dataset.tab]?.();
}

function bindEvents() {
  const on = (id, type, fn) => $(id).addEventListener(type, fn);
  const quietIpc = (method, params) => ipc(method, params).catch((e) => toast(e.message, 4000, "err"));

  // Window frame
  for (const [id, method] of [["resize-top", "window.dragTop"], ["resize-tl", "window.dragTopLeft"], ["resize-tr", "window.dragTopRight"]])
    on(id, "mousedown", (e) => { if (e.button === 0) ipc(method); });
  const overControl = (t) => t?.closest?.("button, input, select, a");
  on("titlebar", "mousedown", (e) => { if (e.button === 0 && e.detail === 1 && !overControl(e.target)) ipc("window.drag"); });
  on("titlebar", "dblclick", (e) => { if (!overControl(e.target)) ipc("window.toggleMaximize"); });
  on("btn-win-tray", "click", () => ipc("window.minimizeToTray"));
  on("btn-win-min", "click", () => ipc("window.minimize"));
  on("btn-win-max", "click", () => ipc("window.toggleMaximize"));
  on("btn-win-close", "click", () => ipc("window.close"));

  // One handler for buttons that are drawn later. Paths and names travel in data-* attributes,
  // never inside JS source, so quotes in them can't break anything.
  document.addEventListener("click", (e) => {
    const link = e.target.closest?.("[data-open-url]");
    if (link) { e.preventDefault(); quietIpc("shell.openUrl", { url: link.dataset.openUrl }); return; }
    const el = e.target.closest?.("[data-action]");
    if (!el) return;
    const d = el.dataset;
    const protocol = parseInt(d.protocol, 10) || 0;
    switch (d.action) {
      case "open-cs2-steam": window.openCs2InSteam(); break;
      case "browse-csgo": window.browseCsgoDir(); break;
      case "install-dep": window.installDep(d.mode); break;
      case "delete-build": window.deleteArchivedBuild(d.csgoDir); break;
      case "remove-extra": window.removeExtraBuild(d.csgoDir); break;
      case "auto-branch": window.startAutomaticBranch(d.branchName, protocol); break;
      case "guided-branch": window.startGuidedBranch(d.branchName, protocol); break;
      case "trigger-scan": triggerScan(); break;
      case "add-demos": addDemos(); break;
      case "skip-setup": state.setupSkipped = true; renderHighlights(); break;
      case "open-settings": openSettings(d.pane); break;
      case "open-highlights": activateTab("highlights"); break;
      case "set-min-kills": window.setMinKills(parseInt(d.kills, 10) || 1); break;
      case "reset-filters": window.resetFilters(); break;
      case "vault-restore": window.restoreVaultDemo(d.matchId); break;
      case "vault-ledger": window.vaultMatchDemo(d.matchId, d.demoPath, protocol, el); break;
    }
  });

  // Pages
  const tabs = Array.from(document.querySelectorAll(".tab"));
  tabs.forEach((btn, i) => {
    btn.addEventListener("click", () => showTab(btn));
    btn.addEventListener("keydown", (e) => {
      const step = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
      if (!step) return;
      const next = tabs[(i + step + tabs.length) % tabs.length];
      next.focus();
      next.click();
    });
  });
  document.querySelectorAll(".side-btn").forEach((b) => b.addEventListener("click", () => activatePane(b.dataset.pane)));
  on("btn-notice-hide", "click", () => { state.hiddenNotice = $("app-notice-text").textContent; $("app-notice").classList.add("hidden"); });
  on("toast", "click", () => $("toast").classList.add("hidden"));

  // Windows on top
  document.querySelectorAll("[data-close-modal]").forEach((bd) => bd.addEventListener("click", () => dismissModal(bd.dataset.closeModal)));
  on("btn-close-qr", "click", () => dismissModal("modal-qr"));
  on("btn-cs2-cancel", "click", () => dismissModal("modal-cs2"));
  on("btn-cs2-close-and-go", "click", () => { if (state.retryAwaitingCs2) retryFailedRenders(true); else startRender(true, true); });
  on("btn-confirm-no", "click", () => answerConfirm(false));
  on("btn-confirm-yes", "click", () => answerConfirm(true));

  // Highlights
  on("btn-scan", "click", checkForMatches);
  on("btn-add-demo", "click", addDemos);
  on("btn-sync-cancel", "click", () => quietIpc("sync.cancel"));
  on("sel-player", "change", (e) => { state.playerQuery = e.target.value; refetchHighlightsInstant(); });
  on("sel-min-kills", "change", (e) => window.setMinKills(parseInt(e.target.value, 10)));
  on("sel-filter", "change", (e) => { state.activeFilter = e.target.value; renderHighlights(); });
  on("sel-sort", "change", (e) => { state.sortBy = e.target.value; renderHighlights(); });
  on("inp-search", "input", (e) => { state.searchQuery = e.target.value; renderHighlights(); });
  on("chk-all", "change", (e) => {
    for (const h of getFilteredHighlights()) {
      if (!e.target.checked) state.selected.delete(h.id);
      else if (!state.selected.has(h.id)) state.selected.set(h.id, new Set(["live"]));
    }
    renderHighlights();
  });
  on("btn-select-top5", "click", () => {
    state.selected.clear();
    const best = getFilteredHighlights().sort((a, b) => b.score - a.score).slice(0, 5);
    for (const h of best) state.selected.set(h.id, new Set(["live"]));
    renderHighlights();
  });
  on("btn-clear-sel", "click", () => { state.selected.clear(); renderHighlights(); });
  on("highlights-list", "click", (e) => {
    const row = e.target.closest("tr");
    if (!row) return;
    const chk = e.target.closest("[data-check]");
    if (chk) { toggleHighlight(chk.dataset.check, chk.checked); return; }
    if (row.matches(".hl-row")) openRow(row.dataset.rowId);
  });
  on("highlights-list", "keydown", onListKey);
  bindMatchPage();
  on("btn-list-clear", "click", () => { state.selected.clear(); renderHighlights(); });
  on("btn-companion-action", "click", () => openCoach());
  on("btn-dismiss-companion", "click", () => {
    $("companion-promo-banner").classList.add("hidden");
    try { localStorage.setItem("dismissCoachSharpPromo", "1"); } catch { }
  });

  // Render bar
  on("btn-render-start", "click", () => startRender(false));
  on("btn-toggle-logs", "click", () => showRenderDetails($("render-details").classList.contains("hidden")));
  on("btn-render-retry", "click", () => retryFailedRenders(false));
  on("btn-render-cancel", "click", async () => {
    try {
      const st = await ipc("render.status");
      if (st.running) { await ipc("render.cancel"); toast("Cancelling..."); return; }
      state.wasRendering = false;
      showRenderDetails(false);
      $("render-bar-active").classList.add("hidden");
      updateRenderBar();
    } catch (e) { toast(`Couldn't cancel: ${e.message}`, 4000, "err"); }
  });
  on("btn-close-session", "click", async () => {
    try {
      const r = await ipc("render.cancel");
      $("session-note").textContent = "";
      $("btn-close-session").classList.add("hidden");
      stopPolling("renderPolling");
      toast(r.session_closed ? "CS2 closed and your settings are restored." : "ClipSharp has no CS2 open.");
      updateRenderBar();
    } catch (e) { toast(`Couldn't close CS2: ${e.message}`, 4000, "err"); }
  });

  // Clips
  on("inp-clip-search", "input", (e) => { state.clipSearch = e.target.value; renderClipsList(); });
  on("clips-list", "click", (e) => { const row = e.target.closest("[data-clip]"); if (row) selectClipByName(row.dataset.clip); });
  on("sibling-bar", "click", (e) => { const b = e.target.closest("[data-sib]"); if (b) selectClipByName(b.dataset.sib); });
  on("btn-open-output-folder", "click", () => quietIpc("clips.openFolder", {}));
  on("btn-reveal-clip", "click", () => { if (state.selectedClip) quietIpc("clips.openFolder", { name: state.selectedClip.name }); });
  on("btn-copy-clip", "click", async () => {
    if (!state.selectedClip) return;
    try {
      await ipc("clips.copy", { name: state.selectedClip.name });
      toast("Copied. Paste it into Discord or a folder.", 3000, "ok");
    } catch (err) { toast(`Couldn't copy: ${err.message}`, 4000, "err"); }
  });
  on("btn-discord-20", "click", () => makeDiscordCopy(20));
  on("btn-discord-50", "click", () => makeDiscordCopy(50));
  on("btn-discord-send", "click", sendToDiscord);
  initTrimScrubber();
  on("btn-trim-set-in", "click", () => { $("inp-trim-start").value = $("clip-video").currentTime.toFixed(1); updateTrimScrubber(); });
  on("btn-trim-set-out", "click", () => { $("inp-trim-end").value = $("clip-video").currentTime.toFixed(1); updateTrimScrubber(); });
  on("btn-trim-apply", "click", trimClip);
  on("btn-delete-clip", "click", deleteClip);

  // Archive
  on("btn-vault-bulk", "click", compressPlainDemos);
  on("btn-snapshot-live", "click", async () => {
    try {
      const r = await ipc("archive.snapshot.live");
      toast(r.message, 4500);
      refreshPacks();
    } catch (e) { toast(`Couldn't save your CS2 version: ${e.message}`, 5000, "err"); }
  });
  on("btn-add-extra-build", "click", async () => {
    try {
      const r = await ipc("archive.extra.add");
      if (r.added) { toast("CS2 folder added.", 3500, "ok"); refreshPacks(); }
    } catch (e) { toast(`Couldn't add the folder: ${e.message}`, 5000, "err"); }
  });
  on("btn-open-steam-cs2", "click", () => window.openCs2InSteam());
  on("btn-archive-skip", "click", () => quietIpc("archive.guided.skip"));
  on("btn-archive-cancel", "click", () => quietIpc("archive.guided.cancel"));
  on("btn-archive-auto-confirm", "click", async (e) => {
    const btn = e.currentTarget;
    btn.disabled = true;
    try {
      await ipc("archive.automatic.confirm");
      btn.classList.add("hidden");
    } catch (err) { toast(err.message, 5000, "err"); }
    btn.disabled = false;
  });
  on("btn-archive-auto-guided", "click", () => {
    const row = $("archive-auto-row");
    clearRenderAcquisition();
    window.startGuidedBranch(row.dataset.branchName || "", parseInt(row.dataset.protocol, 10) || 0);
  });
  on("btn-archive-gc", "click", async () => {
    try {
      const r = await ipc("archive.gc");
      toast(r.deleted_files > 0 ? `${plural(r.deleted_files, "file")} removed, ${formatArchiveBytes(r.reclaimed_bytes)} freed.` : "Nothing to remove.", 3500, "ok");
      refreshPacks();
    } catch (e) { toast(`Couldn't remove the leftovers: ${e.message}`, 4000, "err"); }
  });
  on("btn-health-scan", "click", () => window.scanArchiveHealth());
  on("btn-health-repair", "click", () => window.repairArchiveHardlinks());
  on("btn-archive-move", "click", () => window.moveArchiveSameVolume());
  on("btn-archive-move-browse", "click", async () => {
    try {
      const res = await ipc("dialog.browse", { mode: "archive", initial_dir: $("inp-archive-move-dst").value });
      if (res.result) $("inp-archive-move-dst").value = res.result;
    } catch (e) { toast(`Couldn't open the folder picker: ${e.message}`, 4000, "err"); }
  });
  on("btn-archive-move-copy", "click", async () => {
    try {
      await navigator.clipboard.writeText($("archive-move-cmd").textContent);
      toast("Command copied.", 2200, "ok");
    } catch { toast("Couldn't copy. Select the command and press Ctrl+C.", 3500, "err"); }
  });

  // Settings: every control saves itself
  on("settings-body", "input", (e) => { if (e.target.type === "range") showRangeValues(); });
  on("settings-body", "change", (e) => {
    const key = e.target.id.startsWith("cfg-") ? e.target.id.slice(4) : null;
    if (!key) return;
    syncDependentSettings();
    saveSettings({ [key]: readSetting(key) });
    const deps = state.status?.deps;
    if (key === "hide_spec_panel" && e.target.checked && !deps?.hlae?.installed) toast("This needs HLAE. Install it in Video tools.", 5000, "err");
    if (key === "reshade_look" && e.target.value && !deps?.reshade?.installed) toast("Looks need ReShade. Install it in Video tools.", 5000, "err");
  });
  on("sec-match_auth_code", "change", () => saveSecret("sec-match_auth_code", "steam.auth.save", "match_auth_code", "Match code saved."));
  on("sec-steam_web_api_key", "change", () => saveSecret("sec-steam_web_api_key", "steam.auth.save", "steam_web_api_key", "API key saved."));
  on("sec-discord_webhook_url", "change", () => saveSecret("sec-discord_webhook_url", "integrations.webhook.save", "url", "Webhook saved. Send a test message to try it."));
  on("btn-sync-now", "click", () => { activateTab("highlights"); startMatchSync(); });
  on("btn-steam-qr", "click", openQrModal);
  on("btn-steam-logout", "click", async () => {
    try { await ipc("steam.logout"); await refreshStatus(false); toast("Signed out."); }
    catch (e) { toast(`Couldn't sign out: ${e.message}`, 4000, "err"); }
  });
  on("btn-clear-webhook", "click", async () => {
    try {
      await ipc("integrations.webhook.save", { clear: true });
      await refreshStatus(false);
      toast("Webhook removed.", 2500, "ok");
    } catch (e) { toast(`Couldn't remove the webhook: ${e.message}`, 4000, "err"); }
  });
  on("btn-test-webhook", "click", async (e) => {
    const btn = e.currentTarget;
    btn.disabled = true;
    try {
      await ipc("integrations.webhook.test");
      toast("Test message sent. Check your Discord channel.", 3500, "ok");
    } catch (err) { toast(`Discord refused it: ${err.message}`, 5000, "err"); }
    finally { btn.disabled = false; }
  });
  on("btn-browse-out", "click", () => browseInto("output_dir", "folder"));
  on("btn-browse-archive", "click", () => browseInto("archive_root", "archive"));
  on("btn-browse-csgo", "click", () => window.browseCsgoDir());
  on("btn-recheck-deps", "click", async () => {
    try { await refreshStatus(false); renderHighlights(); toast("Checked again."); }
    catch (e) { toast(`Couldn't check: ${e.message}`, 4000, "err"); }
  });
  on("btn-check-updates", "click", checkForUpdates);
  on("btn-reset-settings", "click", async () => {
    if (!(await askConfirm({ title: "Reset all settings?", text: "Everything on these pages goes back to how it was at first. Your clips, demos and sign-in stay.", yes: "Reset", danger: true }))) return;
    try {
      const res = await ipc("settings.reset");
      state.status.settings = res.settings;
      await refreshStatus(true);
      toast("Settings reset.", 2500, "ok");
      if (state.demosScanned > 0) refetchHighlightsInstant();
    } catch (e) { toast(`Couldn't reset: ${e.message}`, 5000, "err"); }
  });

  // Dropping .dem files anywhere on the window
  window.addEventListener("dragover", (e) => { e.preventDefault(); if (e.dataTransfer?.types?.includes("Files")) $("drop-overlay").classList.remove("hidden"); });
  window.addEventListener("dragleave", (e) => { if (e.relatedTarget === null) $("drop-overlay").classList.add("hidden"); });
  window.addEventListener("drop", (e) => {
    e.preventDefault();
    $("drop-overlay").classList.add("hidden");
    const files = Array.from(e.dataTransfer?.files || []);
    if (files.length && window.chrome.webview.postMessageWithAdditionalObjects) window.chrome.webview.postMessageWithAdditionalObjects("drop", files);
  });

  window.addEventListener("keydown", onGlobalKey);
}

function onGlobalKey(e) {
  const modal = openModalId();
  if (modal) {
    if (e.key === "Escape") dismissModal(modal);
    if (e.key === "Tab") keepFocusInside($(modal), e);
    return;
  }
  const clipsOpen = $("view-clips").classList.contains("active");
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "f") {
    e.preventDefault();
    if (!clipsOpen) activateTab("highlights");
    if (!clipsOpen) { state.showBest = true; renderHighlights(); }
    $(clipsOpen ? "inp-clip-search" : "inp-search").focus();
    return;
  }
  // Space and Delete belong to whatever control has the focus.
  const busy = document.activeElement?.closest?.("input, textarea, select, video, button:not(.clip-row), a");
  if (busy || !clipsOpen || !state.selectedClip) return;
  if (e.code === "Space") {
    e.preventDefault();
    const v = $("clip-video");
    if (v.paused) v.play().catch(() => {}); else v.pause();
  } else if (e.key === "Delete") deleteClip();
}

function keepFocusInside(box, e) {
  const items = Array.from(box.querySelectorAll("button:not(:disabled), input:not(:disabled)")).filter((el) => el.offsetParent);
  if (!items.length) return;
  const first = items[0], last = items[items.length - 1];
  if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
  else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
}

init();
