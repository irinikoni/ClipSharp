/* CS2 Clipper Frontend */

const API_TOKEN = document.querySelector('meta[name="cs2c-token"]')?.getAttribute("content") || "";

const state = {
  status: null,
  plan: null,
  demosScanned: 0,
  scanErrors: [],
  players: [],
  defaultPlayer: "",
  playerFilter: "",
  playerKbIdx: 0,
  highlights: [],
  highlightIndex: new Map(), // hid -> full highlight object (persists across player switches!)
  trimOverrides: new Map(),  // hid -> { lead, tail }
  selected: new Map(),       // hid -> Set<variant_id>
  expanded: new Set(),       // hid of expanded kill timelines
  activeFilter: "all",
  searchQuery: "",
  sortBy: "score",
  playerQuery: "",
  minKills: 3,
  clips: [],
  selectedClip: null,
  renderPolling: null,
  scanPolling: null,
  depPolling: null,
  baPolling: null,
  discordPolling: null,
  wasCompressingDiscord: false,
  buildsCatalog: null,
  baSelected: new Set(),
  baLastQrKey: "",
  syncData: null,
  syncSelected: new Set(),
  syncPolling: null,
  syncLastQrKey: "",
  syncSearch: "",
  syncOnlyGood: false,
  syncHideDl: false,
  wasSyncDownloading: false,
  wasRendering: false,
};

const $ = (id) => document.getElementById(id);

async function api(path, opts = {}) {
  let res;
  try {
    const hdrs = {
      "Content-Type": "application/json",
      "X-CS2C-Token": API_TOKEN,
      ...(opts.headers || {}),
    };
    res = await fetch(path, {
      ...opts,
      headers: hdrs,
    });
  } catch (e) {
    throw new Error("Lost connection to local CS2 Clipper backend. Please close this window and relaunch CS2Clipper.exe.");
  }
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    const err = new Error(data.error || `HTTP ${res.status}`);
    err.status = res.status;
    err.data = data;
    throw err;
  }
  return data;
}

let toastTimer = null;
function toast(msg, ms = 3000) {
  const el = $("toast");
  el.textContent = msg;
  el.classList.remove("hidden");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.add("hidden"), ms);
}

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

function normText(s) {
  try {
    return String(s ?? "").normalize("NFKD").replace(/[\u0300-\u036f]/g, "").toLowerCase();
  } catch (_) {
    return String(s ?? "").toLowerCase();
  }
}

/* ==================== INIT ==================== */
function sendClosingBeacon() {
  try {
    const blob = new Blob([JSON.stringify({ token: API_TOKEN })], { type: "application/json" });
    navigator.sendBeacon("/api/closing", blob);
  } catch (_) {}
}

async function init() {
  bindEvents();
  const hbOpts = { method: "POST", headers: { "X-CS2C-Token": API_TOKEN } };
  setInterval(() => fetch("/api/heartbeat", hbOpts).catch(() => {}), 3000);
  fetch("/api/heartbeat", hbOpts).catch(() => {});
  window.addEventListener("pagehide", sendClosingBeacon);
  window.addEventListener("beforeunload", sendClosingBeacon);

  await refreshStatus();
  await refreshClips();
  pollRenderOnce();
  pollDiscordOnce();

  if (state.status && (!state.status.deps.ready_basic || !state.status.csgo_dir)) {
    openSetupModal();
  } else if (state.status && (state.status.replay_count > 0 || (state.status.extra_demos || []).length > 0)) {
    triggerScan();
  } else {
    renderHighlights();
  }
}

async function refreshStatus() {
  const st = await api("/api/status");
  state.status = st;

  const acc = st.accounts && st.accounts[0] ? st.accounts[0].persona : "Steam";
  const resTxt = st.video_info ? `${st.video_info.width}x${st.video_info.height}` : "";
  $("env-summary").textContent = st.csgo_dir
    ? `${acc} (${st.replay_count} demos, ${resTxt})`
    : "CS2 not found";
  $("gpu-badge").textContent = st.gpu_encoder ? st.gpu_encoder.label : "CPU libx264";
  $("deps-label").textContent = st.deps.ready_full && st.csgo_dir ? "OK" : st.deps.ready_basic && st.csgo_dir ? "No Blur" : "Missing";

  const wb = $("warnings-bar");
  if (st.warnings && st.warnings.length > 0) {
    const betaBtn = st.steam_app_state?.beta_key
      ? ` <button class="btn btn-sm" style="margin-left:8px;" onclick="openCs2InSteam()">Open CS2 in Steam</button>`
      : "";
    wb.innerHTML = st.warnings.map((w, i) => `<div>${esc(w)}${i === 0 ? betaBtn : ""}</div>`).join("");
    wb.classList.remove("hidden");
  } else {
    wb.classList.add("hidden");
  }

  renderExtraBuildsList(st.cs2_builds || []);
  populateSettingsForm(st.settings);
  $("sel-scan-limit").value = String(st.settings.scan_limit ?? 20);
  $("sel-min-kills").value = String(st.settings.min_kills ?? 3);
  state.minKills = st.settings.min_kills ?? 3;
}

/* ==================== SETUP MODAL ==================== */
async function openSetupModal() {
  $("modal-setup").classList.remove("hidden");
  renderDepsModal();
  try {
    state.plan = await api("/api/deps/plan");
    renderDepsModal();
  } catch (_) {}
}

function renderDepsModal() {
  const st = state.status;
  if (!st) return;
  const plan = state.plan;
  const deps = st.deps;
  const blurVer = plan?.blur?.version || "latest";
  const blurMb = plan?.blur?.size_mb ? `${plan.blur.size_mb} MB` : "~172 MB";
  const ffMb = plan?.ffmpeg?.size_mb ? `${plan.ffmpeg.size_mb} MB` : "~85 MB";

  $("dep-list").innerHTML = `
    <tr>
      <td><strong>CS2 &amp; Steam</strong></td>
      <td>
        <span class="${st.csgo_dir ? "st-ok" : "st-err"}">${st.csgo_dir ? "Found" : "Not found"}</span>
        (${st.steam_running ? "Steam open" : "Steam closed"})
        <div class="meta-text mono">${esc(st.csgo_dir || "Select game/csgo folder")}</div>
      </td>
      <td><button class="btn btn-sm" onclick="browseCsgoDir()">Locate</button></td>
    </tr>
    <tr>
      <td><strong>blur + FFmpeg + VC++</strong><div class="meta-text">github.com/f0e/blur (UAC admin)</div></td>
      <td>
        <span class="${deps.blur.installed ? "st-ok" : "st-miss"}">${deps.blur.installed ? "Installed" : `Not installed (${blurVer}, ${blurMb})`}</span>
        <div class="meta-text mono">${esc(deps.blur.path || deps.blur.install_dir)}</div>
      </td>
      <td>${deps.blur.installed ? "Ready" : `<button class="btn btn-sm btn-primary" onclick="installDep('blur')">Install</button>`}</td>
    </tr>
    <tr>
      <td><strong>FFmpeg only</strong><div class="meta-text">No admin, no motion blur</div></td>
      <td>
        <span class="${deps.ffmpeg.installed ? "st-ok" : "st-err"}">${deps.ffmpeg.installed ? "Installed" : `Not installed (${ffMb})`}</span>
        <div class="meta-text mono">${esc(deps.ffmpeg.path || deps.ffmpeg.install_dir)}</div>
      </td>
      <td>${deps.ffmpeg.installed ? "Ready" : `<button class="btn btn-sm" onclick="installDep('ffmpeg')">Install</button>`}</td>
    </tr>
    <tr>
      <td><strong>GPU Encoder</strong></td>
      <td>
        <span class="${st.gpu_encoder?.encoder ? "st-ok" : "st-miss"}">${esc(st.gpu_encoder?.label || "Not probed")}</span>
        <div class="meta-text">${esc((st.gpu_names || []).join(", "))}</div>
      </td>
      <td>Auto</td>
    </tr>
  `;
}

window.browseCsgoDir = async function () {
  await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "csgo" }) });
  await refreshStatus();
  renderDepsModal();
};

window.installDep = async function (mode) {
  $("dep-install-box").classList.remove("hidden");
  $("dep-bar").style.width = "5%";
  $("dep-progress-msg").textContent = "Downloading...";
  try {
    await api("/api/deps/install", { method: "POST", body: JSON.stringify({ mode }) });
    clearInterval(state.depPolling);
    state.depPolling = setInterval(async () => {
      const p = await api("/api/deps/progress");
      $("dep-bar").style.width = `${p.pct || 0}%`;
      $("dep-progress-msg").textContent = p.error ? `Error: ${p.error}` : p.message;
      if (!p.running) {
        clearInterval(state.depPolling);
        await refreshStatus();
        renderDepsModal();
        if (p.done) toast("Dependencies installed.");
      }
    }, 600);
  } catch (e) {
    $("dep-progress-msg").textContent = `Error: ${e.message}`;
  }
};

/* ==================== SCANNING & HIGHLIGHTS ==================== */
async function triggerScan() {
  const rawLim = $("sel-scan-limit").value;
  const limit = rawLim === "" ? 20 : parseInt(rawLim, 10);
  $("scan-progress").classList.remove("hidden");
  $("scan-bar").style.width = "10%";
  $("scan-msg").textContent = "Scanning demos...";
  await api("/api/scan", { method: "POST", body: JSON.stringify({ limit }) });
  clearInterval(state.scanPolling);
  state.scanPolling = setInterval(pollScanStatus, 450);
  pollScanStatus();
}

async function pollScanStatus() {
  const qs = new URLSearchParams({
    player: state.playerQuery,
    min_kills: String(state.minKills),
  });
  const data = await api(`/api/scan/status?${qs}`);
  const sc = data.scan;

  if (sc.running) {
    const pct = sc.total > 0 ? Math.round((sc.done / sc.total) * 100) : 15;
    $("scan-bar").style.width = `${pct}%`;
    $("scan-msg").textContent = `${sc.message} (${sc.done}/${sc.total})`;
  } else {
    clearInterval(state.scanPolling);
    $("scan-progress").classList.add("hidden");
    applyScanResponse(data);
  }
}

async function refetchHighlightsInstant() {
  const qs = new URLSearchParams({
    player: state.playerQuery,
    min_kills: String(state.minKills),
  });
  const data = await api(`/api/scan/status?${qs}`);
  applyScanResponse(data);
}

function applyScanResponse(data) {
  state.demosScanned = (data.demos || []).length;
  state.scanErrors = data.errors || [];
  state.highlights = data.highlights || [];
  for (const h of state.highlights) {
    state.highlightIndex.set(h.id, h);
  }
  populatePlayerDropdown(data.players || [], data.default_player);
  $("tab-hl-count").textContent = String(state.highlights.length);

  const errEl = $("scan-err-note");
  if (errEl) {
    if (state.scanErrors.length > 0) {
      errEl.textContent = `${state.scanErrors.length} demo${state.scanErrors.length === 1 ? "" : "s"} skipped`;
      errEl.title = state.scanErrors.map((e) => `${e.demo}: ${e.error}`).join("\n");
      errEl.classList.remove("hidden");
    } else {
      errEl.classList.add("hidden");
    }
  }
  renderHighlights();
}

function getEffectivePlayerValue() {
  if (state.playerQuery) return state.playerQuery;
  return state.defaultPlayer === "__all__" ? "__all__" : "";
}

function getPlayerLabelForValue(val) {
  if (!val) return "Auto (You)";
  if (val === "__all__") return `All Players (${state.players.length})`;
  const p = state.players.find((x) => x.steamid64 === val);
  if (!p) return val;
  const tag = p.is_primary ? " [You]" : p.is_local ? " [Alt]" : "";
  const clipTxt = p.clips > 0 ? `, ${p.clips}c` : "";
  return `${p.name}${tag} (${p.matches}m${clipTxt})`;
}

function populatePlayerDropdown(players, defaultPlayer) {
  state.players = players || [];
  state.defaultPlayer = defaultPlayer || "";
  const eff = getEffectivePlayerValue();
  const lblEl = $("player-picker-label");
  if (lblEl) lblEl.textContent = getPlayerLabelForValue(eff);
  if (!$("player-popover").classList.contains("hidden")) {
    renderPlayerOptions();
  }
}

function getFilteredPlayerItems() {
  const qRaw = state.playerFilter.trim();
  const qLow = qRaw.toLowerCase();
  const qNorm = normText(qRaw);
  const items = [];
  if (!qRaw || "auto you".includes(qLow)) {
    items.push({ value: "", label: "Auto (You)", meta: "" });
  }
  if (!qRaw || "all players".includes(qLow)) {
    items.push({ value: "__all__", label: `All Players`, meta: `${state.players.length}` });
  }
  for (const p of state.players) {
    const tag = p.is_primary ? " [You]" : p.is_local ? " [Alt]" : "";
    const otherNames = (p.aliases || []).filter((a) => a && a !== p.name);
    const aka = otherNames.length ? ` / ${otherNames.slice(0, 2).join(", ")}` : "";
    if (qRaw) {
      const hay = `${p.name} ${(p.aliases || []).join(" ")} ${p.steamid64}`;
      if (!hay.toLowerCase().includes(qLow) && !(qNorm && normText(hay).includes(qNorm))) continue;
    }
    const meta = p.clips > 0 ? `${p.matches}m · ${p.clips}c` : `${p.matches}m`;
    items.push({ value: p.steamid64, label: `${p.name}${aka}${tag}`, meta });
  }
  return items;
}

function renderPlayerOptions() {
  const box = $("player-options");
  const items = getFilteredPlayerItems();
  const activeVal = getEffectivePlayerValue();
  if (!items.length) {
    box.innerHTML = `<div class="player-opt-empty">No matching players in scanned demos.</div>`;
    return;
  }
  if (state.playerKbIdx >= items.length) state.playerKbIdx = 0;
  box.innerHTML = items.map((it, idx) => {
    const isAct = it.value === activeVal;
    const isKb = idx === state.playerKbIdx;
    return `
      <div class="player-opt ${isAct ? "active" : ""} ${isKb ? "kb" : ""}" data-pval="${esc(it.value)}">
        <span class="player-opt-name" title="${esc(it.label)}">${esc(it.label)}</span>
        <span class="player-opt-meta">${esc(it.meta)}</span>
      </div>
    `;
  }).join("");
}

function openPlayerPopover() {
  const pop = $("player-popover");
  state.playerFilter = "";
  state.playerKbIdx = 0;
  const inp = $("inp-player-filter");
  inp.value = "";
  inp.placeholder = `Filter ${state.players.length} players / aliases...`;
  pop.classList.remove("hidden");
  renderPlayerOptions();
  inp.focus();
}

function closePlayerPopover() {
  $("player-popover").classList.add("hidden");
}

function selectPlayerValue(val) {
  state.playerQuery = val;
  $("player-picker-label").textContent = getPlayerLabelForValue(getEffectivePlayerValue());
  closePlayerPopover();
  refetchHighlightsInstant();
}

function computeEffectiveTrim(h) {
  const defLead = Number(state.status?.settings?.lead_sec ?? 4.5);
  const defTail = Number(state.status?.settings?.tail_sec ?? 4.0);
  const ov = state.trimOverrides.get(h.id);
  if (!ov) {
    return {
      lead: defLead,
      tail: defTail,
      start_tick: h.start_tick,
      end_tick: h.end_tick,
      est_duration_s: h.est_duration_s,
      custom: false,
    };
  }
  const lead = Math.max(0.5, Math.min(20, Number(ov.lead)));
  const tail = Math.max(0.5, Math.min(20, Number(ov.tail)));
  const tr = Number(h.tickrate || 64);
  const floorT = Number(h.round_floor_tick ?? 0);
  const firstT = Number(h.first_kill_tick ?? h.start_tick);
  const lastT = Number(h.last_kill_tick ?? h.end_tick);
  const startTick = Math.max(floorT, Math.round(firstT - lead * tr));
  let endTick = Math.round(lastT + tail * tr);
  if (h.round_end_tick && endTick > h.round_end_tick - 20) {
    endTick = Math.max(lastT + Math.round(1.5 * tr), h.round_end_tick - 20);
  }
  if (endTick < startTick + Math.round(2 * tr)) {
    endTick = startTick + Math.round(2 * tr);
  }
  const est = Math.max(2.0, Math.round(((endTick - startTick) / tr) * 10) / 10);
  return {
    lead,
    tail,
    start_tick: startTick,
    end_tick: endTick,
    est_duration_s: est,
    custom: true,
  };
}

function getFilteredHighlights() {
  let list = [...state.highlights];
  const f = state.activeFilter;
  if (f === "ace") list = list.filter((h) => h.kills_count >= 5);
  else if (f === "4k") list = list.filter((h) => h.kills_count >= 4);
  else if (f === "clutch") list = list.filter((h) => h.clutch_1vx >= 2);
  else if (f === "special") list = list.filter((h) => h.has_smoke || h.has_wall || h.has_blind || h.has_noscope);

  const qRaw = state.searchQuery.trim();
  if (qRaw) {
    const qLow = qRaw.toLowerCase();
    const qNorm = normText(qRaw);
    list = list.filter((h) => {
      const aliases = (h.player_aliases || []).join(" ");
      const hay = `${h.map_display} ${h.map} r${h.round} ${h.player_name} ${aliases} ${h.weapons.join(" ")} ${h.tags.join(" ")} ${h.kills.map((k) => k.victim).join(" ")}`;
      return hay.toLowerCase().includes(qLow) || (qNorm && normText(hay).includes(qNorm));
    });
  }

  if (state.sortBy === "recent") list.sort((a, b) => b.mtime - a.mtime || b.round - a.round);
  else if (state.sortBy === "kills") list.sort((a, b) => b.kills_count - a.kills_count || b.score - a.score);
  else if (state.sortBy === "fastest") list.sort((a, b) => a.span_s - b.span_s || b.kills_count - a.kills_count);
  else list.sort((a, b) => b.score - a.score || b.mtime - a.mtime);

  return list;
}

function renderHighlights() {
  const list = getFilteredHighlights();
  const empty = $("highlights-empty");
  const wrap = $("highlights-table-wrap");
  const tbody = $("highlights-list");

  if (state.demosScanned === 0) {
    wrap.classList.add("hidden");
    empty.classList.remove("hidden");
    $("empty-text").textContent = "No demos scanned yet.";
    $("empty-actions").innerHTML = `<button class="btn btn-primary" onclick="triggerScan()">Scan Demos</button><button class="btn" onclick="openSyncModal()">Sync Steam Demos</button>`;
    updateRenderBar();
    return;
  }

  if (!list.length) {
    wrap.classList.add("hidden");
    empty.classList.remove("hidden");
    const who = getPlayerLabelForValue(getEffectivePlayerValue());
    $("empty-text").textContent = `No ${state.minKills}K+ rounds found for ${who} across ${state.demosScanned} scanned demo(s).`;
    const btns = [];
    if (state.playerQuery !== "__all__" && state.searchQuery.trim()) {
      btns.push(`<button class="btn btn-sm btn-primary" onclick="searchAllPlayers()">Search "${esc(state.searchQuery.trim())}" Across All Players</button>`);
    } else if (state.playerQuery !== "__all__") {
      btns.push(`<button class="btn btn-sm" onclick="searchAllPlayers()">Show All Players</button>`);
    }
    if (state.minKills > 2) btns.push(`<button class="btn btn-sm" onclick="setMinKills(2)">Show 2K+</button>`);
    if (state.minKills > 1) btns.push(`<button class="btn btn-sm" onclick="setMinKills(1)">Show 1K+</button>`);
    if (state.activeFilter !== "all" || state.searchQuery) btns.push(`<button class="btn btn-sm" onclick="resetFilters()">Clear Filters</button>`);
    $("empty-actions").innerHTML = btns.join("");
    updateRenderBar();
    return;
  }

  empty.classList.add("hidden");
  wrap.classList.remove("hidden");

  const varShort = [
    ["live", "Live", "Default live-accurate look: natural colors + 49% equal motion blur"],
    ["xray", "X-Ray", "Live HUD with spectator X-Ray outlines (great for smoke/wall kills)"],
    ["lowflash_xray", "LowFlash", "30% flash opacity + X-Ray so blind kills are visible through flashes"],
    ["fragmovie", "Frag", "Killfeed-only HUD, no radar, vibrant grade + 75% Gaussian blur"],
    ["cinematic", "Cine", "Same HUD as Live, re-graded with +18% saturation, +6% contrast & 75% Gaussian blur (no extra CS2 run)"],
    ["slowmo", "0.5x", "Half-speed 60 FPS slow-mo from raw capture (no extra CS2 run)"],
    ["tight", "Tight", "Auto-cut >18s quiet gaps between kills into a punchy clip (reuses raw capture)"],
  ];

  const cs2Proto = state.status?.cs2_protocol || 0;
  const rows = [];
  for (const h of list) {
    const isSel = state.selected.has(h.id);
    const chosen = state.selected.get(h.id) || new Set(["live"]);
    const isExp = state.expanded.has(h.id);
    const kCls = h.kills_count >= 5 ? "ace" : h.kills_count === 4 ? "k4" : "";
    const eff = computeEffectiveTrim(h);

    const breq = h.build_req;
    let buildTag = "";
    if (breq && breq.label) {
      if (breq.archived_csgo_dir) {
        buildTag = `<span class="note-tag ok" title="Matched to archived CS2 folder: ${esc(breq.archived_csgo_dir)}">${esc(breq.label)}</span>`;
      } else if (!breq.compatible_now) {
        buildTag = `<span class="note-tag clutch" title="Demo protocol ${h.demo_protocol} vs your CS2 ${cs2Proto}. Render will guide you to switch Steam Beta.">${esc(breq.label)}</span>`;
      }
    }

    const rendered = h.rendered_files || [];
    const renderedTag = rendered.length
      ? `<span class="note-tag rendered-link" data-open-clip="${esc(rendered[0])}" title="Already exported (${esc(rendered.join(', '))}) — click to preview">Rendered &#10003;</span>`
      : "";

    const tagsHtml = renderedTag + buildTag + h.tags.map((t) => {
      const cls = t.includes("CLUTCH") ? "clutch" : "";
      return `<span class="note-tag ${cls}">${esc(t)}</span>`;
    }).join("");

    const varHtml = varShort.map(([vid, lbl, desc]) => {
      const on = isSel && chosen.has(vid);
      const rec = h.suggested_variants.includes(vid) && vid !== "live";
      let tip = desc;
      if (vid === "tight" && h.has_dead_gap) {
        tip = `Cuts quiet gaps to ~${h.tight_duration_s}s (down from ~${eff.est_duration_s}s) — reuses raw capture`;
      }
      return `<button class="var-btn ${on ? "on" : ""} ${rec ? "rec" : ""}" data-hid="${h.id}" data-vid="${vid}" title="${esc(tip)}${rec ? " (Recommended)" : ""}">${lbl}</button>`;
    }).join("");

    const spanTxt = `${h.span_s}s / ~${eff.est_duration_s}s${eff.custom ? "*" : ""}`;
    const spanTitle = eff.custom ? `Custom trim: ${eff.lead}s lead, ${eff.tail}s tail` : "Kill span / estimated clip length";

    rows.push(`
      <tr class="hl-row ${isSel ? "selected" : ""}">
        <td class="col-chk"><input type="checkbox" data-check="${h.id}" ${isSel ? "checked" : ""} /></td>
        <td class="col-match"><strong>${esc(h.map_display)}</strong> R${h.round} <span class="meta-text">${esc(h.mtime_str.slice(5))}</span></td>
        <td class="col-kills"><span class="k-tag ${kCls}">${esc(h.label)}</span></td>
        <td class="col-player" title="${esc(h.player_name)}">${esc(h.player_name)}</td>
        <td class="col-info">${esc(h.weapons.join(", "))} <span class="meta-text">(${h.hs_count}/${h.kills_count} HS)</span>${tagsHtml}</td>
        <td class="col-span ${eff.custom ? "custom-trim" : ""}" title="${esc(spanTitle)}">${spanTxt}</td>
        <td class="col-vars">${varHtml}</td>
        <td class="col-act"><button class="btn btn-sm" data-tl="${h.id}">${isExp ? "Hide" : "Kills"}</button></td>
      </tr>
    `);

    if (isExp) {
      const tlLines = h.kills.map((k, idx) => {
        const g = idx === 0 ? "start" : `+${k.gap_s.toFixed(1)}s`;
        const kt = k.tags.length ? ` [${k.tags.join(", ")}]` : "";
        return `<div class="tl-line"><span class="muted">${g.padStart(6)}</span>  ${esc(k.weapon.padEnd(10))} -> ${esc(k.victim)}${esc(kt)}</div>`;
      }).join("");
      const trimBar = `
        <div class="tl-trim-bar">
          <span class="meta-text">Per-clip trim:</span>
          <label class="field-inline">Lead (s)
            <input type="number" class="input input-tiny" data-trim-lead="${h.id}" min="0.5" max="20" step="0.5" value="${eff.lead}" />
          </label>
          <label class="field-inline">Tail (s)
            <input type="number" class="input input-tiny" data-trim-tail="${h.id}" min="0.5" max="20" step="0.5" value="${eff.tail}" />
          </label>
          <span class="meta-text mono">~${eff.est_duration_s}s clip (ticks ${eff.start_tick}-${eff.end_tick})</span>
          ${eff.custom ? `<button type="button" class="btn btn-sm" data-trim-reset="${h.id}">Reset</button>` : ""}
        </div>
      `;
      rows.push(`<tr class="tl-row-wrap"><td colspan="8">${tlLines}${trimBar}</td></tr>`);
    }
  }
  tbody.innerHTML = rows.join("");

  const allChecked = list.length > 0 && list.every((h) => state.selected.has(h.id));
  $("chk-all").checked = allChecked;
  updateRenderBar();
}

window.triggerScan = triggerScan;
window.searchAllPlayers = function () {
  selectPlayerValue("__all__");
};

window.setMinKills = function (n) {
  state.minKills = n;
  $("sel-min-kills").value = String(n);
  api("/api/settings", { method: "POST", body: JSON.stringify({ min_kills: n }) }).catch(() => {});
  refetchHighlightsInstant();
};
window.resetFilters = function () {
  state.activeFilter = "all";
  state.searchQuery = "";
  $("sel-filter").value = "all";
  $("inp-search").value = "";
  renderHighlights();
};

function toggleHighlight(hid, force = null) {
  const next = force === null ? !state.selected.has(hid) : force;
  if (next) {
    if (!state.selected.has(hid)) state.selected.set(hid, new Set(["live"]));
  } else {
    state.selected.delete(hid);
  }
  renderHighlights();
}

function toggleVariant(hid, vid) {
  if (!state.selected.has(hid)) {
    state.selected.set(hid, new Set(["live", vid]));
  } else {
    const s = state.selected.get(hid);
    if (s.has(vid)) {
      s.delete(vid);
      if (s.size === 0) state.selected.delete(hid);
    } else {
      s.add(vid);
    }
  }
  renderHighlights();
}

function updateRenderBar() {
  const bar = $("render-bar");
  const idle = $("render-bar-idle");
  const active = $("render-bar-active");
  if (!active.classList.contains("hidden")) {
    bar.classList.remove("hidden");
    return;
  }

  let hlCount = 0;
  let clipCount = 0;
  let estSec = 0;
  for (const [hid, vars] of state.selected.entries()) {
    const h = state.highlightIndex.get(hid);
    if (!h) continue;
    const eff = computeEffectiveTrim(h);
    hlCount++;
    clipCount += vars.size;
    for (const v of vars) {
      if (v === "cinematic" || v === "slowmo" || v === "tight") estSec += Math.round(eff.est_duration_s * 0.7 + 10);
      else if (v === "xray" || v === "lowflash_xray") estSec += Math.round(eff.est_duration_s * 2.6 + 25);
      else estSec += Math.round(eff.est_duration_s * 4.2 + 30);
    }
  }

  if (hlCount === 0) {
    bar.classList.add("hidden");
    return;
  }
  bar.classList.remove("hidden");
  idle.classList.remove("hidden");
  $("sel-summary-title").textContent = `${hlCount} selected (${clipCount} clip${clipCount === 1 ? "" : "s"})`;
  const mins = Math.max(1, Math.round(estSec / 60));
  $("sel-summary-sub").textContent = `~${mins} min -> ${state.status?.settings?.output_dir || ""}`;
}

/* ==================== STEAM SYNC / SELECTIVE DEMO DOWNLOADER ==================== */
function getSyncSelectedTabs() {
  const tabs = [];
  if ($("chk-sync-tab-premier")?.checked) tabs.push("premier");
  if ($("chk-sync-tab-competitive")?.checked) tabs.push("competitive");
  if ($("chk-sync-tab-wingman")?.checked) tabs.push("wingman");
  return tabs.length ? tabs : ["premier", "competitive"];
}

async function openSyncModal() {
  $("modal-sync").classList.remove("hidden");
  state.syncLastQrKey = "";
  const st = await pollSyncOnce();
  if (st && st.signed_in && (!st.matches || !st.matches.length) && !st.fetch?.running) {
    await triggerSyncFetch();
  }
}
window.openSyncModal = openSyncModal;

function closeSyncModal() {
  $("modal-sync").classList.add("hidden");
  clearInterval(state.syncPolling);
  state.syncPolling = null;
}

function ensureSyncPolling() {
  if (!state.syncPolling) {
    state.syncPolling = setInterval(pollSyncOnce, 700);
  }
}

async function triggerSyncFetch() {
  try {
    const tabs = getSyncSelectedTabs();
    const pages = parseInt($("sel-sync-pages").value || "2", 10);
    await api("/api/sync/fetch", {
      method: "POST",
      body: JSON.stringify({ tabs, pages }),
    });
    ensureSyncPolling();
    pollSyncOnce();
  } catch (e) {
    toast(e.message, 5000);
  }
}

async function startSyncQr() {
  try {
    state.syncLastQrKey = "";
    await api("/api/sync/qr/start", { method: "POST", body: "{}" });
    ensureSyncPolling();
    pollSyncOnce();
  } catch (e) {
    toast(e.message, 5000);
  }
}

async function cancelSyncQr() {
  await api("/api/sync/qr/cancel", { method: "POST", body: "{}" }).catch(() => {});
  pollSyncOnce();
}

async function signOutSync() {
  if (!window.confirm("Sign out of Steam Demo Sync and delete the locally encrypted session token?")) return;
  await api("/api/sync/signout", { method: "POST", body: "{}" });
  state.syncSelected.clear();
  state.syncLastQrKey = "";
  toast("Signed out of Steam Sync.");
  pollSyncOnce();
}

async function startSyncDownload() {
  const ids = Array.from(state.syncSelected);
  if (!ids.length) return;
  try {
    await api("/api/sync/download", {
      method: "POST",
      body: JSON.stringify({ match_ids: ids }),
    });
    state.wasSyncDownloading = true;
    ensureSyncPolling();
    pollSyncOnce();
  } catch (e) {
    toast(e.message, 5000);
  }
}

function getFilteredSyncMatches() {
  const all = state.syncData?.matches || [];
  const qRaw = state.syncSearch.trim();
  const qLow = qRaw.toLowerCase();
  const qNorm = normText(qRaw);
  return all.filter((m) => {
    if (state.syncOnlyGood && !m.good_game) return false;
    if (state.syncHideDl && m.already_downloaded) return false;
    if (qRaw) {
      const pNames = (m.players || []).map((p) => p.name).join(" ");
      const hay = `${m.map_display} ${m.mode} ${m.date_local} ${m.score_str} ${m.result} ${pNames}`;
      if (!hay.toLowerCase().includes(qLow) && !(qNorm && normText(hay).includes(qNorm))) return false;
    }
    return true;
  });
}

function renderSyncMatches() {
  const list = getFilteredSyncMatches();
  const tbody = $("sync-match-list");
  const dlRunning = Boolean(state.syncData?.download?.running);

  // Prune any selected match that is now already downloaded or expired
  const validMap = new Map((state.syncData?.matches || []).map((m) => [m.match_id, m]));
  for (const mid of Array.from(state.syncSelected)) {
    const rec = validMap.get(mid);
    if (!rec || rec.expired || rec.already_downloaded) {
      state.syncSelected.delete(mid);
    }
  }

  if (!list.length) {
    const msg = state.syncData?.fetch?.running
      ? "Loading recent CS2 matches from Steam..."
      : (state.syncData?.matches?.length
          ? "No matches fit the current filter."
          : "No recent matches found yet. Click 'Refresh Matches'.");
    tbody.innerHTML = `<tr><td colspan="7" class="meta-text" style="text-align:center;padding:18px;">${esc(msg)}</td></tr>`;
  } else {
    tbody.innerHTML = list.map((m) => {
      const canDl = !m.expired && !m.already_downloaded;
      const checked = canDl && state.syncSelected.has(m.match_id);
      const resCls = m.result === "W" ? "win" : m.result === "L" ? "loss" : m.result === "T" ? "tie" : "";
      const resHtml = m.result
        ? `<span class="res-tag ${resCls}">${esc(m.result)}</span><span class="mono">${esc(m.score_str)}</span>`
        : `<span class="mono meta-text">${esc(m.score_str || "-")}</span>`;

      let statsHtml = `<span class="meta-text">-</span>`;
      if (m.my_stats) {
        const s = m.my_stats;
        const stCls = m.good_game ? "stat-good" : (s.kd < 0.85 ? "stat-rough" : "");
        const mvpTxt = s.mvps > 0 ? ` · ${s.mvps}★` : "";
        const hsTxt = s.hsp > 0 ? ` · ${s.hsp}%` : "";
        statsHtml = `<span class="mono ${stCls}">${s.kills}-${s.assists}-${s.deaths}</span> <span class="meta-text mono">(${s.kd.toFixed(2)}${mvpTxt}${hsTxt})</span>`;
      }

      const others = (m.players || []).filter((p) => !p.is_me);
      const previewPlayers = others.slice(0, 4).map((p) => p.name).join(", ") + (others.length > 4 ? ` +${others.length - 4}` : "");
      const fullRoster = (m.players || [])
        .map((p) => `${p.is_me ? "* " : ""}${p.name} (${p.kills}-${p.deaths})`)
        .join("\n");

      let statusHtml = `<span class="st-miss">New</span>`;
      if (m.already_downloaded) statusHtml = `<span class="st-ok">Downloaded</span>`;
      else if (m.expired) statusHtml = `<span class="meta-text" title="Valve removes match demos after ~30 days">Expired</span>`;

      return `
        <tr class="sync-row ${checked ? "selected" : ""} ${canDl ? "" : "disabled"}" data-sync-row="${esc(m.match_id)}">
          <td><input type="checkbox" data-sync-chk="${esc(m.match_id)}" ${checked ? "checked" : ""} ${canDl && !dlRunning ? "" : "disabled"} /></td>
          <td class="mono meta-text">${esc((m.date_local || "").slice(5))}</td>
          <td><strong>${esc(m.map_display)}</strong> <span class="meta-text">${esc(m.mode)}</span></td>
          <td>${resHtml}</td>
          <td>${statsHtml}</td>
          <td class="sync-players-cell" title="${esc(fullRoster)}">${esc(previewPlayers)}</td>
          <td>${statusHtml}</td>
        </tr>
      `;
    }).join("");
  }

  const selCnt = state.syncSelected.size;
  const dlBtn = $("btn-sync-download");
  dlBtn.disabled = dlRunning || selCnt === 0;
  dlBtn.textContent = dlRunning ? "Downloading..." : `Download Selected (${selCnt})`;
  $("sync-sel-note").textContent = selCnt > 0
    ? `${selCnt} match${selCnt === 1 ? "" : "es"} selected -> saves into replays/ & auto-scans`
    : "Check the matches you want to download (skip rough games).";
}

async function pollSyncOnce() {
  try {
    const st = await api("/api/sync/status");
    state.syncData = st;

    const loginView = $("sync-login-view");
    const matchView = $("sync-matches-view");

    if (!st.signed_in) {
      loginView.classList.remove("hidden");
      matchView.classList.add("hidden");

      const auth = st.auth || {};
      const qrActive = Boolean(auth.active);
      $("btn-sync-qr-start").disabled = qrActive;
      $("btn-sync-qr-cancel").classList.toggle("hidden", !qrActive);

      const qrBox = $("sync-qr-box");
      if (auth.qr_matrix && auth.qr_matrix.length) {
        qrBox.classList.remove("hidden");
        $("sync-qr-msg").textContent = auth.message || "Scan with the Steam Mobile App.";
        const qk = auth.qr_matrix.join("");
        if (qk !== state.syncLastQrKey) {
          state.syncLastQrKey = qk;
          drawQrCanvas(auth.qr_matrix, "sync-qr-canvas");
        }
      } else {
        qrBox.classList.add("hidden");
      }

      const errEl = $("sync-login-err");
      if (auth.error) {
        errEl.className = "meta-text st-err";
        errEl.textContent = auth.error;
        errEl.classList.remove("hidden");
      } else if (auth.active && (!auth.qr_matrix || !auth.qr_matrix.length)) {
        errEl.className = "meta-text";
        errEl.textContent = auth.message || "Contacting Steam...";
        errEl.classList.remove("hidden");
      } else {
        errEl.classList.add("hidden");
      }

      if (!qrActive && state.syncPolling) {
        clearInterval(state.syncPolling);
        state.syncPolling = null;
      }
      return st;
    }

    // Signed in view
    loginView.classList.add("hidden");
    matchView.classList.remove("hidden");
    $("sync-account-name").textContent = st.account_name || st.steamid64 || "Signed In";

    const fetchSt = st.fetch || {};
    $("btn-sync-refresh").disabled = Boolean(fetchSt.running);
    const fsEl = $("sync-fetch-status");
    if (fetchSt.error) {
      fsEl.className = "meta-text st-err mb8";
      fsEl.textContent = fetchSt.error;
    } else {
      fsEl.className = "meta-text mb8";
      fsEl.textContent = fetchSt.message || "";
    }

    const dl = st.download || {};
    const dlBox = $("sync-dl-box");
    const dlCancel = $("btn-sync-dl-cancel");
    if (dl.running || (dl.status_line && (dl.completed_files?.length || dl.failed?.length || dl.error))) {
      dlBox.classList.remove("hidden");
      const overallPct = dl.running
        ? Math.round((((dl.done || 0) + (dl.file_pct || 0) / 100) / Math.max(1, dl.total || 1)) * 100)
        : 100;
      $("sync-dl-bar").style.width = `${Math.min(100, overallPct)}%`;
      const mbTxt = dl.running && dl.total_mb > 0 ? ` (${dl.downloaded_mb}/${dl.total_mb} MB)` : "";
      $("sync-dl-status").textContent = `${dl.status_line || ""}${mbTxt}`;
      dlCancel.classList.toggle("hidden", !dl.running);
    } else {
      dlBox.classList.add("hidden");
    }

    renderSyncMatches();

    if (state.wasSyncDownloading && !dl.running) {
      state.wasSyncDownloading = false;
      const doneCnt = (dl.completed_files || []).length;
      if (doneCnt > 0) {
        toast(`Downloaded ${doneCnt} demo(s) — scanning for highlights...`, 4000);
        await refreshStatus();
        clearInterval(state.scanPolling);
        $("scan-progress").classList.remove("hidden");
        state.scanPolling = setInterval(pollScanStatus, 450);
        pollScanStatus();
      } else if (dl.failed?.length) {
        toast(`Download failed: ${dl.failed[0]}`, 6000);
      }
    }

    const stillBusy = Boolean(fetchSt.running || dl.running || st.auth?.active);
    if (!stillBusy && state.syncPolling) {
      clearInterval(state.syncPolling);
      state.syncPolling = null;
    }
    return st;
  } catch (e) {
    clearInterval(state.syncPolling);
    state.syncPolling = null;
    return null;
  }
}

/* ==================== RENDERING & GUIDED BUILD SWITCH ==================== */
window.openCs2InSteam = async function () {
  try {
    await api("/api/steam/open-cs2", { method: "POST", body: "{}" });
  } catch (e) {
    toast(e.message, 4000);
  }
};

function renderExtraBuildsList(builds) {
  const el = $("extra-builds-list");
  if (!el) return;
  const extras = (builds || []).filter((b) => !b.is_main);
  if (!extras.length) {
    el.innerHTML = `<div class="meta-text">None added. Click "Install / Archive Builds" to automate multi-build folders, or let CS2 Clipper guide Steam Beta switches on demand.</div>`;
    return;
  }
  el.innerHTML = extras.map((b) => {
    const jsPath = esc(b.csgo_dir.replace(/\\/g, "\\\\"));
    return `
      <div class="extra-build-row">
        <div style="min-width:0;">
          <strong>v${esc(b.patch_version)}</strong> <span class="meta-text">(proto ${esc(b.protocol || "?")})</span>
          <div class="meta-text mono" style="overflow:hidden;text-overflow:ellipsis;">${esc(b.csgo_dir)}</div>
        </div>
        <div class="bar-group" style="flex-shrink:0;">
          <button class="btn btn-sm" onclick="openBuildFolder('${jsPath}')">Open</button>
          <button class="btn btn-sm" onclick="removeExtraBuild('${jsPath}')" title="Unregister without deleting files">Remove</button>
          <button class="btn btn-sm btn-danger" onclick="deleteExtraBuild('${jsPath}', '${esc(b.patch_version)}')" title="Delete archived build folder from disk">Delete</button>
        </div>
      </div>
    `;
  }).join("");
}

window.openBuildFolder = async function (dir) {
  try {
    await api("/api/builds/open-folder", { method: "POST", body: JSON.stringify({ path: dir }) });
  } catch (e) {
    toast(e.message, 4000);
  }
};

window.removeExtraBuild = async function (dir) {
  await api("/api/builds/remove", { method: "POST", body: JSON.stringify({ csgo_dir: dir }) });
  await refreshStatus();
  if (state.demosScanned > 0) refetchHighlightsInstant();
};

window.deleteExtraBuild = async function (dir, ver) {
  if (!window.confirm(`Permanently delete archived CS2 v${ver} files from disk?\n\n${dir}\n\n(Any NTFS-hardlinked files shared with other archived builds stay intact.)`)) {
    return;
  }
  try {
    await api("/api/builds/delete", { method: "POST", body: JSON.stringify({ csgo_dir: dir }) });
    await refreshStatus();
    if (state.demosScanned > 0) refetchHighlightsInstant();
    toast(`Deleted archived build v${ver}.`);
  } catch (e) {
    toast(e.message, 5500);
  }
};

/* ==================== MULTI-BUILD ARCHIVER MODAL ==================== */
function getSelectedBaMode() {
  const checked = document.querySelector('input[name="ba-mode"]:checked');
  return checked ? checked.value : "guided";
}

async function openBuildsModal() {
  $("modal-builds").classList.remove("hidden");
  $("modal-build-warn").classList.add("hidden");
  await refreshBuildsCatalog("", true);
  const ast = await api("/api/builds/archive/status");
  if (ast.running) {
    showBaActiveView();
    startBaPolling();
  } else {
    showBaConfigView();
  }
}

function showBaConfigView() {
  $("ba-config-view").classList.remove("hidden");
  $("ba-active-view").classList.add("hidden");
}

function showBaActiveView() {
  $("ba-config-view").classList.add("hidden");
  $("ba-active-view").classList.remove("hidden");
}

async function refreshBuildsCatalog(overrideRoot = "", initSelection = false) {
  const qs = overrideRoot ? `?archive_root=${encodeURIComponent(overrideRoot)}` : "";
  const cat = await api(`/api/builds/catalog${qs}`);
  state.buildsCatalog = cat;
  $("ba-root-input").value = cat.archive_root || "";

  const vol = cat.volume || {};
  const hlTxt = vol.supports_hardlinks
    ? `NTFS hardlink dedup: ON (extra builds ~4-12 GB)`
    : `${vol.filesystem || "Unknown"} — hardlink dedup unavailable (each build ~66 GB)`;
  const hlCls = vol.supports_hardlinks ? "st-ok" : "st-miss";
  $("ba-disk-info").innerHTML =
    `Drive ${esc(vol.drive || "?")} (${esc(vol.filesystem || "?")}) — <strong>${vol.free_gb ?? 0} GB free</strong> / ${vol.total_gb ?? 0} GB total | ` +
    `<span class="${hlCls}">${esc(hlTxt)}</span> | Archived in folder: ${cat.existing_in_root_count || 0}`;

  if (initSelection) {
    state.baSelected.clear();
    for (const b of cat.branches || []) {
      if (b.is_major_checkpoint && !b.already_archived) {
        state.baSelected.add(b.name);
      }
    }
  }
  renderBaBranchTable();
  updateBaEstimate();
}

function renderBaBranchTable() {
  const cat = state.buildsCatalog;
  if (!cat) return;
  const tbody = $("ba-branch-list");
  tbody.innerHTML = (cat.branches || []).map((b) => {
    const chk = state.baSelected.has(b.name) ? "checked" : "";
    let statusHtml = "";
    if (b.already_archived) {
      statusHtml = `<span class="st-ok">Archived</span> <span class="meta-text mono">${esc(b.archived_csgo_dir || "")}</span>`;
    } else if (b.is_active_in_steam) {
      statusHtml = `<span class="st-miss">Active in Steam now</span>`;
    } else if (b.covered_by_live) {
      statusHtml = `<span class="meta-text">Covered by Live CS2 (optional)</span>`;
    } else {
      statusHtml = `<span class="meta-text">Not archived</span>`;
    }
    const eraTag = b.is_major_checkpoint
      ? `<strong>Major checkpoint</strong>${b.date ? ` (${esc(b.date)})` : ""}`
      : `Minor patch${b.date ? ` (${esc(b.date)})` : ""}`;
    return `
      <tr>
        <td><input type="checkbox" data-ba-branch="${esc(b.name)}" ${chk} /></td>
        <td class="mono"><strong>${esc(b.name)}</strong></td>
        <td>${eraTag} <span class="meta-text">proto ${b.protocol}</span></td>
        <td>${statusHtml}</td>
      </tr>
    `;
  }).join("");
}

function updateBaEstimate() {
  const cat = state.buildsCatalog;
  if (!cat) return;
  const mode = getSelectedBaMode();
  const seed = $("ba-seed-local").checked;
  $("ba-seed-wrap").style.opacity = mode === "depotdownloader" ? "1" : "0.5";

  const count = state.baSelected.size;
  const vol = cat.volume || {};
  const existing = cat.existing_in_root_count || 0;
  const supportsHl = Boolean(vol.supports_hardlinks);

  const BASE = 66.0;
  const EXTRA = 10.0;
  const naive = count * BASE;
  let finalGb = 0;
  let peakGb = 0;
  if (count > 0) {
    if (!supportsHl) {
      finalGb = naive;
      peakGb = naive;
    } else {
      finalGb = existing > 0 ? count * EXTRA : BASE + Math.max(0, count - 1) * EXTRA;
      if (mode === "depotdownloader") {
        peakGb = (existing > 0 || count > 1) ? (finalGb - EXTRA) + BASE : BASE;
      } else {
        peakGb = finalGb;
      }
    }
  }
  const saved = Math.max(0, naive - finalGb);
  const freeGb = Number(vol.free_gb || 0);
  const tight = count > 0 && freeGb < peakGb;

  const lines = [];
  if (count === 0) {
    lines.push(`<div>Select one or more branches above (or click <strong>Archive Current Build Now</strong>).</div>`);
  } else {
    lines.push(
      `<div><strong>${count} branch(es) selected</strong> -> Est. <strong>~${Math.round(finalGb)} GB</strong> final disk space` +
      (saved > 0 ? ` (saves ~${Math.round(saved)} GB vs ${Math.round(naive)} GB full copies via NTFS hardlinks)` : "") +
      `. Peak space needed: <strong>~${Math.round(peakGb)} GB</strong> | Drive ${esc(vol.drive || "?")} free: <strong>${freeGb.toFixed(1)} GB</strong>.</div>`
    );
    if (tight) {
      lines.push(`<div class="st-err">Warning: Target drive may not have enough free space (${freeGb.toFixed(1)} GB free vs ~${Math.round(peakGb)} GB peak). Pick a larger drive or select fewer branches.</div>`);
    }
  }

  if (mode === "depotdownloader") {
    lines.push(
      `<div style="margin-top:4px;"><strong>DepotDownloader notice:</strong> Downloads official open-source <code>SteamRE/DepotDownloader</code> (~32 MB, HTTPS + SHA-256) and uses Steam Mobile App QR sign-in. CS2 Clipper never sees your password or token; DepotDownloader caches its login token in Windows per-user .NET IsolatedStorage so remaining branches run unattended without touching your live CS2 install.</div>`
    );
  } else {
    lines.push(
      `<div style="margin-top:4px;"><strong>Safe isolation:</strong> Snapshots never hardlink to Steam's live CS2 folder (only across sibling builds inside your Archive Folder), and skip <code>replays/</code>, workshop addons, and logs.</div>`
    );
  }

  $("ba-estimate-box").innerHTML = lines.join("");
  $("btn-ba-start").disabled = count === 0;
  $("btn-ba-start").textContent = mode === "depotdownloader"
    ? `Download ${count} Build${count === 1 ? "" : "s"} (DepotDownloader)`
    : `Archive ${count} Build${count === 1 ? "" : "s"} (Guided Steam)`;
}

function drawQrCanvas(matrix, canvasId = "ba-qr-canvas") {
  const canvas = $(canvasId);
  if (!canvas || !matrix || !matrix.length) return;
  const rows = matrix.length;
  const cols = matrix[0].length;
  const scale = Math.max(3, Math.floor(220 / Math.max(rows, cols)));
  const pad = 2 * scale;
  canvas.width = cols * scale + pad * 2;
  canvas.height = rows * scale + pad * 2;
  const ctx = canvas.getContext("2d");
  ctx.fillStyle = "#ffffff";
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  ctx.fillStyle = "#000000";
  for (let r = 0; r < rows; r++) {
    const row = matrix[r];
    for (let c = 0; c < row.length; c++) {
      if (row[c] === "1") {
        ctx.fillRect(pad + c * scale, pad + r * scale, scale, scale);
      }
    }
  }
}

async function startBuildArchival(modeOverride = null) {
  const mode = modeOverride || getSelectedBaMode();
  const archiveRoot = $("ba-root-input").value.trim();
  const branches = Array.from(state.baSelected);
  const seed = $("ba-seed-local").checked;
  if (mode !== "current" && !branches.length) {
    toast("Select at least one branch first.");
    return;
  }
  try {
    await api("/api/builds/archive/start", {
      method: "POST",
      body: JSON.stringify({ mode, archive_root: archiveRoot, branches, seed_from_local: seed }),
    });
    state.baLastQrKey = "";
    showBaActiveView();
    startBaPolling();
  } catch (e) {
    toast(e.message, 6000);
  }
}

function startBaPolling() {
  clearInterval(state.baPolling);
  pollBaOnce();
  state.baPolling = setInterval(pollBaOnce, 800);
}

async function pollBaOnce() {
  const st = await api("/api/builds/archive/status");
  $("ba-progress-bar").style.width = `${Math.min(100, st.progress_pct || 0)}%`;
  $("ba-status-line").textContent = st.status_line || "";

  const phaseLabels = {
    waiting_steam: `Waiting for Steam Beta ${st.current_branch}`,
    restore_steam: "Restore Steam Beta to Live",
    downloading_dd: `DepotDownloader [${st.current_index}/${st.total_branches}] ${st.current_branch}`,
    qr_login: "Waiting for Steam Mobile QR Scan",
    seeding: `Pre-seeding [${st.current_index}/${st.total_branches}] ${st.current_branch}`,
    snapshotting: `Snapshotting [${st.current_index}/${st.total_branches}] ${st.current_branch}`,
    deduplicating: `NTFS Hardlink Deduplicating ${st.current_branch}`,
    done: "Archival Complete",
    cancelled: "Archival Cancelled",
    error: "Archival Error",
  };
  $("ba-cur-title").textContent = phaseLabels[st.phase] || st.phase || "Working...";
  const statsParts = [];
  if (st.bytes_written_gb > 0) statsParts.push(`${st.bytes_written_gb.toFixed(1)} GB written`);
  if (st.bytes_saved_gb > 0) statsParts.push(`${st.bytes_saved_gb.toFixed(1)} GB saved via hardlinks`);
  $("ba-cur-stats").textContent = statsParts.join(" | ");

  const sw = st.waiting_for_steam;
  const swBox = $("ba-steam-wait");
  if (sw) {
    swBox.classList.remove("hidden");
    if (sw.is_restore_step) {
      $("ba-sw-title").textContent = `Done archiving — switch CS2 Beta back to "${sw.target_display}"`;
      $("ba-sw-steps").textContent = `Steam -> Right-click Counter-Strike 2 -> Properties -> Betas -> select "${sw.target_display}".`;
      $("btn-ba-skip").textContent = "Done / Leave on Beta";
    } else {
      $("ba-sw-title").textContent = `Switch CS2 Beta to "${sw.target_display}"`;
      $("ba-sw-steps").textContent = `Steam -> Right-click Counter-Strike 2 -> Properties -> Betas -> select "${sw.target_display}". Snapshotting starts automatically once Steam finishes.`;
      $("btn-ba-skip").textContent = "Skip Branch";
    }
    if (sw.steam_updating) {
      const dl = sw.total_mb > 0 ? `${sw.downloaded_mb} / ${sw.total_mb} MB (${sw.progress_pct}%)` : `${sw.progress_pct}%`;
      $("ba-sw-status").textContent = `Steam updating CS2: ${dl}...`;
    } else {
      $("ba-sw-status").textContent = `Currently installed: ${sw.current_patch} (Beta: ${sw.current_beta}) — watching Steam...`;
    }
  } else {
    swBox.classList.add("hidden");
  }

  const qrBox = $("ba-qr-box");
  if (st.qr_matrix && st.qr_matrix.length) {
    qrBox.classList.remove("hidden");
    $("ba-qr-msg").textContent = st.qr_message || "Scan with the Steam Mobile App.";
    const qk = st.qr_matrix.join("");
    if (qk !== state.baLastQrKey) {
      state.baLastQrKey = qk;
      drawQrCanvas(st.qr_matrix);
    }
  } else {
    qrBox.classList.add("hidden");
  }

  $("ba-item-pills").innerHTML = (st.items || []).map((it) => {
    const s = it.status === "done" ? "OK" : it.status === "running" ? "..." : it.status === "failed" ? "ERR" : "-";
    const extra = it.saved_gb > 0 ? ` (-${it.saved_gb}GB)` : "";
    return `<span class="job-item ${it.status}" title="${esc(it.error || it.csgo_dir || "")}">[${s}] ${esc(it.branch)}${extra}</span>`;
  }).join("");

  const logsEl = $("ba-logs");
  logsEl.textContent = (st.logs || []).join("\n");
  logsEl.scrollTop = logsEl.scrollHeight;

  $("btn-ba-abort").classList.toggle("hidden", !st.running);
  $("ba-done-foot").classList.toggle("hidden", st.running);

  if (!st.running) {
    clearInterval(state.baPolling);
    await refreshStatus();
    if (state.demosScanned > 0) refetchHighlightsInstant();
  }
}

function getSelectedRenderItems() {
  const items = [];
  for (const [hid, vars] of state.selected.entries()) {
    const h = state.highlightIndex.get(hid);
    if (h && vars.size > 0) {
      const eff = computeEffectiveTrim(h);
      const hlOut = eff.custom
        ? { ...h, start_tick: eff.start_tick, end_tick: eff.end_tick, est_duration_s: eff.est_duration_s }
        : h;
      items.push({ highlight: hlOut, variants: Array.from(vars) });
    }
  }
  return items;
}

async function beginRenderFlow() {
  const items = getSelectedRenderItems();
  if (!items.length) return;
  try {
    const plan = await api("/api/render/plan", { method: "POST", body: JSON.stringify({ items }) });
    if (plan.needs_switch) {
      const lines = [];
      let step = 1;
      for (const g of plan.groups) {
        const tag = g.needs_switch ? `[Switch Steam Beta -> ${g.target_beta || "None (Live)"}]` : "[Ready now]";
        lines.push(`<div><strong>Step ${step++}:</strong> ${esc(g.label)} — ${g.clip_count} clip(s) <span class="meta-text">${esc(tag)}</span></div>`);
      }
      if (plan.will_need_restore) {
        lines.push(`<div><strong>Step ${step}:</strong> Switch Steam Beta back to <code>${esc(plan.initial_display)}</code> when finished</div>`);
      }
      $("build-warn-plan").innerHTML = lines.join("");
      $("modal-build-warn").classList.remove("hidden");
      return;
    }
    await startRender(false);
  } catch (e) {
    toast(e.message, 5000);
  }
}

async function startRender(allowCloseCs2 = false) {
  const items = getSelectedRenderItems();
  if (!items.length) return;

  try {
    await api("/api/render/start", {
      method: "POST",
      body: JSON.stringify({ items, allow_close_cs2: allowCloseCs2 }),
    });
    $("modal-cs2").classList.add("hidden");
    $("modal-build-warn").classList.add("hidden");
    state.wasRendering = true;
    startRenderPolling();
  } catch (e) {
    if (e.status === 409 && e.message === "CS2_RUNNING") {
      $("modal-cs2").classList.remove("hidden");
    } else {
      toast(e.message, 5000);
    }
  }
}

function startRenderPolling() {
  clearInterval(state.renderPolling);
  pollRenderOnce();
  state.renderPolling = setInterval(pollRenderOnce, 1000);
}

async function pollRenderOnce() {
  const st = await api("/api/render/status");
  const bar = $("render-bar");
  const idle = $("render-bar-idle");
  const active = $("render-bar-active");
  const bwBox = $("render-build-wait");

  if (st.running || (st.jobs && st.jobs.length > 0 && state.wasRendering)) {
    bar.classList.remove("hidden");
    idle.classList.add("hidden");
    active.classList.remove("hidden");

    const wb = st.waiting_for_build;
    if (wb) {
      bwBox.classList.remove("hidden");
      if (wb.is_restore_step) {
        $("bw-title").textContent = `Clips done — switch CS2 Beta back to "${wb.target_display}"`;
        $("bw-steps").textContent = `Steam -> Right-click Counter-Strike 2 -> Properties -> Betas -> select "${wb.target_display}" (required before live matchmaking).`;
        $("btn-bw-skip").textContent = "Done / Leave on Beta";
      } else {
        $("bw-title").textContent = `Switch CS2 to "${wb.target_display}" (${wb.clips_waiting} clip${wb.clips_waiting === 1 ? "" : "s"} waiting)`;
        $("bw-steps").textContent = `Steam -> Right-click Counter-Strike 2 -> Properties -> Betas -> select "${wb.target_display}". Rendering resumes automatically once Steam finishes.`;
        $("btn-bw-skip").textContent = "Skip This Build";
      }
      if (wb.steam_updating) {
        const dl = wb.total_mb > 0 ? `${wb.downloaded_mb} / ${wb.total_mb} MB (${wb.progress_pct}%)` : `${wb.progress_pct}%`;
        $("bw-steam-status").textContent = `Steam updating CS2: ${dl}...`;
      } else {
        $("bw-steam-status").textContent = `Currently installed: ${wb.current_patch} (Beta: ${wb.current_beta}) — watching Steam...`;
      }
    } else {
      bwBox.classList.add("hidden");
    }

    const doneCount = st.jobs.filter((j) => ["done", "failed", "cancelled"].includes(j.status)).length;
    const pct = st.total_jobs > 0 ? Math.round(((doneCount + (st.running ? 0.35 : 0)) / st.total_jobs) * 100) : 0;
    $("render-progress-bar").style.width = `${Math.min(100, pct)}%`;
    $("render-cur-label").textContent = st.running
      ? (wb ? (wb.is_restore_step ? "Waiting for Steam beta restore..." : `Waiting for build ${wb.target_display}...`) : `[${st.current_index}/${st.total_jobs}] ${st.current_label}`)
      : st.error || st.status_line;
    $("render-status-line").textContent = st.status_line;
    $("btn-render-cancel").textContent = st.running ? "Cancel" : "Close";
    const failCount = st.failed_count ?? st.jobs.filter((j) => j.status === "failed").length;
    $("btn-render-retry").classList.toggle("hidden", st.running || failCount <= 0);
    if (failCount > 0) $("btn-render-retry").textContent = `Retry Failed (${failCount})`;

    $("render-job-pills").innerHTML = st.jobs.map((j) => {
      const s = j.status === "done" ? "OK" : j.status === "running" ? "..." : j.status === "failed" ? "ERR" : "-";
      const t = j.elapsed_s ? ` ${j.elapsed_s}s` : "";
      return `<span class="job-item ${j.status}" title="${esc(j.error || j.filename)}">[${s}] ${esc(j.label)}${t}</span>`;
    }).join("");

    const logsEl = $("render-logs");
    logsEl.textContent = (st.logs || []).join("\n");
    logsEl.scrollTop = logsEl.scrollHeight;

    if (!st.running && state.wasRendering) {
      clearInterval(state.renderPolling);
      refreshClips();
      refreshStatus();
      if (state.demosScanned > 0) refetchHighlightsInstant();
      toast("Render finished.");
    }
  }
}

/* ==================== EXPORTS ==================== */
function switchToTab(tabName) {
  document.querySelectorAll(".tab").forEach((b) => b.classList.toggle("active", b.dataset.tab === tabName));
  document.querySelectorAll(".view").forEach((v) => v.classList.toggle("active", v.id === `view-${tabName}`));
}

async function openExportedClip(name) {
  switchToTab("clips");
  await refreshClips(name);
}

async function refreshClips(preferName = null) {
  const data = await api("/api/clips");
  $("clips-folder-path").textContent = data.output_dir || "";
  const clips = data.clips || [];
  state.clips = clips;
  $("tab-clips-count").textContent = String(clips.length);

  const listEl = $("clips-list");
  if (!clips.length) {
    listEl.innerHTML = `<div class="empty-box">No exported clips yet.</div>`;
    state.selectedClip = null;
    $("player-wrap").classList.add("hidden");
    $("player-placeholder").classList.remove("hidden");
    const vid = $("clip-video");
    vid.pause();
    vid.removeAttribute("src");
    vid.load();
    return;
  }

  // Verify previously selected clip still exists on disk
  if (state.selectedClip && !clips.some((c) => c.name === state.selectedClip.name)) {
    state.selectedClip = null;
  }

  listEl.innerHTML = clips.map((c) => `
    <div class="clip-row ${state.selectedClip?.name === c.name ? "active" : ""}" data-clip="${esc(c.name)}">
      <img class="clip-thumb" src="${esc(c.thumb_url)}" alt="" loading="lazy" onerror="this.style.display='none'" />
      <div class="clip-meta">
        <div class="clip-name">${esc(c.name)}</div>
        <div class="clip-sub"><span>${c.size_mb} MB · ${esc(c.variant_tag || "Clip")}</span><span>${esc(c.mtime_str)}</span></div>
      </div>
    </div>
  `).join("");

  listEl.querySelectorAll(".clip-row").forEach((el) => {
    el.addEventListener("click", () => {
      const found = clips.find((c) => c.name === el.dataset.clip);
      if (found) selectClip(found);
    });
  });

  if (preferName) {
    const found = clips.find((c) => c.name === preferName);
    if (found) { selectClip(found); return; }
  }
  if (!state.selectedClip && clips.length) selectClip(clips[0]);
  else if (state.selectedClip) {
    const updated = clips.find((c) => c.name === state.selectedClip.name);
    if (updated) selectClip(updated);
  }
}

function selectClip(clip, preserveTime = null) {
  state.selectedClip = clip;
  $("player-placeholder").classList.add("hidden");
  $("player-wrap").classList.remove("hidden");
  if (!state.wasCompressingDiscord) {
    $("discord-status").classList.add("hidden");
  }
  $("player-title").textContent = clip.name;
  $("player-info").textContent = `${clip.size_mb} MB — ${clip.mtime_str}`;

  // Sibling A/B variant quick-switcher
  const sibBar = $("player-siblings");
  const sibs = clip.siblings || [];
  if (sibs.length >= 2) {
    sibBar.innerHTML = `<span class="meta-text">Variants:</span>` + sibs.map((s) =>
      `<button type="button" class="sib-btn ${s.name === clip.name ? "active" : ""}" data-sib-clip="${esc(s.name)}" title="${esc(s.name)} (${s.size_mb} MB)">${esc(s.tag)} (${s.size_mb} MB)</button>`
    ).join("");
    sibBar.classList.remove("hidden");
  } else {
    sibBar.classList.add("hidden");
  }

  const vid = $("clip-video");
  if (vid.getAttribute("src") !== clip.url) {
    $("inp-trim-in").value = "0";
    $("inp-trim-out").value = "0";
    vid.src = clip.url;
    if (preserveTime !== null && Number.isFinite(preserveTime)) {
      const onMeta = () => {
        try { vid.currentTime = Math.min(preserveTime, vid.duration || preserveTime); } catch (_) {}
        vid.removeEventListener("loadedmetadata", onMeta);
      };
      vid.addEventListener("loadedmetadata", onMeta);
    }
  }
  document.querySelectorAll(".clip-row").forEach((el) => {
    el.classList.toggle("active", el.dataset.clip === clip.name);
  });
}

async function saveQuickTrim() {
  if (!state.selectedClip) return;
  const startS = Math.max(0, parseFloat($("inp-trim-in").value) || 0);
  const endS = parseFloat($("inp-trim-out").value) || 0;
  if (endS <= startS + 0.25) {
    toast("Out time must be at least 0.25s after In time.");
    return;
  }
  const btn = $("btn-trim-save");
  btn.disabled = true;
  try {
    const res = await api("/api/clips/trim", {
      method: "POST",
      body: JSON.stringify({ name: state.selectedClip.name, start_s: startS, end_s: endS }),
    });
    await refreshClips(res.name);
    toast(`Saved lossless cut: ${res.name} (${res.size_mb} MB)`);
  } catch (e) {
    toast(e.message, 5000);
  } finally {
    btn.disabled = false;
  }
}

async function handleDroppedDemos(fileList) {
  const files = Array.from(fileList || []).filter((f) => /\.(dem|gz|bz2|zip)$/i.test(f.name));
  if (!files.length) {
    toast("Drop .dem, .dem.gz, .dem.bz2, or .zip demo files.", 3500);
    return;
  }
  toast(`Importing ${files.length} dropped file(s)...`, 4000);
  let totalAdded = 0;
  const errs = [];
  for (const f of files) {
    try {
      const res = await fetch("/api/demos/upload", {
        method: "POST",
        headers: {
          "X-CS2C-Token": API_TOKEN,
          "X-File-Name": encodeURIComponent(f.name),
        },
        body: f,
      });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
      totalAdded += data.total_count || 1;
    } catch (e) {
      errs.push(`${f.name}: ${e.message}`);
    }
  }
  if (errs.length) toast(`Import warning: ${errs.join("; ")}`, 6000);
  if (totalAdded > 0) {
    toast(`Imported ${totalAdded} demo(s) — scanning...`, 3000);
    switchToTab("highlights");
    triggerScan();
  }
}

function setDiscordButtonsBusy(busy) {
  $("btn-discord-10").disabled = busy;
  $("btn-discord-25").disabled = busy;
}

async function makeDiscordCopy(mb) {
  if (!state.selectedClip) return;
  const note = $("discord-status");
  note.textContent = `Starting 2-pass compression under ${mb} MB...`;
  note.classList.remove("hidden");
  setDiscordButtonsBusy(true);
  try {
    await api("/api/clips/discord", {
      method: "POST",
      body: JSON.stringify({ name: state.selectedClip.name, mb }),
    });
    state.wasCompressingDiscord = true;
    clearInterval(state.discordPolling);
    state.discordPolling = setInterval(pollDiscordOnce, 500);
    pollDiscordOnce();
  } catch (e) {
    setDiscordButtonsBusy(false);
    note.textContent = `Error: ${e.message}`;
  }
}

async function pollDiscordOnce() {
  try {
    const st = await api("/api/clips/discord/status");
    const note = $("discord-status");
    if (st.running) {
      state.wasCompressingDiscord = true;
      setDiscordButtonsBusy(true);
      note.textContent = st.message || "Compressing for Discord...";
      note.classList.remove("hidden");
      if (!state.discordPolling) {
        state.discordPolling = setInterval(pollDiscordOnce, 500);
      }
      return;
    }
    if (state.wasCompressingDiscord) {
      state.wasCompressingDiscord = false;
      clearInterval(state.discordPolling);
      state.discordPolling = null;
      setDiscordButtonsBusy(false);
      if (st.error) {
        note.textContent = `Error: ${st.error}`;
        note.classList.remove("hidden");
      } else if (st.output_name) {
        note.textContent = st.message || `Saved: ${st.output_name}`;
        note.classList.remove("hidden");
        await refreshClips(st.output_name);
        toast(`Discord copy ready (${st.size_mb} MB) — click Copy File to paste!`);
      }
    }
  } catch (_) {}
}

async function copySelectedClip() {
  if (!state.selectedClip) return;
  try {
    await api("/api/clips/copy", {
      method: "POST",
      body: JSON.stringify({ name: state.selectedClip.name }),
    });
    toast("Copied MP4 to clipboard — press Ctrl+V in Discord or Explorer.", 3500);
  } catch (e) {
    toast(e.message, 4500);
  }
}

async function deleteSelectedClip() {
  if (!state.selectedClip) return;
  const name = state.selectedClip.name;
  if (!window.confirm(`Permanently delete clip?\n\n${name}`)) return;
  try {
    // Release any active video player range request before removing the file on Windows
    const vid = $("clip-video");
    vid.pause();
    vid.removeAttribute("src");
    vid.load();
    await api("/api/clips/delete", {
      method: "POST",
      body: JSON.stringify({ name }),
    });
    state.selectedClip = null;
    await refreshClips();
    toast(`Deleted ${name}`);
  } catch (e) {
    toast(e.message, 4500);
  }
}

/* ==================== SETTINGS ==================== */
const SETTING_KEYS = [
  "graphics_preset", "fps", "blur_output_fps", "render_res", "stretch", "quality", "discord_mb",
  "gpu_encode", "background_cs2", "loudnorm", "notify_done",
  "blur", "blur_amount", "blur_interp_fps", "blur_block_size", "blur_weighting",
  "lead_sec", "tail_sec", "smart_trim", "tight_gap_sec",
  "radar", "hud", "overhead_mode", "flash_opacity",
  "trueview", "show_trueview_badge", "xray", "win_panel", "real_names",
  "real_avatars", "match_crosshair", "show_loadout", "show_chat", "mute_music",
  "output_dir", "csgo_dir_override",
];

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
}

function collectSettingsForm() {
  const out = {};
  for (const k of SETTING_KEYS) {
    const el = $(`cfg-${k}`);
    if (!el) continue;
    if (el.type === "checkbox") out[k] = el.checked;
    else if (["fps", "blur_output_fps", "quality", "discord_mb", "blur_interp_fps", "blur_block_size", "overhead_mode"].includes(k)) out[k] = parseInt(el.value, 10);
    else if (["blur_amount", "flash_opacity", "lead_sec", "tail_sec", "tight_gap_sec"].includes(k)) out[k] = parseFloat(el.value);
    else out[k] = el.value;
  }
  const rawLim = $("sel-scan-limit").value;
  out.scan_limit = rawLim === "" ? 20 : parseInt(rawLim, 10);
  const rawMk = $("sel-min-kills").value;
  if (/^\d+$/.test(rawMk)) out.min_kills = parseInt(rawMk, 10);
  return out;
}

/* ==================== EVENTS ==================== */
function bindEvents() {
  document.querySelectorAll(".tab").forEach((btn) => {
    btn.addEventListener("click", () => {
      document.querySelectorAll(".tab").forEach((b) => b.classList.remove("active"));
      document.querySelectorAll(".view").forEach((v) => v.classList.remove("active"));
      btn.classList.add("active");
      $(`view-${btn.dataset.tab}`).classList.add("active");
      if (btn.dataset.tab === "clips") refreshClips();
    });
  });

  $("btn-open-setup").addEventListener("click", openSetupModal);
  $("btn-close-setup").addEventListener("click", () => $("modal-setup").classList.add("hidden"));
  $("btn-recheck-deps").addEventListener("click", async () => { await refreshStatus(); renderDepsModal(); toast("Re-checked."); });

  $("btn-scan").addEventListener("click", triggerScan);
  $("btn-sync-demos").addEventListener("click", openSyncModal);
  $("btn-close-sync").addEventListener("click", closeSyncModal);
  $("btn-sync-close-foot").addEventListener("click", closeSyncModal);
  $("btn-sync-qr-start").addEventListener("click", startSyncQr);
  $("btn-sync-qr-cancel").addEventListener("click", cancelSyncQr);
  $("btn-sync-signout").addEventListener("click", signOutSync);
  $("btn-sync-refresh").addEventListener("click", triggerSyncFetch);
  $("btn-sync-download").addEventListener("click", startSyncDownload);
  $("btn-sync-dl-cancel").addEventListener("click", () => {
    api("/api/sync/download/cancel", { method: "POST", body: "{}" }).catch(() => {});
    toast("Cancelling demo download...");
  });
  $("btn-sync-sel-good").addEventListener("click", () => {
    state.syncSelected.clear();
    for (const m of getFilteredSyncMatches()) {
      if (!m.expired && !m.already_downloaded && m.good_game) state.syncSelected.add(m.match_id);
    }
    renderSyncMatches();
  });
  $("btn-sync-sel-wins").addEventListener("click", () => {
    state.syncSelected.clear();
    for (const m of getFilteredSyncMatches()) {
      if (!m.expired && !m.already_downloaded && m.result === "W") state.syncSelected.add(m.match_id);
    }
    renderSyncMatches();
  });
  $("btn-sync-sel-new").addEventListener("click", () => {
    state.syncSelected.clear();
    for (const m of getFilteredSyncMatches()) {
      if (!m.expired && !m.already_downloaded) state.syncSelected.add(m.match_id);
    }
    renderSyncMatches();
  });
  $("btn-sync-sel-clear").addEventListener("click", () => {
    state.syncSelected.clear();
    renderSyncMatches();
  });
  $("chk-sync-only-good").addEventListener("change", (e) => {
    state.syncOnlyGood = e.target.checked;
    renderSyncMatches();
  });
  $("chk-sync-hide-dl").addEventListener("change", (e) => {
    state.syncHideDl = e.target.checked;
    renderSyncMatches();
  });
  $("inp-sync-search").addEventListener("input", (e) => {
    state.syncSearch = e.target.value;
    renderSyncMatches();
  });
  $("sync-match-list").addEventListener("click", (e) => {
    if (state.syncData?.download?.running) return;
    const row = e.target.closest("[data-sync-row]");
    if (!row || row.classList.contains("disabled")) return;
    const mid = row.dataset.syncRow;
    const chk = e.target.closest("[data-sync-chk]");
    if (chk) {
      if (chk.checked) state.syncSelected.add(mid);
      else state.syncSelected.delete(mid);
    } else {
      if (state.syncSelected.has(mid)) state.syncSelected.delete(mid);
      else state.syncSelected.add(mid);
    }
    renderSyncMatches();
  });
  $("btn-add-demo").addEventListener("click", async () => {
    try {
      const res = await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "demo" }) });
      if (res.errors && res.errors.length) {
        toast(`Some files failed: ${res.errors.join("; ")}`, 6000);
      }
      if (res.result && res.result.length) {
        const extNote = res.extracted_count > 0 ? ` (${res.extracted_count} extracted from archive)` : "";
        toast(`Added ${res.added_count ?? res.result.length} demo(s)${extNote}.`, 3500);
        clearInterval(state.scanPolling);
        state.scanPolling = setInterval(pollScanStatus, 450);
        pollScanStatus();
      }
    } catch (e) {
      toast(e.message, 5000);
    }
  });

  $("sel-scan-limit").addEventListener("change", (e) => {
    const lim = parseInt(e.target.value || "20", 10);
    if (state.status?.settings) state.status.settings.scan_limit = lim;
    api("/api/settings", { method: "POST", body: JSON.stringify({ scan_limit: lim }) }).catch(() => {});
    if (state.demosScanned > 0) triggerScan();
  });

  // Searchable Player Picker
  $("btn-player-picker").addEventListener("click", (e) => {
    e.stopPropagation();
    if ($("player-popover").classList.contains("hidden")) openPlayerPopover();
    else closePlayerPopover();
  });
  $("inp-player-filter").addEventListener("input", (e) => {
    state.playerFilter = e.target.value;
    state.playerKbIdx = 0;
    renderPlayerOptions();
  });
  $("inp-player-filter").addEventListener("keydown", (e) => {
    const items = getFilteredPlayerItems();
    if (e.key === "Escape") {
      closePlayerPopover();
      return;
    }
    if (e.key === "ArrowDown" && items.length) {
      e.preventDefault();
      state.playerKbIdx = (state.playerKbIdx + 1) % items.length;
      renderPlayerOptions();
      $("player-options").querySelector(".kb")?.scrollIntoView({ block: "nearest" });
    } else if (e.key === "ArrowUp" && items.length) {
      e.preventDefault();
      state.playerKbIdx = (state.playerKbIdx - 1 + items.length) % items.length;
      renderPlayerOptions();
      $("player-options").querySelector(".kb")?.scrollIntoView({ block: "nearest" });
    } else if (e.key === "Enter" && items.length) {
      e.preventDefault();
      const pick = items[state.playerKbIdx] || items[0];
      if (pick) selectPlayerValue(pick.value);
    }
  });
  $("player-options").addEventListener("click", (e) => {
    const opt = e.target.closest("[data-pval]");
    if (opt) selectPlayerValue(opt.dataset.pval);
  });
  document.addEventListener("click", (e) => {
    if (!e.target.closest("#player-picker")) closePlayerPopover();
  });

  $("sel-min-kills").addEventListener("change", (e) => {
    const raw = e.target.value;
    state.minKills = raw === "2s" ? "2s" : parseInt(raw, 10);
    if (raw !== "2s") {
      if (state.status?.settings) state.status.settings.min_kills = state.minKills;
      api("/api/settings", { method: "POST", body: JSON.stringify({ min_kills: state.minKills }) }).catch(() => {});
    }
    refetchHighlightsInstant();
  });
  $("sel-filter").addEventListener("change", (e) => { state.activeFilter = e.target.value; renderHighlights(); });
  $("sel-sort").addEventListener("change", (e) => { state.sortBy = e.target.value; renderHighlights(); });
  $("inp-search").addEventListener("input", (e) => { state.searchQuery = e.target.value; renderHighlights(); });

  $("chk-all").addEventListener("change", (e) => {
    const checked = e.target.checked;
    for (const h of getFilteredHighlights()) {
      if (checked) {
        if (!state.selected.has(h.id)) state.selected.set(h.id, new Set(["live"]));
      } else {
        state.selected.delete(h.id);
      }
    }
    renderHighlights();
  });

  $("btn-select-top5").addEventListener("click", () => {
    state.selected.clear();
    for (const h of getFilteredHighlights().slice(0, 5)) state.selected.set(h.id, new Set(["live"]));
    renderHighlights();
  });
  $("btn-select-top5-vars").addEventListener("click", () => {
    state.selected.clear();
    for (const h of getFilteredHighlights().slice(0, 5)) state.selected.set(h.id, new Set(h.suggested_variants || ["live"]));
    renderHighlights();
  });
  $("btn-clear-sel").addEventListener("click", () => { state.selected.clear(); renderHighlights(); });

  $("highlights-list").addEventListener("click", (e) => {
    const openClip = e.target.closest("[data-open-clip]");
    if (openClip) { openExportedClip(openClip.dataset.openClip); return; }
    const chk = e.target.closest("[data-check]");
    if (chk) { toggleHighlight(chk.dataset.check, chk.checked); return; }
    const vb = e.target.closest(".var-btn");
    if (vb) { toggleVariant(vb.dataset.hid, vb.dataset.vid); return; }
    const rst = e.target.closest("[data-trim-reset]");
    if (rst) {
      state.trimOverrides.delete(rst.dataset.trimReset);
      renderHighlights();
      return;
    }
    const tl = e.target.closest("[data-tl]");
    if (tl) {
      const id = tl.dataset.tl;
      if (state.expanded.has(id)) state.expanded.delete(id);
      else state.expanded.add(id);
      renderHighlights();
    }
  });

  $("highlights-list").addEventListener("change", (e) => {
    const leadInp = e.target.closest("[data-trim-lead]");
    const tailInp = e.target.closest("[data-trim-tail]");
    if (!leadInp && !tailInp) return;
    const hid = leadInp ? leadInp.dataset.trimLead : tailInp.dataset.trimTail;
    const h = state.highlightIndex.get(hid);
    if (!h) return;
    const cur = computeEffectiveTrim(h);
    const val = Math.max(0.5, Math.min(20, parseFloat(e.target.value) || 0.5));
    const next = {
      lead: leadInp ? val : cur.lead,
      tail: tailInp ? val : cur.tail,
    };
    state.trimOverrides.set(hid, next);
    renderHighlights();
  });

  $("btn-render-start").addEventListener("click", beginRenderFlow);
  $("btn-bw-modal-archive").addEventListener("click", openBuildsModal);
  $("btn-bw-modal-cancel").addEventListener("click", () => $("modal-build-warn").classList.add("hidden"));
  $("btn-bw-modal-confirm").addEventListener("click", () => startRender(false));
  $("btn-bw-open-steam").addEventListener("click", window.openCs2InSteam);
  $("btn-bw-skip").addEventListener("click", async () => {
    await api("/api/render/skip-build", { method: "POST", body: "{}" });
  });
  $("btn-cs2-cancel").addEventListener("click", () => $("modal-cs2").classList.add("hidden"));
  $("btn-cs2-close-and-go").addEventListener("click", () => startRender(true));
  $("btn-toggle-logs").addEventListener("click", () => $("render-logs").classList.toggle("hidden"));
  $("btn-render-retry").addEventListener("click", async () => {
    try {
      const res = await api("/api/render/retry", { method: "POST", body: JSON.stringify({}) });
      state.wasRendering = true;
      startRenderPolling();
      toast(`Retrying ${res.count || 1} failed clip(s)...`);
    } catch (e) {
      toast(e.message, 5000);
    }
  });
  $("btn-render-cancel").addEventListener("click", async () => {
    const st = await api("/api/render/status");
    if (st.running) {
      await api("/api/render/cancel", { method: "POST" });
      toast("Cancelling...");
    } else {
      state.wasRendering = false;
      $("render-bar-active").classList.add("hidden");
      updateRenderBar();
    }
  });

  $("btn-refresh-clips").addEventListener("click", () => refreshClips());
  $("btn-open-output-folder").addEventListener("click", () => api("/api/clips/open-folder", { method: "POST", body: JSON.stringify({}) }));
  $("btn-reveal-clip").addEventListener("click", () => {
    if (state.selectedClip) api("/api/clips/open-folder", { method: "POST", body: JSON.stringify({ name: state.selectedClip.name }) });
  });
  $("btn-copy-clip").addEventListener("click", copySelectedClip);
  $("btn-delete-clip").addEventListener("click", deleteSelectedClip);
  $("btn-discord-10").addEventListener("click", () => makeDiscordCopy(10));
  $("btn-discord-25").addEventListener("click", () => makeDiscordCopy(25));

  $("player-siblings").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-sib-clip]");
    if (!btn) return;
    const found = state.clips.find((c) => c.name === btn.dataset.sibClip);
    if (found) selectClip(found, $("clip-video").currentTime || 0);
  });
  $("clip-video").addEventListener("loadedmetadata", () => {
    const dur = $("clip-video").duration;
    if (Number.isFinite(dur) && dur > 0) {
      $("inp-trim-out").value = dur.toFixed(1);
    }
  });
  $("btn-trim-set-in").addEventListener("click", () => {
    $("inp-trim-in").value = ($("clip-video").currentTime || 0).toFixed(1);
  });
  $("btn-trim-set-out").addEventListener("click", () => {
    $("inp-trim-out").value = ($("clip-video").currentTime || 0).toFixed(1);
  });
  $("btn-trim-save").addEventListener("click", saveQuickTrim);

  // Full-window drag & drop for .dem / .dem.gz / .dem.bz2 / .zip
  let dragDepth = 0;
  window.addEventListener("dragenter", (e) => {
    if (e.dataTransfer && Array.from(e.dataTransfer.types || []).includes("Files")) {
      e.preventDefault();
      dragDepth++;
      $("drop-overlay").classList.remove("hidden");
    }
  });
  window.addEventListener("dragover", (e) => {
    if (e.dataTransfer && Array.from(e.dataTransfer.types || []).includes("Files")) {
      e.preventDefault();
    }
  });
  window.addEventListener("dragleave", () => {
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0) $("drop-overlay").classList.add("hidden");
  });
  window.addEventListener("drop", (e) => {
    e.preventDefault();
    dragDepth = 0;
    $("drop-overlay").classList.add("hidden");
    if (e.dataTransfer?.files?.length) handleDroppedDemos(e.dataTransfer.files);
  });

  $("cfg-quality").addEventListener("input", (e) => ($("val-quality").textContent = e.target.value));
  $("cfg-blur_amount").addEventListener("input", (e) => ($("val-blur_amount").textContent = Number(e.target.value).toFixed(2)));
  $("cfg-flash_opacity").addEventListener("input", (e) => ($("val-flash_opacity").textContent = Number(e.target.value).toFixed(2)));
  $("btn-save-settings").addEventListener("click", async () => {
    const res = await api("/api/settings", { method: "POST", body: JSON.stringify(collectSettingsForm()) });
    state.status.settings = res.settings;
    toast("Saved.");
    if (state.demosScanned > 0) refetchHighlightsInstant();
  });
  $("btn-reset-settings").addEventListener("click", async () => {
    const res = await api("/api/settings/reset", { method: "POST" });
    state.status.settings = res.settings;
    populateSettingsForm(res.settings);
    $("sel-scan-limit").value = String(res.settings.scan_limit ?? 20);
    $("sel-min-kills").value = String(res.settings.min_kills ?? 3);
    state.minKills = res.settings.min_kills ?? 3;
    toast("Reset defaults (folder paths & archived builds kept).");
    if (state.demosScanned > 0) refetchHighlightsInstant();
  });
  $("btn-browse-out").addEventListener("click", async () => {
    const res = await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "folder", initial_dir: $("cfg-output_dir").value }) });
    if (res.result) { $("cfg-output_dir").value = res.result; refreshClips(); }
  });
  $("btn-browse-csgo").addEventListener("click", async () => {
    const res = await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "csgo" }) });
    if (res.result) { $("cfg-csgo_dir_override").value = res.result; await refreshStatus(); }
  });
  $("btn-open-builds-mgr").addEventListener("click", openBuildsModal);
  $("btn-close-builds").addEventListener("click", () => $("modal-builds").classList.add("hidden"));
  $("btn-ba-cancel-modal").addEventListener("click", () => $("modal-builds").classList.add("hidden"));
  $("btn-ba-browse").addEventListener("click", async () => {
    const res = await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "archive_root", initial_dir: $("ba-root-input").value }) });
    if (res.result) await refreshBuildsCatalog(res.result, false);
  });
  $("ba-root-input").addEventListener("change", (e) => {
    if (e.target.value.trim()) refreshBuildsCatalog(e.target.value.trim(), false);
  });
  $("btn-ba-scan-root").addEventListener("click", async () => {
    try {
      const ar = $("ba-root-input").value.trim();
      const res = await api("/api/builds/scan-root", { method: "POST", body: JSON.stringify({ archive_root: ar }) });
      await refreshStatus();
      await refreshBuildsCatalog(ar, false);
      if (state.demosScanned > 0) refetchHighlightsInstant();
      toast(`Found ${res.found} build(s) (${res.added} newly registered).`);
    } catch (e) {
      toast(e.message, 4500);
    }
  });
  document.querySelectorAll('input[name="ba-mode"]').forEach((r) => r.addEventListener("change", updateBaEstimate));
  $("ba-seed-local").addEventListener("change", updateBaEstimate);
  $("ba-branch-list").addEventListener("change", (e) => {
    const cb = e.target.closest("[data-ba-branch]");
    if (!cb) return;
    if (cb.checked) state.baSelected.add(cb.dataset.baBranch);
    else state.baSelected.delete(cb.dataset.baBranch);
    updateBaEstimate();
  });
  $("btn-ba-sel-major").addEventListener("click", () => {
    state.baSelected.clear();
    for (const b of state.buildsCatalog?.branches || []) {
      if (b.is_major_checkpoint && !b.already_archived) state.baSelected.add(b.name);
    }
    renderBaBranchTable();
    updateBaEstimate();
  });
  $("btn-ba-sel-missing").addEventListener("click", () => {
    state.baSelected.clear();
    for (const b of state.buildsCatalog?.branches || []) {
      if (!b.already_archived) state.baSelected.add(b.name);
    }
    renderBaBranchTable();
    updateBaEstimate();
  });
  $("btn-ba-sel-none").addEventListener("click", () => {
    state.baSelected.clear();
    renderBaBranchTable();
    updateBaEstimate();
  });
  $("btn-ba-archive-cur").addEventListener("click", () => startBuildArchival("current"));
  $("btn-ba-start").addEventListener("click", () => startBuildArchival());
  $("btn-ba-open-steam").addEventListener("click", window.openCs2InSteam);
  $("btn-ba-skip").addEventListener("click", () => api("/api/builds/archive/skip", { method: "POST", body: "{}" }));
  $("btn-ba-abort").addEventListener("click", async () => {
    await api("/api/builds/archive/cancel", { method: "POST", body: "{}" });
    toast("Cancelling archival...");
  });
  $("btn-ba-toggle-logs").addEventListener("click", () => $("ba-logs").classList.toggle("hidden"));
  $("btn-ba-back").addEventListener("click", async () => {
    await refreshBuildsCatalog($("ba-root-input").value.trim(), false);
    showBaConfigView();
  });

  $("btn-add-extra-build").addEventListener("click", async () => {
    try {
      const res = await api("/api/browse", { method: "POST", body: JSON.stringify({ mode: "extra_build" }) });
      if (res.result) {
        await refreshStatus();
        if (state.demosScanned > 0) refetchHighlightsInstant();
        toast("Added archived CS2 build folder.");
      }
    } catch (e) {
      toast(e.message, 4500);
    }
  });
}

init();
