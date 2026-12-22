/* ==================== SCANNING & HIGHLIGHTS ==================== */
async function triggerScan() {
  const limit = parseInt($("sel-scan-limit").value || "20", 10);
  $("scan-progress").classList.remove("hidden");
  $("scan-bar").style.width = "10%";
  $("scan-msg").textContent = "Scanning demos...";
  await ipc("scan.start", { limit });
  startPolling("scanPolling", pollScanStatus, 400);
}

async function pollScanStatus() {
  let data;
  try {
    data = await ipc("scan.status", { player: state.playerQuery, min_kills: state.minKills });
  } catch (e) {
    stopPolling("scanPolling");
    $("scan-msg").textContent = `Error: ${e.message}`;
    toast(`Couldn't check the scan: ${e.message}`, 5000);
    return;
  }
  const sc = data.scan;
  if (sc.running) {
    const pct = sc.total > 0 ? Math.round((sc.done / sc.total) * 100) : 15;
    $("scan-bar").style.width = `${pct}%`;
    $("scan-msg").textContent = `${sc.message} (${sc.done}/${sc.total})`;
  } else {
    stopPolling("scanPolling");
    $("scan-progress").classList.add("hidden");
    applyScanResponse(data);
  }
}

async function refetchHighlightsInstant() {
  try {
    const data = await ipc("scan.status", { player: state.playerQuery, min_kills: state.minKills });
    applyScanResponse(data);
  } catch (e) {
    toast(`Couldn't refresh: ${e.message}`, 4000, "err");
  }
}

function applyScanResponse(data) {
  state.demosScanned = (data.demos || []).length;
  state.highlights = data.highlights || [];
  state.nudges = data.nudges || {};
  const older = Number(data.scan?.hidden_older || 0);
  const note = $("highlights-note");
  note.textContent = older > 0
    ? `Only your ${state.demosScanned} newest demos are listed. ${older} older demo${older === 1 ? " is" : "s are"} hidden.`
    : "";
  note.classList.toggle("hidden", older === 0);
  state.highlightIndex.clear();
  for (const h of state.highlights) state.highlightIndex.set(h.id, h);
  for (const hid of Array.from(state.selected.keys())) {
    if (!state.highlightIndex.has(hid)) state.selected.delete(hid);
  }
  populatePlayerDropdown(data.players || [], data.default_player);
  renderHighlights();
}

function clampNudgeDelta(v) {
  const n = Number(v);
  if (!Number.isFinite(n)) return 0;
  return Math.max(-10, Math.min(15, Math.round(n * 10) / 10));
}

function getHighlightNudge(hid) {
  const map = state.nudges || {};
  if (Object.prototype.hasOwnProperty.call(map, hid)) {
    const x = map[hid];
    return { pre_delta_s: clampNudgeDelta(x.pre_delta_s), post_delta_s: clampNudgeDelta(x.post_delta_s) };
  }
  const lower = String(hid || "").toLowerCase();
  for (const [k, x] of Object.entries(map)) {
    if (k.toLowerCase() === lower && x) {
      return { pre_delta_s: clampNudgeDelta(x.pre_delta_s), post_delta_s: clampNudgeDelta(x.post_delta_s) };
    }
  }
  return { pre_delta_s: 0, post_delta_s: 0 };
}

function formatNudgeDelta(v) {
  if (!v) return "0s";
  return `${v > 0 ? "+" : ""}${v}s`;
}

async function nudgeHighlight(hid, dPre, dPost, reset = false) {
  if (!hid) return;
  const prev = getHighlightNudge(hid);
  const nextPre = reset ? 0 : clampNudgeDelta(prev.pre_delta_s + dPre);
  const nextPost = reset ? 0 : clampNudgeDelta(prev.post_delta_s + dPost);
  if (nextPre === prev.pre_delta_s && nextPost === prev.post_delta_s) return;

  const seq = ++state.nudgeSeq;
  const prevMap = { ...(state.nudges || {}) };
  if (nextPre === 0 && nextPost === 0) delete state.nudges[hid];
  else state.nudges[hid] = { pre_delta_s: nextPre, post_delta_s: nextPost };
  const h = state.highlightIndex.get(hid);
  if (h) {
    const diff = (nextPre - prev.pre_delta_s) + (nextPost - prev.post_delta_s);
    h.est_duration_s = Math.max(0.1, Math.round((Number(h.est_duration_s || 0) + diff) * 10) / 10);
  }
  renderHighlights();

  try {
    const res = await ipc("highlight.set_nudge", { id: hid, pre_delta_s: nextPre, post_delta_s: nextPost });
    if (seq !== state.nudgeSeq) return;
    if (res && res.nudges) state.nudges = res.nudges;
    await refetchHighlightsInstant();
  } catch (e) {
    if (seq === state.nudgeSeq) {
      state.nudges = prevMap;
      await refetchHighlightsInstant();
    }
    toast(`Couldn't change the clip: ${e.message}`, 4000, "err");
  }
}

function populatePlayerDropdown(players, defaultPlayer) {
  const sel = $("sel-player");
  const prev = state.playerQuery;
  state.playerAliasesBySid.clear();
  const validValues = new Set(["", "__all__"]);
  const opts = [`<option value="">You</option>`, `<option value="__all__">All players</option>`];
  for (const p of players) {
    const sid = sidStr(p.steamid64);
    validValues.add(sid);
    const aliases = p.aliases || [];
    state.playerAliasesBySid.set(sid, aliases);
    // Legacy payloads may carry the same SteamID as a rounded JSON number in
    // highlights; index that form too so alias search keeps working.
    const num = Number(sid);
    if (sid && Number.isFinite(num) && String(num) !== sid) state.playerAliasesBySid.set(String(num), aliases);
    const tag = p.is_primary ? " [You]" : p.is_local ? " [Alt]" : "";
    const clipTxt = p.clips > 0 ? `, ${p.clips} clip${p.clips === 1 ? "" : "s"}` : "";
    opts.push(`<option value="${esc(sid)}">${esc(p.name)}${tag} (${p.matches}m${clipTxt})</option>`);
  }
  sel.innerHTML = opts.join("");
  if (prev && validValues.has(prev)) sel.value = prev;
  else if (prev && !validValues.has(prev)) { state.playerQuery = ""; sel.value = ""; }
  else if (defaultPlayer === "__all__") sel.value = "__all__";
}

function getFilteredHighlights() {
  let list = [...state.highlights];
  const f = state.activeFilter;
  if (f === "ace") list = list.filter((h) => h.kills_count >= 5);
  else if (f === "4k") list = list.filter((h) => h.kills_count >= 4);
  else if (f === "clutch") list = list.filter((h) => h.clutch_1vx >= 2);
  else if (f === "special") list = list.filter((h) => h.has_smoke || h.has_wall || h.has_blind || h.has_noscope);

  const q = state.searchQuery.trim().toLowerCase();
  if (q) {
    list = list.filter((h) => {
      const aliases = aliasesForSid(h.player_steamid64).join(" ");
      const hay = `${h.match_id || ""} ${h.map_display} ${h.map} r${h.round} ${h.player_name} ${aliases} ${h.weapons.join(" ")} ${h.tags.join(" ")} ${h.kills.map((k) => killField(k, "victim", "Victim") ?? "").join(" ")}`.toLowerCase();
      return hay.includes(q);
    });
  }

  if (state.sortBy === "recent") list.sort((a, b) => b.mtime - a.mtime || b.round - a.round);
  else if (state.sortBy === "kills") list.sort((a, b) => b.kills_count - a.kills_count || b.score - a.score);
  else if (state.sortBy === "fastest") list.sort((a, b) => a.span_s - b.span_s || b.kills_count - a.kills_count);
  else list.sort((a, b) => b.score - a.score || b.mtime - a.mtime);
  return list;
}

function renderProtoBadge(h) {
  const st = h.protocol_status || "unknown";
  const labelMap = {
    live_ready: "LIVE",
    anchor_ready: "ARCHIVE",
    overlay_ready: "OVERLAY",
    needs_overlay: "NEEDS OVL",
    needs_pack_2026: "PACK 26",
    needs_pack_2025: "PACK 25",
    needs_pack_2024: "PACK 24",
    incompatible: `OLD ${h.network_protocol || ""}`,
    unknown: "?",
  };
  const label = st.startsWith("needs_branch_")
    ? `BETA ${st.slice("needs_branch_".length)}`
    : (labelMap[st] || st);
  const cls = st.startsWith("needs_branch_") ? "needs_overlay" : st;
  return `<span class="proto-badge ${esc(cls)}" title="Protocol ${esc(h.network_protocol || "?")}">${esc(label)}</span>`;
}

function updateFilterIndicators() {
  $("sel-filter").classList.toggle("is-active", state.activeFilter !== "all");
  $("inp-search").classList.toggle("is-active", state.searchQuery.trim().length > 0);
  document.querySelectorAll(".hl-table th.sortable").forEach((th) => {
    const active = th.dataset.sort === state.sortBy;
    th.classList.toggle("sort-on", active);
    const ind = th.querySelector(".sort-ind");
    if (ind) ind.textContent = active ? "▾" : "";
  });
}

function renderHighlights() {
  updateFilterIndicators();
  const list = getFilteredHighlights();
  $("tab-hl-count").textContent = String(list.length);
  const empty = $("highlights-empty");
  const wrap = $("highlights-table-wrap");
  const tbody = $("highlights-list");

  const selCount = state.selected.size;
  $("btn-clear-sel").textContent = selCount > 0 ? `Clear (${selCount})` : "Clear";
  $("btn-clear-sel").disabled = selCount === 0;

  if (state.demosScanned === 0) {
    wrap.classList.add("hidden");
    empty.classList.remove("hidden");
    $("empty-text").textContent = "Get started with ClipSharp";
    $("empty-actions").innerHTML = `
      <div class="onboard-steps">
        <div class="onboard-step"><span class="onboard-num">1</span><span>Install <strong>FFmpeg / Blur</strong> in Setup</span></div>
        <div class="onboard-step"><span class="onboard-num">2</span><span><strong>Scan</strong> local demos, drag &amp; drop <code>.dem</code>, or <strong>Sync</strong> from Steam</span></div>
        <div class="onboard-step"><span class="onboard-num">3</span><span>Pick highlights to <strong>Render</strong> or review stats in <strong>Coach</strong></span></div>
      </div>
      <div class="bar-group" style="margin-top:8px;">
        <button class="btn btn-primary" data-action="trigger-scan">Scan Demos</button>
        <button class="btn" id="btn-onboard-setup" type="button">Setup Tools</button>
      </div>`;
    $("btn-onboard-setup")?.addEventListener("click", openSetupModal);
    updateRenderBar();
    return;
  }

  if (!list.length) {
    wrap.classList.add("hidden");
    empty.classList.remove("hidden");
    const who = $("sel-player").selectedOptions[0]?.textContent || "this player";
    $("empty-text").textContent = `No ${state.minKills}K+ rounds for ${who}`;
    const btns = [];
    if (state.minKills > 2) btns.push(`<button class="btn btn-sm" data-action="set-min-kills" data-kills="2">Show 2K+</button>`);
    if (state.minKills > 1) btns.push(`<button class="btn btn-sm" data-action="set-min-kills" data-kills="1">Show 1K+</button>`);
    if (state.activeFilter !== "all" || state.searchQuery) btns.push(`<button class="btn btn-sm" data-action="reset-filters">Clear filters</button>`);
    $("empty-actions").innerHTML = btns.join("");
    updateRenderBar();
    return;
  }

  empty.classList.add("hidden");
  wrap.classList.remove("hidden");

  const hidePlayer = !state.playerQuery;
  const tbl = wrap.querySelector("table");
  if (tbl) tbl.classList.toggle("hide-player-col", hidePlayer);

  const varShort = [
    ["live", "Live", "Live POV"],
    ["xray", "X-Ray", "X-Ray"],
    ["lowflash_xray", "LowFlash", "Low-flash + X-Ray"],
    ["fragmovie", "Frag", "Fragmovie"],
    ["cinematic", "Cine", "Cinematic"],
    ["slowmo", "0.5x", "Slow motion"],
  ];
  const varLabelMap = Object.fromEntries(varShort.map(([id, lbl]) => [id, lbl]));
  const rows = [];
  for (const h of list) {
    const isSel = state.selected.has(h.id);
    const chosen = state.selected.get(h.id) || new Set(["live"]);
    const isExp = state.expanded.has(h.id);
    const kCls = h.kills_count >= 5 ? "ace" : h.kills_count === 4 ? "k4" : "";
    const tagsHtml = h.tags.map((t) => {
      const cls = t.includes("CLUTCH") ? "clutch" : (t.includes("SMOKE") || t.includes("WALL") || t.includes("BLIND") || t.includes("NOSCOPE") || t.includes("AIR")) ? "special" : "";
      const ico = typeof csTagIcon === "function" ? csTagIcon(t) : "";
      return `<span class="note-tag ${cls}">${ico}${esc(t)}</span>`;
    }).join("");
    const hsIco = typeof csTagIcon === "function" ? csTagIcon("HS") : "";
    const hsTag = h.hs_count === h.kills_count && h.kills_count >= 3
      ? `<span class="note-tag hs">${hsIco}${h.hs_count}/${h.kills_count} HS</span>`
      : `<span class="meta-text">(${h.hs_count}/${h.kills_count} HS)</span>`;
    const weaponsHtml = `<span class="wpn-list">${h.weapons.map((w) => {
      const ico = typeof csWeaponIcon === "function" ? csWeaponIcon(w) : "";
      const lbl = typeof csWeaponName === "function" ? csWeaponName(w) : w;
      return `<span class="wpn-chip">${ico}<span>${esc(lbl)}</span></span>`;
    }).join("")}</span>`;
    const activeLabels = isSel
      ? varShort.filter(([vid]) => chosen.has(vid)).map(([, lbl]) => lbl)
      : [];
    const recLabels = (h.suggested_variants || []).filter((v) => v !== "live").map((v) => varLabelMap[v] || v);
    const expCount = (h.exported_variants || []).length;
    const summaryHtml = activeLabels.length
      ? `<span class="var-pill-active">${esc(activeLabels.join(" · "))}</span>`
      : `<span class="var-pill-idle">Live</span>${recLabels.length ? `<span class="var-pill-rec" title="Suggested: ${esc(recLabels.join(", "))}">+${recLabels.length} suggested</span>` : ""}${expCount ? `<span class="var-pill-exp" title="${expCount} already in Exports">✓${expCount}</span>` : ""}`;
    const varHtml = varShort.map(([vid, lbl, desc]) => {
      const on = isSel && chosen.has(vid);
      const rec = (h.suggested_variants || []).includes(vid) && vid !== "live";
      const done = (h.exported_variants || []).includes(vid);
      const title = `${desc}${rec ? " (suggested)" : ""}${done ? " (already in Exports)" : ""}`;
      return `<button class="var-btn ${on ? "on" : ""} ${rec ? "rec" : ""} ${done ? "exported" : ""}" data-hid="${esc(h.id)}" data-vid="${esc(vid)}" title="${esc(title)}">${esc(lbl)}${done ? `<span class="var-tick" aria-label="already in Exports">✓</span>` : ""}</button>`;
    }).join("");

    const renderedHtml = h.is_rendered ? `<span class="rendered-tag" title="Already rendered">✓</span>` : "";
    const cutHtml = h.has_dead_time_cut ? `<span class="cut-tag" title="Cuts the long quiet gap between kills">TIGHT</span>` : "";
    const nudge = getHighlightNudge(h.id);
    const hasNudge = nudge.pre_delta_s !== 0 || nudge.post_delta_s !== 0;
    const nudgeBadge = hasNudge
      ? `<span class="nudge-tag" title="You changed the start or end">${esc(`Pre ${formatNudgeDelta(nudge.pre_delta_s)} · Post ${formatNudgeDelta(nudge.post_delta_s)}`)}</span>`
      : "";
    const nudgeInline = `<div class="nudge-inline">`
      + `<button class="nudge-btn" type="button" data-nudge-id="${esc(h.id)}" data-dpre="-2" title="Trim 2s off start">Pre -2s</button>`
      + `<button class="nudge-btn" type="button" data-nudge-id="${esc(h.id)}" data-dpre="2" title="Add 2s before start">+2s</button>`
      + `<button class="nudge-btn" type="button" data-nudge-id="${esc(h.id)}" data-dpost="-2" title="Trim 2s off end">Post -2s</button>`
      + `<button class="nudge-btn" type="button" data-nudge-id="${esc(h.id)}" data-dpost="2" title="Add 2s after end">+2s</button>`
      + `</div>`;
    const coachBtn = h.match_id
      ? `<button class="btn btn-sm btn-row-coach" type="button" data-open-coach="${esc(h.match_id)}" title="Open this match in CoachSharp">Coach</button>`
      : "";
    const vaultBtn = h.match_id && h.demo_path
      ? `<button class="btn btn-sm btn-row-vault" type="button" data-vault-match="${esc(h.match_id)}" data-vault-path="${esc(h.demo_path)}" data-vault-proto="${esc(h.network_protocol ?? 0)}" title="Compress this demo into the vault">Vault</button>`
      : "";
    rows.push(`
      <tr class="hl-row ${isSel ? "selected" : ""} ${hasNudge ? "has-nudge" : ""}" data-row-id="${esc(h.id)}">
        <td class="col-chk"><input type="checkbox" data-check="${esc(h.id)}" ${isSel ? "checked" : ""} /></td>
        <td class="col-match">
          <div class="match-top"><span class="match-name">${esc(h.map_display)} <span class="match-sep">·</span> R${h.round}</span><span class="match-date">${esc(h.mtime_str.slice(5))}</span></div>
          <div class="match-badges">${renderProtoBadge(h)}${cutHtml}${renderedHtml}</div>
        </td>
        <td class="col-kills"><span class="k-tag ${kCls}">${esc(h.label)}</span></td>
        <td class="col-player" title="${esc(h.player_name)}">${esc(h.player_name)}</td>
        <td class="col-info"><div class="info-main">${weaponsHtml}${hsTag}${tagsHtml}</div></td>
        <td class="col-span num" title="Time between kills / clip length"><div class="span-main"><span>${h.span_s}s / ~${h.est_duration_s}s</span>${nudgeBadge}</div>${nudgeInline}</td>
        <td class="col-vars"><div class="var-cell"><div class="var-summary">${summaryHtml}</div><div class="var-toggles">${varHtml}</div></div></td>
        <td class="col-act">${coachBtn}${vaultBtn}<button class="btn btn-sm" data-tl="${esc(h.id)}">${isExp ? "Hide" : "Kills"}</button></td>
      </tr>`);

    if (isExp) {
      const tlLines = h.kills.map((k, idx) => {
        const gapS = killField(k, "gap_s", "GapS");
        const g = idx === 0 ? "start" : `+${(typeof gapS === "number" ? gapS : 0).toFixed(1)}s`;
        const kTags = killField(k, "tags", "Tags") || [];
        const tagHtml = kTags.map((t) => {
          const cls = t === "HS" ? "hs" : "special";
          const ico = typeof csTagIcon === "function" ? csTagIcon(t) : "";
          return `<span class="note-tag ${cls}">${ico}${esc(t)}</span>`;
        }).join("");
        const weapon = killField(k, "weapon", "Weapon") || "";
        const wIco = typeof csWeaponIcon === "function" ? csWeaponIcon(weapon) : "";
        const wName = typeof csWeaponName === "function" ? csWeaponName(weapon) : weapon;
        const victim = killField(k, "victim", "Victim") || "";
        return `<div class="tl-line"><span class="tl-gap">${esc(g)}</span><span class="tl-wpn">${wIco}<span>${esc(wName)}</span></span><span class="tl-arr">→</span><span>${esc(victim)}</span><span class="tl-tags">${tagHtml}</span></div>`;
      }).join("");
      const nudgeBar = `<div class="nudge-bar">`
        + `<span class="meta-text">Bounds: Pre ${esc(formatNudgeDelta(nudge.pre_delta_s))} · Post ${esc(formatNudgeDelta(nudge.post_delta_s))} · ~${esc(h.est_duration_s)}s</span>`
        + `<button class="btn btn-sm" type="button" data-nudge-id="${esc(h.id)}" data-dpre="-2">Pre -2s</button>`
        + `<button class="btn btn-sm" type="button" data-nudge-id="${esc(h.id)}" data-dpre="2">Pre +2s</button>`
        + `<button class="btn btn-sm" type="button" data-nudge-id="${esc(h.id)}" data-dpost="-2">Post -2s</button>`
        + `<button class="btn btn-sm" type="button" data-nudge-id="${esc(h.id)}" data-dpost="2">Post +2s</button>`
        + `${hasNudge ? `<button class="btn btn-sm" type="button" data-nudge-id="${esc(h.id)}" data-nudge-reset="1">Reset</button>` : ""}`
        + `<span class="meta-text nudge-hint">A death clip takes about 10s, or 25s the first time</span>`
        + `</div>`;
      rows.push(`<tr class="tl-row-wrap"><td colspan="${hidePlayer ? 7 : 8}">${nudgeBar}<div class="tl-grid">${tlLines}</div></td></tr>`);
    }
  }
  tbody.innerHTML = rows.join("");
  $("chk-all").checked = list.length > 0 && list.every((h) => state.selected.has(h.id));
  updateRenderBar();
}

window.triggerScan = triggerScan;
window.setMinKills = (n) => { state.minKills = n; $("sel-min-kills").value = String(n); refetchHighlightsInstant(); };
window.resetFilters = () => { state.activeFilter = "all"; state.searchQuery = ""; $("sel-filter").value = "all"; $("inp-search").value = ""; renderHighlights(); };

function toggleHighlight(hid, force = null) {
  const next = force === null ? !state.selected.has(hid) : force;
  if (next) { if (!state.selected.has(hid)) state.selected.set(hid, new Set(["live"])); }
  else state.selected.delete(hid);
  renderHighlights();
}

function toggleVariant(hid, vid) {
  if (!state.selected.has(hid)) state.selected.set(hid, new Set(["live", vid]));
  else {
    const s = state.selected.get(hid);
    if (s.has(vid)) { s.delete(vid); if (s.size === 0) state.selected.delete(hid); }
    else s.add(vid);
  }
  renderHighlights();
}

function updateRenderBar() {
  const bar = $("render-bar"), idle = $("render-bar-idle"), active = $("render-bar-active");
  if (!active.classList.contains("hidden")) { bar.classList.remove("hidden"); return; }
  let hlCount = 0, clipCount = 0, estSec = 0;
  for (const [hid, vars] of state.selected.entries()) {
    const h = state.highlightIndex.get(hid);
    if (!h) continue;
    hlCount++; clipCount += vars.size;
    for (const v of vars) estSec += v === "cinematic" || v === "slowmo" ? Math.round(h.est_duration_s * 0.7 + 10) : v === "xray" || v === "lowflash_xray" ? Math.round(h.est_duration_s * 2.6 + 25) : Math.round(h.est_duration_s * 4.2 + 30);
  }
  if (hlCount === 0) {
    $("btn-render-start").textContent = "Render";
    $("btn-render-start").disabled = true;
    // Keep the bar visible while a CS2 session is kept open (the session note lives here).
    if ($("session-note") && $("session-note").textContent) { bar.classList.remove("hidden"); idle.classList.remove("hidden"); return; }
    bar.classList.add("hidden"); return;
  }
  bar.classList.remove("hidden"); idle.classList.remove("hidden");
  $("sel-summary-title").textContent = `${hlCount} selected (${clipCount} clip${clipCount === 1 ? "" : "s"})`;
  $("sel-summary-sub").textContent = `~${Math.max(1, Math.round(estSec / 60))} min → ${state.status?.settings?.output_dir || ""}`;
  $("btn-render-start").textContent = `Render (${clipCount})`;
  $("btn-render-start").disabled = false;
}

/* ==================== RENDERING ==================== */
function activeTabName() {
  return document.querySelector(".tab.active")?.dataset.tab || "highlights";
}

function activateTab(name) {
  const tab = document.querySelector(`.tab[data-tab="${name}"]`);
  if (tab && !tab.classList.contains("active")) tab.click();
}

function clearRenderAcquisition(returnToTab = false) {
  const acquisition = state.renderAcquisition;
  state.renderAcquisition = null;
  state.retryAwaitingCs2 = false;
  if (returnToTab && acquisition?.returnTab && activeTabName() === "packs")
    activateTab(acquisition.returnTab);
}

async function startRender(allowCloseCs2 = false, isResume = false, explicitItems = null, disableAutoCut = false) {
  // A second click must not create a competing acquisition response. Automatic resumes and
  // the CS2 confirmation path explicitly opt in with isResume=true.
  if (state.renderRequestInFlight || (state.renderAcquisition && !isResume)) return;
  state.renderRequestInFlight = true;
  try {
    const priorAcquisition = state.renderAcquisition;
    let items = isResume && priorAcquisition?.items ? priorAcquisition.items : explicitItems;
    const requestDisableAutoCut = isResume ? Boolean(priorAcquisition?.disableAutoCut) : disableAutoCut;
    if (!items) {
      items = [];
      for (const [hid, vars] of state.selected.entries()) {
        const h = state.highlightIndex.get(hid);
        if (h && vars.size > 0) items.push({ highlight: h, variants: Array.from(vars) });
      }
    }
    if (!items.length) { clearRenderAcquisition(); return; }
    try {
      const res = await ipc("render.start", {
        items,
        allow_close_cs2: allowCloseCs2,
        disable_auto_cut: requestDisableAutoCut,
        acquisition_attempts: state.renderAcquisition ? Array.from(state.renderAcquisition.attempted) : [],
      });
      if (res.acquisition_required) {
        if (res.already_attempted) {
          clearRenderAcquisition();
          toast(res.message || "That version was saved but can't be used. Check the archive and scan again.", 7000);
          return;
        }
        const acquisition = state.renderAcquisition || (state.renderAcquisition = {
          attempted: new Set(), returnTab: activeTabName(), retries: 0, items,
          disableAutoCut: requestDisableAutoCut,
        });
        acquisition.items = items;
        acquisition.disableAutoCut = requestDisableAutoCut;
        acquisition.retries = 0;
        const key = `${res.protocol || 0}:${res.branch_name || ""}`;
        if (acquisition.attempted.has(key)) {
          clearRenderAcquisition();
          toast(`Saved ${res.branch_name} but couldn't find it. Scan again.`, 7000, "err");
          return;
        }
        acquisition.attempted.add(key);
        activateTab("packs");
        $("archive-bar").style.width = "3%";
        $("archive-progress-msg").textContent = res.message;
        startArchivePolling(async (p) => {
          if (state.renderAcquisition !== acquisition) return;
          if (p.error || p.phase === "cancelled") {
            clearRenderAcquisition();
            toast(`Render not started: ${p.error || p.message || "the download was cancelled."}`, 6000);
            return;
          }
          await startRender(allowCloseCs2, true);
        });
        return;
      }
      if (res.started === false) throw new Error(res.message || "Render did not start.");
      clearRenderAcquisition(true);
      closeModalEl("modal-cs2");
      state.wasRendering = true;
      startRenderPolling();
    } catch (e) {
      const acquisition = state.renderAcquisition;
      // Guided status turns false just before its registry reservation is released. Retry only
      // that short handoff window; all other errors remain immediate and visible.
      if (isResume && acquisition && acquisition.retries < 40 && /already running/i.test(e.message)) {
        acquisition.retries++;
        setTimeout(() => {
          if (state.renderAcquisition === acquisition) startRender(allowCloseCs2, true);
        }, 250);
        return;
      }
      if (e.status === 409 && e.message === "CS2_RUNNING") {
        const pending = state.renderAcquisition || (state.renderAcquisition = {
          attempted: new Set(), returnTab: activeTabName(), retries: 0, items,
          disableAutoCut: requestDisableAutoCut,
        });
        pending.items = items;
        pending.disableAutoCut = requestDisableAutoCut;
        state.retryAwaitingCs2 = false;
        openModalEl("modal-cs2");
        return;
      }
      clearRenderAcquisition();
      toast(e.message, 5000);
    }
  } finally {
    state.renderRequestInFlight = false;
  }
}

async function retryFailedRenders(allowCloseCs2) {
  state.retryAwaitingCs2 = false;
  try {
    await ipc("render.retryFailed", { allow_close_cs2: allowCloseCs2 });
    closeModalEl("modal-cs2");
    state.wasRendering = true;
    startRenderPolling();
  } catch (e) {
    if (e.status === 409 && e.message === "CS2_RUNNING") {
      state.retryAwaitingCs2 = true;
      openModalEl("modal-cs2");
      return;
    }
    closeModalEl("modal-cs2");
    toast(e.message, 5000, "err");
  }
}

function startRenderPolling() {
  startPolling("renderPolling", pollRenderOnce, 1000);
}

async function pollRenderOnce() {
  const st = await ipc("render.status");
  const bar = $("render-bar"), idle = $("render-bar-idle"), active = $("render-bar-active");
  const noteEl = $("session-note"), closeSessionBtn = $("btn-close-session");
  if (noteEl) {
    noteEl.textContent = st.session_open
      ? `CS2 open (PID ${st.session_pid ?? "?"}${st.session_demo ? ` · ${st.session_demo}` : ""})`
      : "";
  }
  if (closeSessionBtn) closeSessionBtn.classList.toggle("hidden", !st.session_open);
  // While a batch runs, show the active bar. When a session is kept open between batches,
  // show the IDLE bar instead so "Render Selected" stays one click away (the re-take flow)
  // and the session is only closed via the explicit "Close CS2" button.
  const hasFailed = !st.running && (st.jobs || []).some((j) => j.status === "failed");
  const showActive = st.running || ((st.jobs && st.jobs.length > 0 && state.wasRendering) && (!st.session_open || hasFailed));
  if (st.running || st.session_open || (st.jobs && st.jobs.length > 0 && state.wasRendering)) {
    bar.classList.remove("hidden");
    if (showActive) { idle.classList.add("hidden"); active.classList.remove("hidden"); }
    else { active.classList.add("hidden"); idle.classList.remove("hidden"); updateRenderBar(); }
    if (!showActive) {
      if (!st.running && state.wasRendering) {
        state.wasRendering = false;
        if (!hasFailed && state.selected.size > 0) {
          state.selected.clear();
          renderHighlights();
        }
        refreshClips();
        toast("Render done. CS2 is still open.", 3000, "ok");
      }
      return;
    }
    const doneCount = st.jobs.filter((j) => ["done", "failed", "cancelled"].includes(j.status)).length;
    const pct = st.total_jobs > 0 ? Math.round(((doneCount + (st.running ? 0.35 : 0)) / st.total_jobs) * 100) : 0;
    $("render-progress-bar").style.width = `${Math.min(100, pct)}%`;
    $("render-cur-label").textContent = st.running ? `[${st.current_index}/${st.total_jobs}] ${st.current_label}` : st.error || st.status_line;
    $("render-status-line").textContent = st.status_line;
    $("btn-render-retry").classList.toggle("hidden", !hasFailed);
    $("btn-render-cancel").textContent = st.running ? "Cancel" : "Close";
    $("render-job-pills").innerHTML = st.jobs.map((j) => {
      const s = j.status === "done" ? "OK" : j.status === "running" ? "..." : j.status === "failed" ? "ERR" : "-";
      return `<span class="job-item ${esc(j.status)}" title="${esc(j.error || j.filename)}">[${s}] ${esc(j.label)}${j.elapsed_s ? ` ${j.elapsed_s}s` : ""}</span>`;
    }).join("");
    const logsEl = $("render-logs");
    logsEl.textContent = (st.logs || []).join("\n");
    logsEl.scrollTop = logsEl.scrollHeight;
    if (!st.running && !st.session_open && state.wasRendering) {
      stopPolling("renderPolling");
      state.wasRendering = false;
      if (!hasFailed && state.selected.size > 0) {
        state.selected.clear();
        renderHighlights();
      }
      refreshClips();
      refetchHighlightsInstant(); // update the "already in Exports" ticks
      toast("Render finished.");
    }
  } else if (!st.running && !st.session_open) {
    stopPolling("renderPolling");
    // Session closed (idle timeout or Close CS2): let the normal selection-driven bar logic resume.
    updateRenderBar();
  }
}

