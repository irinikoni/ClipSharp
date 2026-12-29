/* Highlights: your matches on the left; on the right the rounds of one match and the clip you are making.
   "Best rounds" is the same rounds as one sortable list across all matches (demos.js). */

const HL_TICK = `<svg class="tick" viewBox="0 0 12 12" fill="none" stroke="currentColor" stroke-width="2.2" aria-hidden="true"><path d="M2 6.5 5 9.5 10 3"/></svg>`;

const isStar = (h) => h.kills_count >= state.minKills;
const roundTitle = (h) => (h.kills_count >= 5 ? "ace" : plural(h.kills_count, "kill"));
const mapArt = (map) => `maps/${/^(de|cs)_/.test(map || "") ? map : `de_${map}`}.webp`;

/** The highlight of one round. With everyone listed, the player with the most kills. */
function highlightOf(matchId, round) {
  let best = null;
  for (const h of state.highlights) if (h.match_id === matchId && h.round === round && (!best || h.kills_count > best.kills_count)) best = h;
  return best;
}
function starsOf(matchId) {
  return state.highlights.filter((h) => h.match_id === matchId && isStar(h)).sort((a, b) => a.round - b.round);
}
function openMatch() {
  return state.matches.find((m) => m.match_id === state.matchId) || null;
}

/** "Won 13 : 9", or nothing when the demo has no results. */
function matchScore(m) {
  const known = (m.rounds || []).filter((r) => r.w !== null && r.w !== undefined);
  if (!known.length) return null;
  const us = known.filter((r) => r.w).length, them = known.length - us;
  return { us, them, word: us > them ? "Won" : us < them ? "Lost" : "Draw" };
}

function whenText(mtimeStr) {
  const d = new Date(String(mtimeStr || "").replace(" ", "T"));
  if (Number.isNaN(d.getTime())) return { day: "Earlier", time: "" };
  const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(d).setHours(0, 0, 0, 0)) / 86400000);
  const day = days === 0 ? "Today" : days === 1 ? "Yesterday" : days > 1 && days < 7 ? d.toLocaleDateString("en-GB", { weekday: "long" }) : dayText(mtimeStr);
  return { day, time: d.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" }) };
}

/** Shows a match, and in it the given round, or else its best one. */
function showMatch(matchId, round = null) {
  state.showBest = false;
  state.matchId = matchId;
  const stars = starsOf(matchId).sort((a, b) => b.score - a.score);
  const any = openMatch()?.rounds?.find((r) => highlightOf(matchId, r.n));
  state.round = round ?? stars[0]?.round ?? any?.n ?? null;
  renderHighlights();
  $("rail-main").scrollTop = 0;
}

function renderRail() {
  const box = $("match-rail");
  let day = "";
  box.innerHTML = `<button class="rail-all" type="button" data-best data-key="best" ${state.showBest ? `aria-current="true"` : ""}>Best rounds of all matches</button>` +
    state.matches.map((m) => {
      const when = whenText(m.mtime_str), s = matchScore(m), n = new Set(starsOf(m.match_id).map((h) => h.round)).size;
      const head = when.day !== day ? `<h2>${esc(when.day)}</h2>` : "";
      day = when.day;
      return `${head}<button class="rail-item" type="button" data-match="${esc(m.match_id)}" data-key="m-${esc(m.match_id)}" ${!state.showBest && m.match_id === state.matchId ? `aria-current="true"` : ""}>
        <span class="thumb" style="background-image:url('${esc(mapArt(m.map))}')"></span><b>${esc(m.map_display)}</b>
        <span class="res ${s && s.us < s.them ? "lost" : ""}">${s ? `${s.us} : ${s.them}` : ""}</span><small>${n ? plural(n, "highlight") : "No highlights"}</small></button>`;
    }).join("");
}

function roundButton(m, r, tabStop) {
  const h = highlightOf(m.match_id, r.n), star = h && isStar(h), listed = h && state.selected.has(h.id), on = r.n === state.round;
  const kills = h ? h.kills_count : state.playerQuery === "__all__" ? r.k : 0; // team kills are no highlights
  const label = `Round ${r.n}${r.w === true ? ", won" : r.w === false ? ", lost" : ""}, ${plural(kills, "kill")}${listed ? ", in your list" : ""}`;
  const inner = star ? `<b>${kills >= 5 ? "Ace" : `${kills} kills`}</b>` : `<span class="ks">${"<i></i>".repeat(Math.min(kills, 5))}</span>`;
  return `<button class="rd ${r.w ? "won" : ""} ${star ? "star" : ""} ${r.n === 13 ? "half" : ""}" type="button" data-round="${r.n}" data-key="r-${r.n}" tabindex="${r.n === tabStop ? 0 : -1}"
    aria-pressed="${on}" ${h ? "" : "disabled"} title="${label}" aria-label="${label}">${inner}${listed ? HL_TICK : ""}<small>${r.n}</small></button>`;
}

function renderMatchPage() {
  const box = $("match-page"), m = openMatch();
  if (!m) { box.innerHTML = ""; return; }
  const s = matchScore(m), when = whenText(m.mtime_str), stars = starsOf(m.match_id), left = stars.filter((h) => !state.selected.has(h.id));
  const h = highlightOf(m.match_id, state.round);
  const tabStop = h ? state.round : m.rounds.find((r) => highlightOf(m.match_id, r.n))?.n;
  const results = m.rounds.some((r) => r.w !== null && r.w !== undefined);
  box.innerHTML = `
    <div class="match-hero"><div class="art" style="background-image:url('${esc(mapArt(m.map))}')"></div><div>
      <h1>${esc(m.map_display)}</h1><p class="score">${s ? `${s.word} ${s.us} : ${s.them}, ` : ""}${esc(s ? when.day.toLowerCase().replace(/^\w+day$/, (d) => (d === "today" || d === "yesterday" ? d : `on ${d[0].toUpperCase()}${d.slice(1)}`)) : when.day)} at ${when.time}</p>
      <div class="bar-group"><button class="link-btn" type="button" data-key="coach" data-open-coach="${esc(m.match_id)}">Review in CoachSharp</button></div></div></div>
    <div class="rounds-head"><h2>Rounds</h2><p class="round-key">${results ? `<span><i class="won"></i>Won</span><span><i></i>Lost</span>` : ""}<span><i class="star"></i>Highlight</span><span>Each small bar is a kill</span></p>
      ${stars.length ? `<button class="link-btn" type="button" data-add-all data-key="addall" ${left.length ? "" : "disabled"}>${left.length ? `Add ${stars.length === 1 ? "the highlight" : `all ${stars.length} highlights`} to list` : "Highlights are in your list"}</button>` : ""}</div>
    <div class="round-strip" role="group" aria-label="Rounds">${m.rounds.map((r) => roundButton(m, r, tabStop)).join("")}</div>
    ${h ? roundHtml(h) : `<div class="round-part"><h2>${m.rounds.some((r) => r.k) ? "Pick a round" : "No kills in this match"}</h2><p class="meta-text">Rounds without a kill can't be made into a clip.</p></div>`}`;
}

/** Versions ticked for a round, also before it is in the list. */
function versionsOf(hid) {
  return state.selected.get(hid) || state.draft.get(hid) || new Set(["live"]);
}

function roundHtml(h) {
  const ready = demoReadiness(h), listed = state.selected.has(h.id), chosen = versionsOf(h.id), nudge = getHighlightNudge(h.id);
  const made = (h.exported_variants || []).length > 0;
  const how = [...h.tags.map(tagText), ...(state.playerQuery === "__all__" ? [`by ${h.player_name}`] : [])];
  const kills = h.kills.map((k, i) => {
    const gap = Number(killField(k, "gap_s", "GapS")) || 0, weapon = killField(k, "weapon", "Weapon") || "";
    return `<li class="kill-line"><span class="when">${i === 0 ? "First" : `+${gap.toFixed(1)} s`}</span>${csWeaponIcon(weapon) || "<span></span>"}<span class="who">${esc(killField(k, "victim", "Victim") || "")}</span><span class="tags">${(killField(k, "tags", "Tags") || []).map((t) => esc(tagText(t))).join(", ")}</span></li>`;
  }).join("");
  const versions = VERSIONS.map(([id, name, desc]) => {
    const note = (h.exported_variants || []).includes(id) ? "already made" : id !== "live" && (h.suggested_variants || []).includes(id) ? "suggested" : "";
    return `<label class="version"><input type="checkbox" data-version="${id}" data-key="v-${id}" ${chosen.has(id) ? "checked" : ""} /><span class="version-name">${name}${note ? ` <em>${note}</em>` : ""}</span><small>${desc}</small></label>`;
  }).join("");
  return `<section class="round-part">
    <div class="round-top"><div><h2>Round ${h.round}: ${roundTitle(h)} ${h.weapons.map(weaponHtml).join("")}</h2>
        <p class="meta-text">${how.length ? `${esc(how.join(", "))}. ` : ""}${made ? "You already made a clip of this round. " : ""}${ready.more ? esc(ready.more) : ""}</p></div>
      <div class="bar-group"><button class="btn" type="button" data-list data-key="list">${listed ? "Remove from list" : "Add to list"}</button>${state.selected.size ? "" : `<button class="btn btn-primary" type="button" data-make data-key="make" ${chosen.size ? "" : "disabled"}>Make this clip</button>`}</div></div>
    ${cutHtml(h, nudge)}
    <div class="round-cols"><div><h3>Versions to make</h3><div class="versions">${versions}</div></div><div><h3>Kills, ${h.hs_count} of ${h.kills_count} headshots</h3><ol>${kills}</ol></div></div>
    ${h.demo_path ? `<button class="link-btn compress" type="button" data-vault data-key="vault">Compress this demo to save space</button>` : ""}
  </section>`;
}

/* ---------- The clip bar: drag its ends to choose where the clip starts and stops ---------- */
/** Seconds before the first and after the last kill, now and at most (the host allows 10 s less to 15 s more). */
function cutRange(h) {
  const rate = h.tickrate || 64, n = getHighlightNudge(h.id);
  const lead = (h.first_kill_tick - h.start_tick) / rate, tail = (h.end_tick - h.last_kill_tick) / rate;
  const limit = (now, delta) => [Math.max(0.5, now - delta - 10), now - delta + 15];
  return { lead, tail, kills: (h.last_kill_tick - h.first_kill_tick) / rate, leadLimit: limit(lead, n.pre_delta_s), tailLimit: limit(tail, n.post_delta_s) };
}

function cutHtml(h, nudge) {
  const c = cutRange(h);
  // A fixed frame around the usual clip, so the bar doesn't jump while you change it.
  const before = Math.min(c.leadLimit[1], Math.max(c.lead, c.lead - nudge.pre_delta_s + 5) + 2), after = Math.min(c.tailLimit[1], Math.max(c.tail, c.tail - nudge.post_delta_s + 5) + 2);
  const span = before + c.kills + after, at = (t) => ((before + t) / span) * 100;
  const rate = h.tickrate || 64, ends = [];
  const marks = h.kills.map((k) => {
    const x = at((killField(k, "tick", "Tick") - h.first_kill_tick) / rate), who = String(killField(k, "victim", "Victim") || "").slice(0, 16);
    const half = who.length * 0.62 + 1; // half the name's width in percent, for a narrow window
    let row = ends.findIndex((e) => x - half > e);
    if (row < 0) row = ends.length < 3 ? ends.length : ends.indexOf(Math.min(...ends));
    ends[row] = x + half;
    return `<span class="cut-kill" style="left:${x.toFixed(2)}%;--row:${row}"><em>${esc(who)}</em></span>`;
  }).join("");
  const grip = (side, label, now, [min, max]) => `<button class="grip" type="button" data-side="${side}" data-key="cut-${side}" role="slider" aria-label="${label}" aria-valuemin="${min.toFixed(1)}" aria-valuemax="${max.toFixed(1)}" aria-valuenow="${now.toFixed(1)}" aria-valuetext="${now.toFixed(1)} seconds"></button>`;
  return `<div class="cut" data-span="${span}" style="--rows:${Math.max(1, ends.length)}">${marks}
    <div class="cut-lane"><div class="cut-keep" style="left:${at(-c.lead).toFixed(2)}%;right:${(100 - at(c.kills + c.tail)).toFixed(2)}%">${grip("lead", "Seconds before the first kill", c.lead, c.leadLimit)}<span class="cut-len">${Math.round(h.est_duration_s)} s</span>${grip("tail", "Seconds after the last kill", c.tail, c.tailLimit)}</div></div>
    <p class="meta-text"><span class="cut-text">${cutText(c.lead, c.tail)}</span>${h.has_dead_time_cut ? " The quiet gap between kills is cut out." : ""}${nudge.pre_delta_s || nudge.post_delta_s ? ` <button class="link-btn" type="button" data-undo data-key="undo">Undo changes</button>` : ""}</p></div>`;
}
function cutText(lead, tail) {
  return `Starts ${lead.toFixed(1)} s before the first kill, ends ${tail.toFixed(1)} s after the last. Drag the ends to change that.`;
}

function startCutDrag(e) {
  const grip = e.target.closest(".grip"), h = highlightOf(state.matchId, state.round);
  if (!grip || !h || e.button !== 0) return;
  e.preventDefault();
  grip.focus();
  const side = grip.dataset.side, cut = grip.closest(".cut"), keep = grip.parentElement, c = cutRange(h);
  const perPx = Number(cut.dataset.span) / cut.querySelector(".cut-lane").clientWidth, x0 = e.clientX;
  const now = c[side], [min, max] = c[`${side}Limit`], edge = side === "lead" ? "left" : "right", edge0 = parseFloat(keep.style[edge]);
  let delta = 0;
  const move = (ev) => {
    const raw = (ev.clientX - x0) * perPx * (side === "lead" ? -1 : 1);
    delta = Math.round((Math.max(min, Math.min(max, now + raw)) - now) * 2) / 2; // half seconds
    keep.style[edge] = `${edge0 - (delta / Number(cut.dataset.span)) * 100}%`;
    cut.querySelector(".cut-len").textContent = `${Math.round(h.est_duration_s + delta)} s`;
    cut.querySelector(".cut-text").textContent = cutText(side === "lead" ? now + delta : c.lead, side === "tail" ? now + delta : c.tail);
  };
  const up = () => {
    window.removeEventListener("pointermove", move);
    window.removeEventListener("pointerup", up);
    window.removeEventListener("pointercancel", up);
    if (delta) nudgeHighlight(h.id, side === "lead" ? delta : 0, side === "tail" ? delta : 0);
  };
  window.addEventListener("pointermove", move);
  window.addEventListener("pointerup", up);
  window.addEventListener("pointercancel", up);
}

function onMatchPageKey(e) {
  const step = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
  if (!step) return;
  const grip = e.target.closest(".grip"), h = highlightOf(state.matchId, state.round);
  if (grip && h) {
    e.preventDefault();
    if (grip.dataset.side === "lead") nudgeHighlight(h.id, -step, 0); else nudgeHighlight(h.id, 0, step);
  } else if (e.target.closest(".rd")) {
    e.preventDefault();
    const open = [...document.querySelectorAll(".rd:not(:disabled)")], next = open[open.indexOf(e.target.closest(".rd")) + step];
    if (!next) return;
    state.round = Number(next.dataset.round);
    renderHighlights();
    document.querySelector(`.rd[data-round="${state.round}"]`)?.focus();
  }
}

function onMatchPageClick(e) {
  const btn = e.target.closest("button"), h = highlightOf(state.matchId, state.round);
  if (!btn) return;
  const d = btn.dataset;
  if (d.round) { state.round = Number(d.round); redrawKeepingFocus(); }
  else if (d.openCoach) openCoach(d.openCoach);
  else if ("addAll" in d) { for (const x of starsOf(state.matchId)) if (!state.selected.has(x.id)) state.selected.set(x.id, new Set(versionsOf(x.id))); redrawKeepingFocus(); }
  else if (!h) return;
  else if ("list" in d) toggleHighlight(h.id);
  else if ("make" in d) startRender(false, false, [{ highlight: h, variants: [...versionsOf(h.id)] }]);
  else if ("undo" in d) nudgeHighlight(h.id, 0, 0, true);
  else if ("vault" in d) window.vaultMatchDemo(h.match_id, h.demo_path, Number(h.network_protocol) || 0, btn);
}

function bindMatchPage() {
  $("match-rail").addEventListener("click", (e) => {
    const btn = e.target.closest("button");
    if (!btn) return;
    if (btn.dataset.match) showMatch(btn.dataset.match);
    else { state.showBest = true; renderHighlights(); $("rail-main").scrollTop = 0; }
    document.querySelector(`#match-rail [aria-current]`)?.focus({ preventScroll: true });
  });
  $("match-page").addEventListener("click", onMatchPageClick);
  $("match-page").addEventListener("keydown", onMatchPageKey);
  $("match-page").addEventListener("pointerdown", startCutDrag);
  $("match-page").addEventListener("change", (e) => {
    const h = highlightOf(state.matchId, state.round);
    if (h && e.target.dataset.version) toggleVariant(h.id, e.target.dataset.version);
  });
}
