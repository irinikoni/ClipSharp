/* ClipSharp (.NET / WebView2 IPC Frontend) */

let _reqSeq = 1;
const _pending = new Map();

function applyWindowState(maximized) {
  const isMax = Boolean(maximized);
  document.body.classList.toggle("is-maximized", isMax);
  const btn = $("btn-win-max");
  if (btn) {
    btn.querySelector(".icon-max")?.classList.toggle("hidden", isMax);
    btn.querySelector(".icon-restore")?.classList.toggle("hidden", !isMax);
    btn.title = isMax ? "Restore" : "Maximize";
  }
}

window.chrome.webview.addEventListener("message", (event) => {
  const msg = event.data;
  if (!msg) return;
  if (msg.event_type === "window_state") {
    applyWindowState(msg.maximized);
    return;
  }
  if (msg.event_type === "suite:open_match") {
    const q = msg.match_id || (msg.demo_path ? String(msg.demo_path).split(/[\\/]/).pop().replace(/\.dem$/i, "") : "");
    if (typeof activateTab === "function") activateTab("highlights");
    if (q) {
      // Matches still being read are found once the scan is done, because the id stays chosen.
      state.showBest = false;
      state.matchId = q;
      if (state.matches.some((m) => m.match_id === q)) showMatch(q); else state.waitForMatch = q;
    }
    toast(state.demosScanned === 0 ? "Looking for this match." : "Showing the match you opened from CoachSharp.", 3200, "ok");
    return;
  }
  if (msg.event_type === "suite:render_death_clip") {
    if (msg.status === "started") {
      if (typeof activateTab === "function") activateTab(msg.switch_tab || "clips");
      state.wasRendering = true;
      if (typeof startRenderPolling === "function") startRenderPolling();
      toast(msg.message || "Making the death clip. About 10s, or 25s the first time.", 5000, "ok");
    } else if (msg.status === "restoring") {
      toast(msg.message || "Unpacking the demo...", 4500, "info");
    } else {
      toast(msg.message || "Couldn't make the death clip.", 6000, "err");
    }
    return;
  }
  if (msg.event_type === "suite:action_rejected") {
    toast(msg.message || "Couldn't do that.", 5000, "err");
    return;
  }
  if (msg.event_type === "files_dropped") {
    if (msg.error) toast(`Couldn't add those files: ${msg.error}`, 5000, "err");
    else if (msg.added > 0) {
      toast(addedDemosText(msg.added, msg.skipped), 4000, msg.skipped > 0 ? "info" : "ok");
      activateTab("highlights");
      watchScan();
    } else if (msg.skipped > 0) toast(addedDemosText(0, msg.skipped), 5000, "err");
    return;
  }
  if (!msg.id) return;
  const entry = _pending.get(msg.id);
  if (!entry) return;
  _pending.delete(msg.id);
  if (msg.ok) entry.resolve(msg.data);
  else {
    const err = new Error(msg.error || "IPC Error");
    err.status = msg.status || 500;
    entry.reject(err);
  }
});

function ipc(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = String(_reqSeq++);
    _pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, method, params });
  });
}

const state = {
  status: null,
  plan: null,
  demosScanned: 0,
  highlights: [],
  matches: [],
  matchId: null,
  round: null,
  showBest: false,
  draft: new Map(),
  highlightIndex: new Map(),
  nudges: {},
  nudgeSeq: 0,
  selected: new Map(),
  current: null,
  setupSkipped: false,
  firstScanPending: false,
  foundNothing: false,
  activeFilter: "all",
  searchQuery: "",
  sortBy: "score",
  playerQuery: "",
  playerAliasesBySid: new Map(),
  minKills: 3,
  selectedClip: null,
  renderPolling: null,
  scanPolling: null,
  depPolling: null,
  syncPolling: null,
  qrPolling: null,
  archivePolling: null,
  wasRendering: false,
  renderAcquisition: null,
  renderRequestInFlight: false,
  retryAwaitingCs2: false,
  allClips: [],
  clipSearch: "",
  depInstalling: false,
  qrCloseTimer: null,
  lastModalFocus: null,
  coachDetected: false,
  confirmResolve: null,
  hiddenNotice: "",
};

const $ = (id) => document.getElementById(id);

let toastTimer = null;
function toast(msg, ms = 3000, kind = "info") {
  const el = $("toast");
  el.textContent = msg;
  el.classList.remove("hidden", "ok", "err");
  if (kind === "ok" || kind === "err") el.classList.add(kind);
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.add("hidden"), ms);
}

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

/* Overlap-safe polling: recursive setTimeout scheduled only after the previous
   run completes, so a slow IPC call can never stack concurrent executions. */
function startPolling(key, fn, ms, onGiveUp = null) {
  stopPolling(key);
  const p = { timer: null, inFlight: false, active: true, errors: 0 };
  state[key] = p;
  const tick = async () => {
    if (!p.active || p.inFlight) return;
    p.inFlight = true;
    try {
      await fn();
      p.errors = 0;
    } catch (e) {
      p.errors++;
      if (p.errors >= 3) {
        stopPolling(key);
        if (onGiveUp) onGiveUp(e);
        toast(`Lost track of the progress: ${e?.message || "no response"}`, 5000, "err");
        return;
      }
    }
    finally { p.inFlight = false; }
    if (p.active) p.timer = setTimeout(tick, ms);
  };
  p.timer = setTimeout(tick, 0);
}
function stopPolling(key) {
  const p = state[key];
  if (p) { p.active = false; if (p.timer) clearTimeout(p.timer); }
  state[key] = null;
}

/* KillInfo fields: prefer standardized snake_case, fall back to legacy PascalCase. */
function killField(k, snake, pascal) {
  if (k == null) return undefined;
  const v = k[snake];
  return v !== undefined && v !== null ? v : k[pascal];
}

/* SteamID64 values are opaque strings; never do numeric arithmetic on them.
   Legacy payloads may carry them as (rounded) JSON numbers, so alias lookup
   also tries the double-rounded key. */
function sidStr(v) {
  return v === null || v === undefined ? "" : String(v);
}
function aliasesForSid(v) {
  const sid = sidStr(v);
  if (!sid) return [];
  const direct = state.playerAliasesBySid.get(sid);
  if (direct) return direct;
  // Legacy payloads may carry the SteamID as a rounded JSON number; fall back to
  // any registered key that rounds to the same double (maps are small: players per scan).
  const num = Number(sid);
  if (Number.isFinite(num)) {
    for (const [k, aliases] of state.playerAliasesBySid) {
      if (k !== sid && Number(k) === num) return aliases;
    }
  }
  return [];
}

function addedDemosText(added, skipped) {
  const parts = [];
  if (added > 0) parts.push(`Added ${plural(added, "demo")}.`);
  if (skipped > 0) parts.push(`${plural(skipped, "file")} couldn't be read as a CS2 demo.`);
  return parts.join(" ");
}

function plural(n, word, many = `${word}s`) {
  return `${n} ${n === 1 ? word : many}`;
}

const MODALS = ["modal-confirm", "modal-qr", "modal-cs2"];
function openModalId() {
  return MODALS.find((id) => !$(id).classList.contains("hidden")) || null;
}
function isAnyModalOpen() {
  return openModalId() !== null;
}

/** Closes a window the way its Cancel button would. */
function dismissModal(id) {
  if (id === "modal-qr") {
    stopPolling("qrPolling");
    clearTimeout(state.qrCloseTimer);
    state.qrCloseTimer = null;
  }
  if (id === "modal-cs2") clearRenderAcquisition();
  if (id === "modal-confirm") { answerConfirm(false); return; }
  closeModalEl(id);
}

/** Asks before something that can't be undone. Resolves to true or false. */
function askConfirm({ title, text = "", yes, danger = false }) {
  if (state.confirmResolve) answerConfirm(false);
  $("confirm-title").textContent = title;
  $("confirm-text").textContent = text;
  const btn = $("btn-confirm-yes");
  btn.textContent = yes;
  btn.classList.toggle("btn-primary", !danger);
  btn.classList.toggle("btn-danger", danger);
  openModalEl("modal-confirm");
  return new Promise((resolve) => { state.confirmResolve = resolve; });
}
function answerConfirm(yes) {
  const resolve = state.confirmResolve;
  state.confirmResolve = null;
  closeModalEl("modal-confirm");
  if (resolve) resolve(yes);
}

function openModalEl(id) {
  const el = $(id);
  if (!el) return;
  if (!isAnyModalOpen()) state.lastModalFocus = document.activeElement;
  el.classList.remove("hidden");
  const focusable = el.querySelector("button:not(:disabled), input:not(:disabled), select:not(:disabled)");
  if (focusable) focusable.focus();
}

function closeModalEl(id) {
  const el = $(id);
  if (!el) return;
  el.classList.add("hidden");
  if (!isAnyModalOpen() && state.lastModalFocus && typeof state.lastModalFocus.focus === "function") {
    try { state.lastModalFocus.focus(); } catch { }
    state.lastModalFocus = null;
  }
}

async function init() {
  bindEvents();
  try {
    const ws = await ipc("window.getState");
    applyWindowState(ws && ws.maximized);
  } catch { }
  try {
    await refreshStatus(true);
    await refreshClips();
    await refreshCoachStatus();
    pollRenderOnce();
  } catch (e) {
    toast(`ClipSharp didn't start properly: ${e.message}`, 6000, "err");
  } finally {
    ipc("suite.ready").catch(() => {});
  }

  // Reading demos also moves them to the archive, so the very first time waits for "Find my matches".
  if (state.status?.csgo_dir && state.status.deps.ready_basic && state.status.replay_count > 0) {
    state.firstScanPending = true;
    triggerScan();
  }
  renderHighlights();
}

async function refreshStatus(syncSettings = false) {
  const st = await ipc("status.get");
  state.status = st;

  const auth = st.steam_auth || {};
  const persona = st.accounts && st.accounts[0] ? st.accounts[0].persona : "";
  $("env-summary").textContent = st.csgo_dir ? persona : "CS2 not found";
  $("archive-root-label").textContent = st.archive_root || "";

  $("steam-auth-label").textContent = auth.logged_in ? `Signed in as ${auth.username || persona || "you"}` : "Not signed in";
  $("btn-steam-logout").classList.toggle("hidden", !auth.logged_in);
  $("btn-steam-qr").classList.toggle("hidden", Boolean(auth.logged_in));
  $("sec-match_auth_code").placeholder = auth.has_match_auth_code ? "Saved. Type to replace it" : "AAAA-AAAAA-AAAA";
  $("sec-steam_web_api_key").placeholder = auth.has_web_api_key ? "Saved. Type to replace it" : "";

  $("row-sync-now").classList.toggle("hidden", !auth.has_match_auth_code);
  const integ = st.integrations || {};
  $("sec-discord_webhook_url").placeholder = integ.has_discord_webhook ? "Saved. Type to replace it" : "https://discord.com/api/webhooks/";
  document.querySelectorAll(".webhook-only").forEach((el) => el.classList.toggle("hidden", !integ.has_discord_webhook));
  $("btn-discord-send").textContent = integ.has_discord_webhook ? "Send to Discord" : "Set up Discord";
  renderGsiStatus(integ.gsi);

  const warnings = (st.warnings || []).join("\n");
  $("app-notice-text").textContent = warnings;
  $("btn-notice-steam").classList.toggle("hidden", !(st.steam_app_state && st.steam_app_state.beta_key));
  $("app-notice").classList.toggle("hidden", !warnings || warnings === state.hiddenNotice);
  renderVideoTools();

  if (syncSettings) {
    state.minKills = st.settings.min_kills || 3;
    $("sel-min-kills").value = String(state.minKills);
    populateSettingsForm(st.settings);
  }
}

/* CoachSharp, the other app of the suite */
async function refreshCoachStatus() {
  try {
    const st = await ipc("suite.coach_status");
    state.coachDetected = Boolean(st?.detected && st?.exe_found);
  } catch { }
  let hidden = state.coachDetected;
  try { hidden ||= localStorage.getItem("dismissCoachSharpPromo") === "1"; } catch { }
  $("companion-promo-banner").classList.toggle("hidden", hidden);
}

async function openCoach(matchId = "") {
  try {
    const res = await ipc("suite.open_coach", matchId ? { match_id: matchId } : {});
    if (res?.action === "github") toast("CoachSharp isn't installed, so its download page is open.", 3500);
  } catch (e) { toast(`Couldn't open CoachSharp: ${e.message}`, 4000, "err"); }
}
