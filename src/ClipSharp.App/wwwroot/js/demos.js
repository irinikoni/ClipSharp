/** Every round with a kill can be picked, but for everyone at once only the highlights are listed. */
function roundsWanted() {
  return state.playerQuery === "__all__" ? state.minKills : 1;
}

/* ==================== FINDING MATCHES ==================== */
async function triggerScan() {
  state.foundNothing = false;
  $("scan-progress").classList.remove("hidden");
  $("scan-bar").style.width = "4%";
  $("scan-msg").textContent = "Looking for demos...";
  try {
    await ipc("scan.start", {});
    watchScan();
  } catch (e) {
    finishScan();
    toast(`Couldn't look for matches: ${e.message}`, 5000, "err");
  }
}

function watchScan() {
  $("scan-progress").classList.remove("hidden");
  startPolling("scanPolling", pollScanStatus, 400, finishScan);
  renderSetup();
}

function finishScan() {
  $("scan-progress").classList.add("hidden");
  state.firstScanPending = false;
  renderHighlights();
}

/** The one button for new matches: asks Steam when that is set up, then reads what is on disk. */
function checkForMatches() {
  if (state.status?.steam_auth?.has_match_auth_code) startMatchSync();
  else triggerScan();
}

async function pollScanStatus() {
  const data = await ipc("scan.status", { player: state.playerQuery, min_kills: roundsWanted() });
  const sc = data.scan;
  if (sc.running) {
    const pct = sc.total > 0 ? Math.round((sc.done / sc.total) * 100) : 4;
    $("scan-bar").style.width = `${pct}%`;
    $("scan-msg").textContent = sc.total > 0 ? `Reading demo ${Math.min(sc.done + 1, sc.total)} of ${sc.total}` : "Looking for demos...";
    renderSetup();
    return;
  }
  stopPolling("scanPolling");
  $("scan-progress").classList.add("hidden");
  state.firstScanPending = false;
  state.foundNothing = !(data.demos || []).length;
  applyScanResponse(data);
}

async function refetchHighlightsInstant() {
  try {
    const data = await ipc("scan.status", { player: state.playerQuery, min_kills: roundsWanted() });
    applyScanResponse(data);
  } catch (e) {
    toast(`Couldn't refresh the list: ${e.message}`, 4000, "err");
  }
}

function applyScanResponse(data) {
  state.demosScanned = (data.demos || []).length;
  state.matches = (data.demos || []).filter((m) => m.match_id).sort((a, b) => b.mtime - a.mtime);
  state.highlights = data.highlights || [];
  state.nudges = data.nudges || {};

  const older = Number(data.scan?.hidden_older || 0);
  $("highlights-note").textContent = older > 0 ? `These are your ${state.demosScanned} newest matches. ${plural(older, "older one")} not listed.` : "";
  $("highlights-note").classList.toggle("hidden", older === 0);

  const failed = Number(data.scan?.failed || 0);
  $("scan-failed").textContent = failed > 0 ? `${plural(failed, "demo")} couldn't be read. The file may be incomplete: download the match again in CS2.` : "";
  $("scan-failed").classList.toggle("hidden", failed === 0);

  state.highlightIndex.clear();
  for (const h of state.highlights) state.highlightIndex.set(h.id, h);
  for (const hid of Array.from(state.selected.keys())) {
    if (!state.highlightIndex.has(hid)) state.selected.delete(hid);
  }
  if (data.default_player === "__all__" && !state.playerQuery) state.playerQuery = "__all__"; // nobody signed in to Steam here
  populatePlayerDropdown(data.players || [], data.default_player);
  if (state.waitForMatch && state.matches.some((m) => m.match_id === state.waitForMatch)) {
    const id = state.waitForMatch;
    state.waitForMatch = null;
    showMatch(id);
    return;
  }
  redrawKeepingFocus();
}

/* ==================== FIRST RUN ==================== */
function setupState() {
  const st = state.status;
  const cs2 = Boolean(st?.csgo_dir);
  const tools = Boolean(st?.deps?.ready_basic);
  const matches = state.demosScanned > 0;
  return { cs2, tools, matches, done: cs2 && tools && matches };
}

/** Shows the three setup steps until each is done. Returns true while they are on screen. */
function renderSetup() {
  if (!state.status) return false;
  const s = setupState();
  const waiting = s.cs2 && s.tools && state.firstScanPending;
  const show = !s.done && !waiting && !(state.setupSkipped && s.matches);
  $("setup").classList.toggle("hidden", !show);
  $("hl-page").classList.toggle("hidden", show);
  if (!show) return false;

  if (!s.tools && !state.planAsked) { state.planAsked = true; loadToolSizes(); }
  const st = state.status;
  const size = state.plan?.blur?.size_mb ? `${Math.round(state.plan.blur.size_mb)} MB` : "about 170 MB";
  const scanning = Boolean(state.scanPolling);
  const mark = (done, n) => `<span class="step-mark" aria-label="${done ? "Done" : `Step ${n}`}">${done ? "✓" : n}</span>`;
  const step = (n, done, title, text, action, extra = "") => `
    <div class="step ${done ? "done" : ""}">${mark(done, n)}
      <div><div class="step-title">${title}</div><div class="step-text">${text}</div></div>
      <div class="bar-group">${done ? "" : action}</div>${extra}
    </div>`;
  const bar = (label, pct) => `<div class="progress"><span>${esc(label)}</span><span class="bar"><i style="width:${pct}%"></i></span></div>`;

  $("setup-steps").innerHTML =
    step(1, s.cs2, s.cs2 ? "Counter-Strike 2 found" : "Find Counter-Strike 2",
      s.cs2 ? `<span class="path">${esc(st.csgo_dir)}</span>` : "Steam didn't tell us where it is. Choose the Counter-Strike Global Offensive folder.",
      `<button class="btn btn-primary" data-action="browse-csgo">Choose folder</button>`) +
    step(2, s.tools, s.tools ? "Video tools installed" : "Install the video tools",
      s.tools ? "FFmpeg and motion blur are ready." : `FFmpeg and blur, two free programs that make the video. ${size}, no admin rights needed.`,
      `<button class="btn ${s.cs2 ? "btn-primary" : ""}" data-action="install-dep" data-mode="blur" ${state.depInstalling ? "disabled" : ""}>Install</button>`,
      state.depInstalling || state.depError
        ? (state.depError ? `<div class="step-text bad" style="grid-column:2/-1">${esc(state.depError)}</div>` : bar($("dep-progress-msg").textContent, state.depPct || 2)) : "") +
    step(3, s.matches, s.matches ? `${plural(state.demosScanned, "match", "matches")} ready` : "Add your matches",
      s.matches ? "You can add more at any time."
        : `${state.foundNothing && !scanning ? `<strong class="warn">No replays found on this PC yet.</strong> ` : ""}In CS2, open Watch, then Your Matches, and download a match. Then press Find my matches.<br>ClipSharp moves those replays to <span class="path">${esc(st.archive_root || "its archive folder")}</span> so CS2 can't delete them.`,
      `<button class="btn ${s.cs2 && s.tools ? "btn-primary" : ""}" data-action="trigger-scan" ${scanning || !s.cs2 ? "disabled" : ""}>Find my matches</button><button class="btn" data-action="add-demos">Add demo files</button>`,
      scanning && !s.matches ? bar($("scan-msg").textContent, parseInt($("scan-bar").style.width, 10) || 4) : "") +
    `<p class="meta-text setup-more">${s.matches
      ? `<button class="link-btn" data-action="skip-setup">Look at my highlights first</button>`
      : `ClipSharp can also download matches from Steam for you. <button class="link-btn" data-action="open-settings" data-pane="set-matches">Set that up</button>`}</p>`;
  return true;
}

/* ==================== HIGHLIGHTS ==================== */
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
    h.start_tick -= Math.round((nextPre - prev.pre_delta_s) * (h.tickrate || 64));
    h.end_tick += Math.round((nextPost - prev.post_delta_s) * (h.tickrate || 64));
    h.est_duration_s = Math.max(0.1, Math.round((Number(h.est_duration_s || 0) + diff) * 10) / 10);
  }
  redrawKeepingFocus();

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
  const opts = [`<option value="">You</option>`, `<option value="__all__">Everyone</option>`];
  for (const p of players) {
    const sid = sidStr(p.steamid64);
    validValues.add(sid);
    const aliases = p.aliases || [];
    state.playerAliasesBySid.set(sid, aliases);
    // Legacy payloads may carry the same SteamID as a rounded JSON number in
    // highlights; index that form too so alias search keeps working.
    const num = Number(sid);
    if (sid && Number.isFinite(num) && String(num) !== sid) state.playerAliasesBySid.set(String(num), aliases);
    const tag = p.is_primary ? " (you)" : p.is_local ? " (your other account)" : "";
    opts.push(`<option value="${esc(sid)}">${esc(p.name)}${tag}, ${plural(p.matches, "match", "matches")}</option>`);
  }
  sel.innerHTML = opts.join("");
  if (prev && validValues.has(prev)) sel.value = prev;
  else if (prev && !validValues.has(prev)) { state.playerQuery = ""; sel.value = ""; }
  else if (defaultPlayer === "__all__") sel.value = "__all__";
}

function getFilteredHighlights() {
  let list = state.highlights.filter(isStar);
  const f = state.activeFilter;
  if (f === "new") list = list.filter((h) => !(h.exported_variants || []).length && !h.is_rendered);
  else if (f === "clutch") list = list.filter((h) => h.clutch_1vx >= 2);
  else if (f === "special") list = list.filter((h) => h.has_smoke || h.has_wall || h.has_blind || h.has_noscope);

  const q = state.searchQuery.trim().toLowerCase();
  if (q) {
    list = list.filter((h) => {
      const aliases = aliasesForSid(h.player_steamid64).join(" ");
      const hay = `${h.match_id || ""} ${h.map_display} ${h.map} r${h.round} ${h.player_name} ${aliases} ${h.weapons.map((w) => `${w} ${csWeaponName(w)}`).join(" ")} ${h.tags.join(" ")} ${h.kills.map((k) => killField(k, "victim", "Victim") ?? "").join(" ")}`.toLowerCase();
      return hay.includes(q);
    });
  }

  if (state.sortBy === "recent") list.sort((a, b) => b.mtime - a.mtime || b.round - a.round);
  else if (state.sortBy === "kills") list.sort((a, b) => b.kills_count - a.kills_count || b.score - a.score);
  else if (state.sortBy === "fastest") list.sort((a, b) => a.span_s - b.span_s || b.kills_count - a.kills_count);
  else list.sort((a, b) => b.score - a.score || b.mtime - a.mtime);
  return list;
}

/** Can this demo be rendered with the CS2 versions on this PC, in plain words. */
function demoReadiness(h) {
  const st = h.protocol_status || "unknown";
  if (st === "live_ready") return { ok: true, text: "Ready" };
  if (st === "anchor_ready" || st === "overlay_ready") return { ok: true, text: "Ready", more: "Plays in an older CS2 version you saved." };
  const offer = "ClipSharp offers to download it when you render.";
  if (st.startsWith("needs_branch_")) return { ok: false, text: `Needs CS2 ${st.slice("needs_branch_".length)}`, more: `This match was played on an older CS2 version. ${offer}` };
  if (st.startsWith("needs_pack_")) return { ok: false, text: `Needs CS2 from ${st.slice("needs_pack_".length)}`, more: `This match was played on an older CS2 version. ${offer}` };
  if (st === "needs_overlay") return { ok: false, text: "Needs an older CS2", more: `Part of that version is already saved. ${offer}` };
  if (st === "incompatible") return { ok: false, text: "Too old to play", more: "No CS2 version that plays this demo can be downloaded anymore." };
  return { ok: false, text: "Version unknown", more: "The demo doesn't say which CS2 version it needs. Rendering may still work." };
}

const VERSIONS = [
  ["live", "Normal", "What the player saw, with your Look settings"],
  ["xray", "X-ray", "Enemies show through walls"],
  ["lowflash_xray", "X-ray, dim flashes", "Same, with flashbangs at 30%"],
  ["fragmovie", "Fragmovie", "Killfeed only, strong colors, more blur"],
  ["cinematic", "Cinematic", "No HUD and no radar"],
  ["slowmo", "Slow motion", "Half speed"],
];

const TAG_WORDS = { SMOKE: "Through smoke", WALL: "Wallbang", BLIND: "While blind", NOSCOPE: "No-scope", AIR: "In the air", HS: "Headshot" };
function tagText(t) {
  const up = String(t).toUpperCase();
  if (up.includes("CLUTCH")) return `${String(t).toLowerCase().replace(" clutch", "")} clutch`;
  return TAG_WORDS[up] || String(t);
}
function tagHtml(t) {
  return `<span class="tag">${csTagIcon(t)}${esc(tagText(t))}</span>`;
}
function weaponHtml(w) {
  return `<span class="wpn-chip">${csWeaponIcon(w)}<span>${esc(csWeaponName(w))}</span></span>`;
}
function dayText(mtimeStr) {
  const d = new Date(String(mtimeStr || "").replace(" ", "T"));
  return Number.isNaN(d.getTime()) ? String(mtimeStr || "") : d.toLocaleDateString("en-GB", { day: "numeric", month: "short", ...(d.getFullYear() !== new Date().getFullYear() ? { year: "numeric" } : {}) });
}

function renderHighlights() {
  // Voice chat only exists in some demos (never Valve matchmaking), so the option hides without one.
  $("row-player-voices").classList.toggle("hidden", !state.highlights.some((h) => h.has_voice));
  updateRenderBar();
  if (renderSetup()) return;

  if (!openMatch() && state.matches.length) {
    // Open the newest match that has something to show.
    const first = state.matches.find((m) => starsOf(m.match_id).length) || state.matches[0];
    state.matchId = first.match_id;
    state.round = starsOf(first.match_id).sort((a, b) => b.score - a.score)[0]?.round ?? first.rounds.find((r) => highlightOf(first.match_id, r.n))?.n ?? null;
  }
  $("match-page").classList.toggle("hidden", state.showBest);
  $("best-page").classList.toggle("hidden", !state.showBest);
  if (activeTabName() === "highlights") setLookMap(state.showBest ? "" : openMatch()?.map);
  renderRail();
  if (state.showBest) renderBestRounds(); else renderMatchPage();
}

/** Every highlight of every match in one list, to tick many at once. */
function renderBestRounds() {
  const list = getFilteredHighlights();
  const loading = state.demosScanned === 0;
  $("hl-summary").textContent = loading ? "" : `${plural(list.length, "round")} from ${plural(state.demosScanned, "match", "matches")}. Tick the ones you want as clips.`;
  $("btn-clear-sel").disabled = state.selected.size === 0;
  $("highlights-table-wrap").classList.toggle("hidden", !list.length);
  $("highlights-empty").classList.toggle("hidden", loading || list.length > 0);

  if (!list.length) {
    state.current = null;
    const who = state.playerQuery && state.playerQuery !== "__all__" ? "this player" : state.playerQuery ? "anyone" : "you";
    const filtered = state.activeFilter !== "all" || state.searchQuery.trim();
    $("empty-text").textContent = filtered ? "Nothing matches these filters" : `No rounds with ${state.minKills} or more kills for ${who}`;
    $("empty-actions").innerHTML =
      (filtered ? `<button class="btn" data-action="reset-filters">Clear filters</button>` : "") +
      (!filtered && state.minKills > 2 ? `<button class="btn" data-action="set-min-kills" data-kills="2">Show rounds with 2 kills</button>` : "") +
      (!filtered && state.minKills <= 2 && state.minKills > 1 ? `<button class="btn" data-action="set-min-kills" data-kills="1">Show every kill</button>` : "");
    return;
  }

  if (!list.some((h) => h.id === state.current)) state.current = list[0].id;
  $("hl-table").classList.toggle("hide-player-col", !state.playerQuery);
  $("chk-all").checked = list.every((h) => state.selected.has(h.id));
  $("chk-all").indeterminate = !$("chk-all").checked && list.some((h) => state.selected.has(h.id));

  const hadFocus = Boolean(document.activeElement?.closest(".hl-row"));
  $("highlights-list").innerHTML = list.map((h) => {
    const ready = demoReadiness(h);
    const made = (h.exported_variants || []).length > 0 || h.is_rendered;
    const chosen = state.selected.get(h.id);
    const status = chosen ? `<span class="chosen">In your list</span>`
      : !ready.ok ? `<span class="warn">${esc(ready.text)}</span>` : made ? `<span class="good">Clip made</span>` : `<span class="meta-text">Ready</span>`;
    return `
      <tr class="hl-row is-link" data-row-id="${esc(h.id)}" tabindex="${h.id === state.current ? 0 : -1}" aria-label="Open ${esc(h.map_display)}, round ${h.round}">
        <td class="col-chk"><input type="checkbox" tabindex="-1" data-check="${esc(h.id)}" aria-label="Make a clip of ${esc(h.map_display)}, round ${h.round}" ${chosen ? "checked" : ""} /></td>
        <td><span class="main-line">${esc(h.map_display)}, round ${h.round}</span><span class="sub-line">${esc(dayText(h.mtime_str))}</span></td>
        <td><span class="kills">${h.kills_count >= 5 ? "Ace" : plural(h.kills_count, "kill")}</span></td>
        <td class="col-player">${esc(h.player_name)}</td>
        <td><span class="how">${h.weapons.map(weaponHtml).join("")}${h.tags.map(tagHtml).join("")}</span></td>
        <td class="num">${Math.round(h.est_duration_s)} s</td>
        <td>${status}</td>
      </tr>`;
  }).join("");
  if (hadFocus) focusCurrentRow();
}

function focusCurrentRow() {
  document.querySelector('.hl-row[tabindex="0"]')?.focus();
}

/** Redraws the page and puts the keyboard back on the control that was just used. */
function redrawKeepingFocus() {
  const key = document.activeElement?.closest("#hl-page") ? document.activeElement.dataset.key : null;
  renderHighlights();
  if (key) document.querySelector(`#hl-page [data-key="${CSS.escape(key)}"]`)?.focus({ preventScroll: true });
}

/** From the list to that round in its match. */
function openRow(hid) {
  const h = state.highlightIndex.get(hid);
  state.current = hid;
  if (h) showMatch(h.match_id, h.round);
}

function setCurrent(hid) {
  state.current = hid;
  document.querySelectorAll(".hl-row").forEach((tr) => { tr.tabIndex = tr.dataset.rowId === hid ? 0 : -1; });
  focusCurrentRow();
}

function onListKey(e) {
  if (!e.target.matches(".hl-row")) return;
  const rows = Array.from(document.querySelectorAll(".hl-row"));
  const i = rows.findIndex((r) => r.dataset.rowId === state.current);
  const go = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: rows.length - 1 }[e.key];
  if (go !== undefined) {
    e.preventDefault();
    const row = rows[Math.max(0, Math.min(rows.length - 1, go))];
    if (row) { setCurrent(row.dataset.rowId); row.scrollIntoView({ block: "nearest" }); }
  } else if (e.key === "Enter") {
    e.preventDefault();
    openRow(state.current);
  } else if (e.key === " ") {
    e.preventDefault();
    toggleHighlight(state.current);
  }
}

window.triggerScan = triggerScan;
window.setMinKills = (n) => { state.minKills = n; $("sel-min-kills").value = String(n); refetchHighlightsInstant(); saveSettings({ min_kills: n }, true); };
window.resetFilters = () => { state.activeFilter = "all"; state.searchQuery = ""; $("sel-filter").value = "all"; $("inp-search").value = ""; renderHighlights(); };

function toggleHighlight(hid, force = null) {
  const next = force === null ? !state.selected.has(hid) : force;
  if (next) { if (!state.selected.has(hid)) state.selected.set(hid, new Set(versionsOf(hid).size ? versionsOf(hid) : ["live"])); }
  else state.selected.delete(hid);
  state.current = hid;
  redrawKeepingFocus();
}

/** Ticks or unticks one version. Without any version left, the round leaves the list. */
function toggleVariant(hid, vid) {
  const next = new Set(versionsOf(hid));
  if (next.has(vid)) next.delete(vid); else next.add(vid);
  state.draft.set(hid, next);
  if (state.selected.has(hid)) { if (next.size) state.selected.set(hid, next); else state.selected.delete(hid); }
  redrawKeepingFocus();
}

function updateRenderBar() {
  const bar = $("render-bar"), idle = $("render-bar-idle"), active = $("render-bar-active");
  if (!active.classList.contains("hidden")) { bar.classList.remove("hidden"); return; }
  let rounds = 0, clips = 0, sec = 0;
  for (const [hid, vars] of state.selected.entries()) {
    const h = state.highlightIndex.get(hid);
    if (!h) continue;
    rounds++; clips += vars.size;
    for (const v of vars) sec += v === "cinematic" || v === "slowmo" ? h.est_duration_s * 0.7 + 10 : v === "xray" || v === "lowflash_xray" ? h.est_duration_s * 2.6 + 25 : h.est_duration_s * 4.2 + 30;
  }
  // The bar also stays while CS2 is kept open, because that is where you close it.
  const sessionOpen = Boolean($("session-note").textContent);
  bar.classList.toggle("hidden", rounds === 0 && !sessionOpen);
  idle.classList.remove("hidden");
  $("btn-render-start").classList.toggle("hidden", rounds === 0);
  $("btn-list-clear").classList.toggle("hidden", rounds === 0);
  $("sel-summary-title").textContent = rounds ? `${plural(rounds, "round")} in your list` : "";
  $("sel-summary-sub").textContent = rounds ? `Takes about ${plural(Math.max(1, Math.round(sec / 60)), "minute")}` : "";
  $("btn-render-start").textContent = `Make ${plural(clips, "clip")}`;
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
          toast(res.message || "That CS2 version was saved but can't be used. Check Storage, CS2 versions.", 7000, "err");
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
          toast(`CS2 ${res.branch_name} was saved but can't be found. Check for new matches and try again.`, 7000, "err");
          return;
        }
        acquisition.attempted.add(key);
        activateTab("packs");
        activatePane("st-versions");
        $("archive-bar").style.width = "3%";
        $("archive-progress-msg").textContent = res.message;
        startArchivePolling(async (p) => {
          if (state.renderAcquisition !== acquisition) return;
          if (p.error || p.phase === "cancelled") {
            clearRenderAcquisition();
            toast(`Render not started: ${p.error || p.message || "the download was cancelled."}`, 6000, "err");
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
      toast(`Couldn't start rendering: ${e.message}`, 6000, "err");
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

function renderResultText(jobs) {
  const n = (status) => jobs.filter((j) => j.status === status).length;
  const parts = [];
  if (n("done")) parts.push(`${plural(n("done"), "clip")} ready`);
  if (n("failed")) parts.push(`${n("failed")} failed`);
  if (n("cancelled")) parts.push(`${n("cancelled")} cancelled`);
  return parts.join(", ") || "Nothing was rendered";
}
function toastRenderResult(jobs) {
  toast(`${renderResultText(jobs)}.`, 5000, jobs.some((j) => j.status === "failed") ? "err" : "ok");
}
function showRenderDetails(on) {
  $("render-details").classList.toggle("hidden", !on);
  $("btn-toggle-logs").textContent = on ? "Hide details" : "Show details";
  $("btn-toggle-logs").setAttribute("aria-expanded", String(on));
}

function startRenderPolling() {
  startPolling("renderPolling", pollRenderOnce, 1000, () => { state.wasRendering = false; });
}

async function pollRenderOnce() {
  const st = await ipc("render.status");
  const bar = $("render-bar"), idle = $("render-bar-idle"), active = $("render-bar-active");
  const noteEl = $("session-note"), closeSessionBtn = $("btn-close-session");
  if (noteEl) {
    noteEl.textContent = st.session_open
      ? "CS2 is still open, so the next clip starts faster"
      : "";
  }
  if (closeSessionBtn) closeSessionBtn.classList.toggle("hidden", !st.session_open);
  // While a batch runs, show the active bar. When a session is kept open between batches,
  // show the IDLE bar instead so "Render Selected" stays one click away (the re-take flow)
  // and the session is only closed via the explicit "Close CS2" button.
  const failedCount = (st.jobs || []).filter((j) => j.status === "failed").length;
  const hasFailed = !st.running && failedCount > 0;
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
        refetchHighlightsInstant();
        toastRenderResult(st.jobs || []);
      }
      return;
    }
    const doneCount = st.jobs.filter((j) => ["done", "failed", "cancelled"].includes(j.status)).length;
    const pct = st.total_jobs > 0 ? Math.round(((doneCount + (st.running ? 0.35 : 0)) / st.total_jobs) * 100) : 0;
    $("render-progress-bar").style.width = `${Math.min(100, pct)}%`;
    $("render-cur-label").textContent = st.running ? `Clip ${st.current_index} of ${st.total_jobs}: ${st.current_label}` : renderResultText(st.jobs);
    $("render-status-line").textContent = st.running ? st.status_line : st.error || "";
    $("btn-render-retry").classList.toggle("hidden", !hasFailed);
    $("btn-render-cancel").textContent = st.running ? "Cancel" : "Close";
    const words = { done: ["Done", "good"], running: ["Working", ""], failed: ["Failed", "bad"], cancelled: ["Cancelled", "meta-text"] };
    $("render-job-pills").innerHTML = st.jobs.map((j) => {
      const [word, cls] = words[j.status] || ["Waiting", "meta-text"];
      return `<li><span class="${cls}">${word}</span><span>${esc(j.label)}${j.error ? `<br><span class="bad">${esc(j.error)}</span>` : ""}</span><span class="meta-text num">${j.elapsed_s ? `${j.elapsed_s}s` : ""}</span></li>`;
    }).join("");
    if (hasFailed) showRenderDetails(true);
    const logsEl = $("render-logs");
    logsEl.textContent = (st.logs || []).join("\n");
    if (!logsEl.matches(":hover")) logsEl.scrollTop = logsEl.scrollHeight;
    if (!st.running && !st.session_open && state.wasRendering) {
      stopPolling("renderPolling");
      state.wasRendering = false;
      if (!hasFailed && state.selected.size > 0) {
        state.selected.clear();
        renderHighlights();
      }
      refreshClips();
      refetchHighlightsInstant(); // which versions are already made
      toastRenderResult(st.jobs);
    }
  } else if (!st.running && !st.session_open) {
    stopPolling("renderPolling");
    // Session closed (idle timeout or Close CS2): let the normal selection-driven bar logic resume.
    updateRenderBar();
  }
}

