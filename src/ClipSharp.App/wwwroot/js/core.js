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
      state.searchQuery = q;
      const inp = $("inp-search");
      if (inp) inp.value = q;
      if (typeof renderHighlights === "function") renderHighlights();
    }
    toast(state.demosScanned === 0 ? "Scanning demos for this match." : `Filtered to ${q || "match"}.`, 3200, "ok");
    return;
  }
  if (msg.event_type === "suite:render_death_clip") {
    if (msg.status === "started") {
      if (typeof activateTab === "function") activateTab(msg.switch_tab || "clips");
      state.wasRendering = true;
      if (typeof startRenderPolling === "function") startRenderPolling();
      toast(msg.message || "Making the death clip. About 10s, or 25s the first time.", 5000, "ok");
    } else if (msg.status === "restoring") {
      toast(msg.message || "Restoring demo from vault...", 4500, "info");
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
      const skipNote = msg.skipped > 0 ? ` (${msg.skipped} skipped)` : "";
      toast(`Added ${msg.added} dropped demo(s)${skipNote}.`, 4000, msg.skipped > 0 ? "info" : "ok");
      startPolling("scanPolling", pollScanStatus, 400);
    } else if (msg.skipped > 0) {
      toast(`Skipped ${msg.skipped} unreadable demo file(s).`, 5000, "err");
    }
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
  highlightIndex: new Map(),
  nudges: {},
  nudgeSeq: 0,
  selected: new Map(),
  expanded: new Set(),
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
  settingsSnapshot: "",
  depInstalling: false,
  qrCloseTimer: null,
  lastModalFocus: null,
  coachData: null,
  coachSubtab: "weapons",
  coachDetected: false,
  vaultBulk: null,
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
function startPolling(key, fn, ms) {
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
        toast(`Stopped checking in the background: ${e?.message || "no response"}`, 5000, "err");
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

function proxyUrlError() {
  const v = $("cfg-proxy_url").value.trim();
  if (!v) return null; // empty proxy setting is allowed
  try {
    const u = new URL(v);
    if (u.protocol !== "https:" || !u.hostname)
      return "Proxy URL must be a valid https:// URL with a host (or leave empty).";
    return null;
  } catch {
    return "Proxy URL must be a valid https:// URL with a host (or leave empty).";
  }
}

function isAnyModalOpen() {
  return !($("modal-setup").classList.contains("hidden") &&
    $("modal-qr").classList.contains("hidden") &&
    $("modal-cs2").classList.contains("hidden") &&
    $("modal-vault-bulk").classList.contains("hidden"));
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

  if (state.status && (!state.status.deps.ready_basic || !state.status.csgo_dir)) {
    openSetupModal();
  } else if (state.status && state.status.replay_count > 0) {
    triggerScan();
  } else {
    renderHighlights();
  }
}

async function refreshStatus(syncSettings = false) {
  const st = await ipc("status.get");
  state.status = st;

  const acc = st.accounts && st.accounts[0] ? st.accounts[0].persona : "Steam";
  const resTxt = st.video_info ? `${st.video_info.width}x${st.video_info.height}` : "";
  $("env-summary").textContent = st.csgo_dir ? `${acc} · ${st.replay_count} demos${resTxt ? ` · ${resTxt}` : ""}` : "CS2 not found";
  const encLabel = st.gpu_encoder ? st.gpu_encoder.label : "CPU libx264";
  const depState = st.deps.ready_full && st.csgo_dir ? "ok" : st.deps.ready_basic && st.csgo_dir ? "warn" : "err";
  const depText = depState === "ok" ? "Ready" : depState === "warn" ? "No blur" : "Setup";
  $("deps-label").textContent = depText;
  $("deps-dot").className = `status-dot ${depState}`;
  $("btn-open-setup").title = `${depText} · ${encLabel}`;
  $("archive-root-label").textContent = st.archive_root || "";

  const auth = st.steam_auth || {};
  $("steam-auth-label").textContent = auth.logged_in ? auth.username || "Signed in" : "Signed out";
  $("btn-steam-logout").classList.toggle("hidden", !auth.logged_in);
  $("btn-steam-qr").classList.toggle("btn-primary", !auth.logged_in);
  $("tag-match-auth-saved").classList.toggle("hidden", !auth.has_match_auth_code);
  $("sec-match_auth_code").placeholder = auth.has_match_auth_code ? "Saved" : "AAAA-AAAAA-AAAA";
  $("tag-api-key-saved").classList.toggle("hidden", !auth.has_web_api_key);
  $("sec-steam_web_api_key").placeholder = auth.has_web_api_key ? "Saved" : "Optional with proxy";

  const integ = st.integrations || {};
  $("tag-webhook-saved").classList.toggle("hidden", !integ.has_discord_webhook);
  $("sec-discord_webhook_url").placeholder = integ.has_discord_webhook ? "Saved" : "https://discord.com/api/webhooks/...";
  renderGsiStatus(integ.gsi);

  const warnWrap = $("warn-pill-wrap");
  const warnPill = $("btn-warnings-pill");
  const warnPop = $("warnings-popover");
  const warnList = $("warnings-list");
  const warnFoot = $("warnings-pop-foot");
  if (st.warnings && st.warnings.length > 0) {
    const betaKey = st.steam_app_state && st.steam_app_state.beta_key;
    warnPill.textContent = betaKey
      ? `Beta ${betaKey} ⚠`
      : `${st.warnings.length} warning${st.warnings.length === 1 ? "" : "s"} ⚠`;
    warnList.innerHTML = st.warnings.map((w) => `<div>${esc(w)}</div>`).join("");
    warnFoot.classList.toggle("hidden", !betaKey);
    warnWrap.classList.remove("hidden");
  } else {
    warnWrap.classList.add("hidden");
    warnPop.classList.add("hidden");
  }

  if (syncSettings) {
    $("sel-scan-limit").value = String(st.settings.scan_limit || 20);
    $("sel-min-kills").value = String(st.settings.min_kills || 3);
    state.minKills = st.settings.min_kills || 3;
    const presetSel = $("sel-export-preset");
    if (presetSel) {
      const dm = String(st.settings.discord_mb || 0);
      presetSel.value = ["0", "20", "50"].includes(dm) ? dm : "0";
    }
    populateSettingsForm(st.settings);
  }
}

/* Dismissible CoachSharp companion reminder (CS2 / CompanionSharp2 Suite) */
async function refreshCoachStatus() {
  try {
    const st = await ipc("suite.coach_status");
    const ready = Boolean(st?.detected && st?.exe_found);
    state.coachDetected = ready;
    const title = $("companion-banner-title");
    const sub = $("companion-banner-sub");
    const btn = $("btn-companion-action");
    if (ready) {
      if (title) title.textContent = "CoachSharp is ready.";
      if (sub) sub.textContent = "Review your deaths, sprays and round mistakes. It uses the same demos.";
      if (btn) btn.textContent = "Open CoachSharp";
    } else {
      if (title) title.textContent = "Get CoachSharp to see why you die";
      if (sub) sub.textContent = "It reviews your deaths, lets you practice CS2 spray patterns and flags mistakes each round, using the same demos.";
      if (btn) btn.textContent = "Get CoachSharp";
    }
  } catch { }
}

document.addEventListener("DOMContentLoaded", () => {
  const banner = $("companion-promo-banner");
  const dismissBtn = $("btn-dismiss-companion");
  const actionBtn = $("btn-companion-action");
  if (!banner) return;
  try {
    if (localStorage.getItem("dismissCoachSharpPromo") !== "1") {
      banner.classList.remove("hidden");
    }
  } catch {
    banner.classList.remove("hidden");
  }
  actionBtn?.addEventListener("click", () => {
    ipc("suite.open_coach", {}).then((res) => {
      if (res?.action === "github") toast("CoachSharp isn't installed, so its GitHub page is open.", 3200);
      else if (res?.action === "launched" || res?.action === "focused") toast("Opened CoachSharp.", 2500, "ok");
    }).catch((err) => toast(`CoachSharp error: ${err.message}`, 4000, "err"));
  });
  dismissBtn?.addEventListener("click", () => {
    banner.classList.add("hidden");
    try { localStorage.setItem("dismissCoachSharpPromo", "1"); } catch {}
  });
});

