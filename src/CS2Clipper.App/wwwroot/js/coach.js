const COACH_METRIC_DOCS = {
  score: {
    title: "Score (Local Rating)",
    scale: "~1.00 avg · 1.20+ strong",
    def: "Local match rating built straight from demo events, no cloud or HLTV needed. Rewards damage, kills, assists, survival, and round involvement. Deaths pull it down.",
    formula: "0.0073×KAST + 0.3591×KPR − 0.5329×DPR + 0.2372×Impact + 0.0032×ADR + 0.1587",
    tips: [
      "Stop throwing away man-down rounds. DPR carries the biggest penalty.",
      "Trade teammates and stay active every round to push KAST above 70%.",
      "Pair high-damage utility with entry duels to lift ADR and Impact together.",
    ],
    getVal: (t) => t.rating,
    fmt: (v) => v.toFixed(2),
    classify: (v) => v >= 1.15 ? "ok" : v < 0.85 ? "err" : "",
    color: "#F59E0B",
    invert: false,
  },
  adr: {
    title: "ADR (Average Damage per Round)",
    scale: "75–85 solid · 95+ strong",
    def: "Total enemy damage (guns, HE, molotov) divided by rounds played. Shows impact even when a teammate finishes the kill.",
    tips: [
      "Use HE/molotov on common defaults to bank chip damage before gunfights start.",
      "Don't dry-peek into crossfires; trade with a teammate to avoid 0-damage rounds.",
    ],
    getVal: (t) => t.adr,
    fmt: (v) => v.toFixed(1),
    classify: (v) => v >= 90 ? "ok" : v < 65 ? "err" : "",
    color: "#e0922f",
    invert: false,
  },
  kd: {
    title: "K/D Ratio",
    scale: "1.00 even · 1.20+ positive",
    def: "Kills divided by deaths across selected matches. Useful alongside KAST and ADR so eco frags or baiting don't inflate perceived impact.",
    tips: [
      "Disengage after getting 1 kill on CT side instead of re-peeking into a trade.",
      "Hold off-angles with an escape path rather than wide-swinging every round.",
    ],
    getVal: (t) => t.deaths > 0 ? t.kills / t.deaths : t.kills,
    fmt: (v) => v.toFixed(2),
    classify: (v) => v >= 1.15 ? "ok" : v < 0.85 ? "err" : "",
    color: "#6aa9e8",
    invert: false,
  },
  kast: {
    title: "KAST %",
    scale: "68–72% avg · 75%+ strong",
    def: "Share of rounds where you got a Kill, Assist, Survived, or were Traded within 5 seconds. Good gauge of round-to-round impact.",
    tips: [
      "Stay within trade range when taking map control.",
      "Save or anchor cleanly in lost retakes to turn dead rounds into survivals.",
    ],
    getVal: (t) => t.kast_pct,
    fmt: (v) => `${v.toFixed(0)}%`,
    classify: (v) => v >= 74 ? "ok" : v < 60 ? "err" : "",
    color: "#10B981",
    invert: false,
  },
  hs: {
    title: "Headshot % (Kills)",
    scale: "40–50% rifle · weapon dependent",
    def: "Share of your kills finished with a headshot. Higher is great on rifles/pistols, though AWP/shotgun/SMG usage naturally pulls it down.",
    tips: [
      "Track common doorway corners at head level before swinging.",
      "Burst the first 2–3 bullets instead of crouching into a chest spray early.",
    ],
    getVal: (t) => t.hs_pct,
    fmt: (v) => `${v.toFixed(0)}%`,
    classify: (v) => v >= 48 ? "ok" : v < 28 ? "err" : "",
    color: "#6aa9e8",
    invert: false,
  },
  strafe: {
    title: "Counter-Strafe %",
    scale: "Target ≥ 78% stopped",
    def: "Share of rifle and pistol shots fired at or below 34% of standing max speed (the accurate window). Lower means you shoot while still moving.",
    tips: [
      "Tap the opposite movement key just before clicking your first bullet.",
      "Drill A/D stop-and-tap rhythm on Aim_Rush or Aim Botz for 5 minutes pre-queue.",
    ],
    getVal: (t) => t.counter_strafe_pct,
    fmt: (v) => `${v.toFixed(0)}%`,
    classify: (v) => v >= 78 ? "ok" : v < 65 ? "err" : "",
    color: "#6ec884",
    invert: false,
  },
  ttd: {
    title: "Time-to-Damage (TTD)",
    scale: "Lower is better · Target ≤ 520ms",
    def: "Average milliseconds from your opening shot toward an enemy (within 22 deg of crosshair) to your first hit on them. Instant 0ms first-bullet hits are excluded so they do not artificially lower the correction average.",
    tips: [
      "Tighten passive crosshair placement so you don't need a large micro-flick before firing.",
      "Practice moving target tracking on Fast Aim / Reflex Training.",
    ],
    getVal: (t) => t.ttd_ms,
    fmt: (v) => `${Math.round(v)}ms`,
    classify: (v) => v <= 420 ? "ok" : v >= 600 ? "err" : "",
    color: "#f09595",
    invert: true,
  },
  preaim: {
    title: "Pre-aim Error (°)",
    scale: "Lower is better · < 6° strong",
    def: "Angular distance (in degrees) between where your crosshair was aimed and the nearest visible enemy when your opening bullet fired.",
    tips: [
      "Pre-aim angles tightly on the wall edge when clearing common spots (Yprac/Refrag style).",
      "Check the Hit Regions pitch hint. If it reads low or high, reset crosshair height on a wall marker.",
    ],
    getVal: (t) => t.crosshair_err_deg,
    fmt: (v) => `${v.toFixed(1)}°`,
    classify: (v) => v <= 6 ? "ok" : v >= 12 ? "err" : "",
    color: "#f09595",
    invert: true,
  },
  aim: {
    title: "Aim Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Combines headshot kill rate, overall accuracy, opening-bullet pre-aim error, and time-to-damage into one 0–100 score.",
    formula: "HS%×0.8 + Acc%×1.4 + clamp((16−PreAim°)×2.2, −15..22) + clamp((650−TTD)/20, −15..18)",
    tips: [
      "Raising raw accuracy (even +4%) contributes the biggest steady gain.",
      "Lowering pre-aim error boosts both Aim and TTD simultaneously.",
    ],
    getVal: (t) => t.accuracy_pct,
    fmt: (v) => `${v.toFixed(1)}% acc`,
    classify: (v) => v >= 24 ? "ok" : v < 15 ? "err" : "",
    color: "#10B981",
    invert: false,
    matchLabel: "Recent Accuracy",
  },
  movement: {
    title: "Movement Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Directly grades how consistently you counter-strafe below the 34% accurate speed cap before firing.",
    formula: "clamp(CounterStrafe% × 1.12, 0..100)",
    tips: [
      "Never shoot mid-swing. Stop first, then burst.",
      "Clear angles with crisp A/D peeks instead of holding W diagonally.",
    ],
    getVal: (t) => t.counter_strafe_pct,
    fmt: (v) => `${v.toFixed(0)}%`,
    classify: (v) => v >= 78 ? "ok" : v < 65 ? "err" : "",
    color: "#6ec884",
    invert: false,
    matchLabel: "Recent Counter-Strafe",
  },
  spray: {
    title: "Spray Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Grades bullet 4+ spray accuracy alongside your first-3-bullet burst accuracy.",
    formula: "clamp(SprayAcc% × 3.1 + BurstAcc% × 0.6, 0..100)",
    tips: [
      "Drill the first 10 bullets of AK-47 / M4 on Recoil Master until the vertical pull is automatic.",
      "Reset spray after 5–6 missed bullets by strafing instead of committing blindly.",
    ],
    getVal: (t) => t.spray_acc_pct,
    fmt: (v) => `${v.toFixed(1)}%`,
    classify: (v) => v >= 25 ? "ok" : v < 15 ? "err" : "",
    color: "#F59E0B",
    invert: false,
    matchLabel: "Recent Spray Acc",
  },
  utility: {
    title: "Utility Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Rewards enemy blind time and HE/molotov damage while penalizing team flashes and dying with unused grenades.",
    formula: "35 + EnemyFlashS×2.4 + UtilDmg×0.45 − TeamFlashS×6.0 − UnusedNades/Death×10.0",
    tips: [
      "Team flashes carry a 6x penalty. Throw high pop-flashes behind your teammates' sightlines.",
      "Use your HE/molly early in executes or holds so you don't die holding full utility.",
    ],
    getVal: (t) => t.util_dmg || 0,
    fmt: (v) => `${Math.round(v)} dmg`,
    classify: (v) => v >= 70 ? "ok" : v < 25 ? "err" : "",
    color: "#F59E0B",
    invert: false,
    matchLabel: "Recent Utility Damage",
  },
  opening: {
    title: "Opening Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Measures how often you win the first duel of the round (first non-teamkill engagement).",
    formula: "clamp(OpeningWR% × 1.4 + 10, 0..100)",
    tips: [
      "Ask for a teammate flash before challenging contested mid/long openings.",
      "If you lose 2 early duels in a row on the same angle, switch timing or off-angle.",
    ],
    getVal: (t) => {
      const tot = (t.opening_wins || 0) + (t.opening_losses || 0);
      return tot > 0 ? (t.opening_wins * 100) / tot : null;
    },
    fmt: (v) => `${v.toFixed(0)}% WR`,
    classify: (v) => v >= 55 ? "ok" : v < 40 ? "err" : "",
    color: "#38BDF8",
    invert: false,
    matchLabel: "Recent Opening Win%",
  },
  teamplay: {
    title: "Teamplay Pillar (0–100)",
    scale: "80+ strength · <40 leak",
    def: "Pairs round impact (KAST) with a penalty when too many of your deaths go untraded (over 60%).",
    formula: "clamp(KAST% × 1.05 − max(0, UntradedDeath% − 60) × 0.5, 0..100)",
    tips: [
      "Entry slightly closer to a refragger and call your exact contact spot before peeking.",
      "When holding a bomb site solo, delay with utility so rotates arrive before you fight.",
    ],
    getVal: (t) => t.kast_pct,
    fmt: (v) => `${v.toFixed(0)}% KAST`,
    classify: (v) => v >= 74 ? "ok" : v < 60 ? "err" : "",
    color: "#38BDF8",
    invert: false,
    matchLabel: "Recent KAST",
  },
};

function renderCoachMetricDetail() {
  const el = $("coach-metric-detail");
  const key = state.coachActiveMetric;
  const r = state.coachData?.report;
  if (!el) return;
  if (!key || !r || !COACH_METRIC_DOCS[key]) {
    el.classList.add("hidden");
    el.innerHTML = "";
    return;
  }
  const doc = COACH_METRIC_DOCS[key];
  const card = (r.cards || []).find((c) => c.id === key);
  const valMap = {
    score: r.local_score.toFixed(2),
    adr: r.adr.toFixed(1),
    kd: r.kd.toFixed(2),
    kast: `${r.kast_pct.toFixed(0)}%`,
    hs: `${r.hs_pct.toFixed(0)}%`,
    strafe: `${r.counter_strafe_pct.toFixed(0)}%`,
    ttd: r.avg_ttd_ms != null ? `${Math.round(r.avg_ttd_ms)}ms` : "—",
    preaim: r.avg_crosshair_err_deg != null ? `${r.avg_crosshair_err_deg.toFixed(1)}°` : "—",
  };
  const curVal = card ? `${card.score}/100` : (valMap[key] || "—");
  const tr = r.trends || [];
  let rightHtml = "";
  if (doc.noTrendNote) {
    rightHtml = `<div class="cmd-tips-label">Period Breakdown</div><div class="cmd-note">${esc(doc.noTrendNote(r))}</div>`;
  } else if (doc.getVal) {
    const recent = tr.slice(-10).reverse();
    const chips = recent.map((t) => {
      const v = doc.getVal(t);
      const cls = v != null && Number.isFinite(v) && doc.classify ? doc.classify(v) : "";
      const vTxt = v != null && Number.isFinite(v) ? doc.fmt(v) : "—";
      return `<div class="cmd-match-chip ${cls}" title="${esc(`${t.map} · ${fmtShortMatchDate(t.played_at_utc)} · ${t.won ? "W" : "L"} (${t.kills}/${t.deaths}/${t.assists})`)}">
        <div class="cmd-match-top"><span>${esc(t.map)}</span><span class="${t.won ? "coach-won" : "coach-lost"}">${t.won ? "W" : "L"}</span></div>
        <div class="cmd-match-val">${esc(vTxt)}</div>
      </div>`;
    }).join("");
    const sp = buildSparklinePlot(tr, doc.getVal, doc.fmt, doc.color || "#F59E0B", Boolean(doc.invert), doc.matchLabel || doc.title);
    rightHtml = `<div class="cmd-matches-head">
        <span class="cmd-tips-label">${esc(doc.matchLabel || "Recent Matches")}</span>
        <span class="meta-text">Last ${recent.length}</span>
      </div>
      ${sp.html}
      <div class="cmd-match-list">${chips}</div>`;
  }

  el.innerHTML = `
    <div class="cmd-head">
      <div class="cmd-title-group">
        <span class="cmd-title">${esc(doc.title)}</span>
        <span class="cmd-val">${esc(curVal)}</span>
        <span class="cmd-scale">${esc(doc.scale)}</span>
      </div>
      <button class="btn btn-sm" id="btn-close-metric-detail" type="button">Close</button>
    </div>
    <div class="cmd-body">
      <div>
        <div class="cmd-def">${esc(doc.def)}</div>
        ${doc.formula ? `<div class="cmd-formula">${esc(doc.formula)}</div>` : ""}
        <div class="cmd-tips-label">How to Improve</div>
        <ul class="cmd-tips">${doc.tips.map((tip) => `<li>${esc(tip)}</li>`).join("")}</ul>
      </div>
      <div>${rightHtml}</div>
    </div>`;
  el.classList.remove("hidden");
  $("btn-close-metric-detail")?.addEventListener("click", () => {
    state.coachActiveMetric = null;
    syncCoachActiveMetricClasses();
    hideSparkTooltip();
    renderCoachMetricDetail();
  });
}

function syncCoachActiveMetricClasses() {
  const active = state.coachActiveMetric;
  document.querySelectorAll("[data-metric]").forEach((el) => {
    el.classList.toggle("is-open", el.dataset.metric === active);
  });
}

/* Resolve the Coach date-range picker to unix-second bounds in local time (null = open end). */
function coachRangeBounds() {
  const preset = $("sel-coach-range").value;
  const now = new Date();
  const sod = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate());
  const secs = (d) => Math.floor(d.getTime() / 1000);
  const daysBack = (n) => { const d = sod(now); d.setDate(d.getDate() - (n - 1)); return d; };
  switch (preset) {
    case "today": return { from: secs(sod(now)), to: null };
    case "week": { const d = sod(now); d.setDate(d.getDate() - ((d.getDay() + 6) % 7)); return { from: secs(d), to: null }; }
    case "month": return { from: secs(new Date(now.getFullYear(), now.getMonth(), 1)), to: null };
    case "lastmonth": return {
      from: secs(new Date(now.getFullYear(), now.getMonth() - 1, 1)),
      to: secs(new Date(now.getFullYear(), now.getMonth(), 1)) - 1,
    };
    case "year": return { from: secs(new Date(now.getFullYear(), 0, 1)), to: null };
    case "custom": {
      const f = $("coach-from").value, t = $("coach-to").value;
      const parse = (v, end) => {
        if (!v) return null;
        const [y, m, d] = v.split("-").map(Number);
        return secs(end ? new Date(y, m - 1, d, 23, 59, 59) : new Date(y, m - 1, d));
      };
      return { from: parse(f, false), to: parse(t, true) };
    }
    default: {
      const m = /^(\d+)d$/.exec(preset);
      return m ? { from: secs(daysBack(parseInt(m[1], 10))), to: null } : { from: null, to: null };
    }
  }
}

function onCoachRangeChange() {
  const custom = $("sel-coach-range").value === "custom";
  $("coach-custom-range").classList.toggle("hidden", !custom);
  try {
    localStorage.setItem("coachRange", JSON.stringify({
      preset: $("sel-coach-range").value, from: $("coach-from").value, to: $("coach-to").value,
    }));
  } catch { /* storage unavailable */ }
  refreshCoach();
}

function restoreCoachRange() {
  try {
    const saved = JSON.parse(localStorage.getItem("coachRange") || "null");
    if (!saved) return;
    const sel = $("sel-coach-range");
    if ([...sel.options].some((o) => o.value === saved.preset)) sel.value = saved.preset;
    $("coach-from").value = saved.from || "";
    $("coach-to").value = saved.to || "";
    $("coach-custom-range").classList.toggle("hidden", sel.value !== "custom");
  } catch { /* ignore corrupt state */ }
}

async function refreshCoach() {
  const playerSel = $("sel-coach-player");
  const mapSel = $("sel-coach-map");
  const limSel = $("sel-coach-limit");
  const range = coachRangeBounds();
  try {
    const data = await ipc("coach.overview", {
      steamid64: playerSel.value || "",
      map: mapSel.value || "__all__",
      limit: parseInt(limSel.value || "25", 10),
      from: range.from,
      to: range.to,
    });
    state.coachData = data;
    renderCoach(data);
  } catch (e) {
    toast(`Coach error: ${e.message}`, 4500, "err");
  }
}

function renderCoach(data) {
  const playerSel = $("sel-coach-player");
  const mapSel = $("sel-coach-map");
  const players = data.players || [];
  playerSel.innerHTML = players.length
    ? players.map((p) => `<option value="${esc(p.steamid64)}">${esc(p.name)} (${p.matches})${p.is_local ? " ★" : ""}</option>`).join("")
    : `<option value="">No players</option>`;
  if (data.steamid64) playerSel.value = data.steamid64;

  const maps = data.available_maps || [];
  mapSel.innerHTML = `<option value="__all__">All maps</option>` +
    maps.map((m) => `<option value="${esc(m.map)}">${esc(m.label)} (${m.matches})</option>`).join("");
  mapSel.value = data.map_filter || "__all__";

  const r = data.report;
  if (!r || r.match_count === 0) {
    $("coach-empty").classList.remove("hidden");
    $("coach-body").classList.add("hidden");
    $("coach-meta").textContent = (data.from || data.to) ? "No matches in this date range" : "No parsed matches";
    return;
  }

  $("coach-empty").classList.add("hidden");
  $("coach-body").classList.remove("hidden");
  const fmtDay = (ts) => new Date(ts * 1000).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
  const span = data.first_played_at && data.last_played_at
    ? ` · ${fmtDay(data.first_played_at)}${fmtDay(data.first_played_at) === fmtDay(data.last_played_at) ? "" : ` – ${fmtDay(data.last_played_at)}`}`
    : "";
  const ofTotal = data.range_total > r.match_count ? ` of ${data.range_total}` : "";
  $("coach-meta").textContent = `${r.match_count}${ofTotal} match${r.match_count === 1 ? "" : "es"} · ${r.rounds_played} rounds${span}`;

  const kpis = [
    ["score", "Score", r.local_score.toFixed(2)],
    ["adr", "ADR", r.adr.toFixed(1)],
    ["kd", "K/D", r.kd.toFixed(2)],
    ["kast", "KAST", `${r.kast_pct.toFixed(0)}%`],
    ["hs", "HS%", `${r.hs_pct.toFixed(0)}%`],
    ["strafe", "Strafe", `${r.counter_strafe_pct.toFixed(0)}%`],
    ["ttd", "TTD", r.avg_ttd_ms != null ? `${Math.round(r.avg_ttd_ms)}ms` : "—"],
    ["preaim", "Pre-aim", r.avg_crosshair_err_deg != null ? `${r.avg_crosshair_err_deg.toFixed(1)}°` : "—"],
  ];
  $("coach-kpis").innerHTML = kpis.map(([key, lbl, val]) =>
    `<div class="coach-kpi${state.coachActiveMetric === key ? " is-open" : ""}" data-metric="${esc(key)}" title="Click for definition, tips & recent matches"><span class="coach-kpi-label">${esc(lbl)}</span><span class="coach-kpi-val">${esc(val)}</span></div>`).join("");

  $("coach-cards").innerHTML = (r.cards || []).map((c) => {
    const sevCls = c.score >= 80 ? "sev-ok" : c.score < 40 ? "sev-err" : "sev-mid";
    const openCls = state.coachActiveMetric === c.id ? " is-open" : "";
    const deltaHtml = c.delta == null || c.delta === 0 ? "" :
      `<span class="coach-delta ${c.delta > 0 ? "pos" : "neg"}">${c.delta > 0 ? "+" : ""}${c.delta}</span>`;
    const pIco = typeof csPillarIcon === "function" ? csPillarIcon(c.id) : "";
    return `<div class="coach-card ${sevCls}${openCls}" data-metric="${esc(c.id)}" title="Click for score formula, tips & recent matches">
      <div class="coach-card-top"><span class="coach-card-title">${pIco}<span>${esc(c.label)}</span></span><span class="coach-card-score">${c.score}${deltaHtml}</span></div>
      <div class="coach-card-pri">${esc(c.primary)}</div>
      <div class="coach-card-sub" title="${esc(c.detail)}">${esc(c.detail)}</div>
    </div>`;
  }).join("");
  _sparkStore.clear();
  hideSparkTooltip();
  renderCoachMetricDetail();

  const parsePctRatio = (metric, target) => {
    const m = /([\d.]+)/.exec(String(metric || ""));
    const t = /([\d.]+)/.exec(String(target || ""));
    if (!m || !t) return null;
    const mv = parseFloat(m[1]), tv = parseFloat(t[1]);
    if (!Number.isFinite(mv) || !Number.isFinite(tv) || tv <= 0 || mv <= 0) return null;
    const lowerBetter = /≤|<=/.test(String(target || ""));
    return Math.max(4, Math.min(100, (lowerBetter ? (tv / mv) : (mv / tv)) * 100));
  };
  const sevRank = (s) => s === "critical" ? 0 : s === "warn" ? 1 : 2;
  const sortedSpots = (r.weak_spots || []).slice().sort((a, b) => sevRank(a.severity) - sevRank(b.severity));
  $("coach-weak-spots").innerHTML = sortedSpots.map((ws) => {
    const ratio = parsePctRatio(ws.metric, ws.target);
    const barHtml = `<div class="coach-target-bar">${ratio != null ? `<span class="coach-target-fill ${esc(ws.severity)}" style="width:${ratio.toFixed(0)}%"></span>` : ""}</div>`;
    const shortDrillName = (n) => {
      const s = String(n || "").replace(/\s*\([^)]*\)\s*/g, "").split(/\s+[—–-]\s+/)[0].trim();
      return s || String(n || "");
    };
    const drills = (ws.drills || []).map((d, idx) => idx === 0
      ? `<a class="coach-drill-btn" href="#" data-open-url="${esc(d.url)}" title="${esc(d.name + " - " + d.focus + " | Console: " + d.console_cmd)}"><span class="drill-play" aria-hidden="true">▸</span><span class="drill-lbl">${esc(shortDrillName(d.name))}</span></a>`
      : `<a class="coach-drill-sub" href="#" data-open-url="${esc(d.url)}" title="${esc(d.name + " - " + d.focus + " | Console: " + d.console_cmd)}"><span class="drill-play" aria-hidden="true">▸</span><span class="drill-lbl">${esc(shortDrillName(d.name))}</span></a>`).join("");
    const tLow = String(ws.title || "").toLowerCase();
    const dIco = typeof csWeaponIcon === "function"
      ? (tLow.includes("flash") || tLow.includes("team flash") ? csWeaponIcon("flashbang")
        : tLow.includes("util") || tLow.includes("nade") || tLow.includes("grenade") ? csWeaponIcon("hegrenade")
        : tLow.includes("spray") ? csWeaponIcon("ak47")
        : tLow.includes("smoke") ? csWeaponIcon("smokegrenade")
        : tLow.includes("molly") || tLow.includes("molotov") ? csWeaponIcon("molotov")
        : tLow.includes("headshot") ? (typeof csTagIcon === "function" ? csTagIcon("HS") : "")
        : tLow.includes("moving") || tLow.includes("strafe") ? (typeof csPillarIcon === "function" ? csPillarIcon("movement") : "")
        : tLow.includes("untraded") || tLow.includes("trade") ? (typeof csPillarIcon === "function" ? csPillarIcon("teamplay") : "")
        : tLow.includes("opening") ? (typeof csPillarIcon === "function" ? csPillarIcon("opening") : "")
        : tLow.includes("pre-aim") || tLow.includes("crosshair") || tLow.includes("time-to-damage") || tLow.includes("ttd") ? (typeof csPillarIcon === "function" ? csPillarIcon("aim") : "")
        : "")
      : "";
    return `<div class="coach-spot ${esc(ws.severity)}">
      <div class="coach-spot-main">
        <div class="coach-spot-top">
          <span class="coach-spot-dot"></span>
          ${dIco ? `<span class="drill-ico">${dIco}</span>` : ""}
          <span class="coach-spot-title">${esc(ws.title)}</span>
          <span class="coach-spot-metric">${esc(ws.metric)} · ${esc(ws.target)}</span>
          ${barHtml}
        </div>
        <div class="coach-spot-advice">${esc(ws.advice)}</div>
      </div>
      <div class="coach-drills">${drills}</div>
    </div>`;
  }).join("");

  const tr = r.trends || [];
  const expanded = Boolean(state.coachTrendsExpanded);
  $("coach-body").classList.toggle("trends-expanded", expanded);
  const expBtn = $("btn-trends-expand");
  if (expBtn) expBtn.textContent = expanded ? "⤡ Collapse" : "⤢ Expand";

  const sparks = [
    ["ADR", r.adr.toFixed(1), (t) => t.adr, (v) => v.toFixed(1), "#e0922f", false],
    ["Counter-Strafe %", `${r.counter_strafe_pct.toFixed(0)}%`, (t) => t.counter_strafe_pct, (v) => `${v.toFixed(0)}%`, "#6ec884", false],
    ["HS %", `${r.hs_pct.toFixed(0)}%`, (t) => t.hs_pct, (v) => `${v.toFixed(0)}%`, "#6aa9e8", false],
    ["Pre-aim Error (°)", r.avg_crosshair_err_deg != null ? `${r.avg_crosshair_err_deg.toFixed(1)}°` : "—", (t) => t.crosshair_err_deg, (v) => `${v.toFixed(1)}°`, "#f09595", true],
  ];
  if (expanded) {
    sparks.push(
      ["Score (Rating)", r.local_score.toFixed(2), (t) => t.rating, (v) => v.toFixed(2), "#F59E0B", false],
      ["Time-to-Damage", r.avg_ttd_ms != null ? `${Math.round(r.avg_ttd_ms)}ms` : "—", (t) => t.ttd_ms, (v) => `${Math.round(v)}ms`, "#c084fc", true],
    );
  }
  $("coach-trends").innerHTML = sparks.map(([lbl, val, getter, fmtFn, col, inv]) => {
    const sp = buildSparklinePlot(tr, getter, fmtFn, col, inv, lbl);
    const mm = sp.min != null
      ? `<span class="spark-minmax">min ${esc(fmtFn(sp.min))} · avg ${esc(fmtFn(sp.avg))} · max ${esc(fmtFn(sp.max))}</span>`
      : "";
    return `<div class="spark-card"><div class="spark-top"><span class="spark-label">${esc(lbl)}</span><span class="spark-stats">${mm}<span class="spark-val">${esc(val)}</span></span></div>${sp.html}</div>`;
  }).join("");

  const pitchHint = r.avg_crosshair_pitch_deg == null ? "" :
    r.avg_crosshair_pitch_deg < -1.5 ? ` · aim low (${r.avg_crosshair_pitch_deg.toFixed(1)}°)` :
      r.avg_crosshair_pitch_deg > 1.5 ? ` · aim high (+${r.avg_crosshair_pitch_deg.toFixed(1)}°)` : " · head level";

  $("coach-breakdowns").innerHTML = `
    <div>
      <div class="spark-top"><span class="spark-label">Hit Regions (Burst ${r.burst_acc_pct.toFixed(0)}% · Spray ${r.spray_acc_pct.toFixed(0)}%)</span><span class="spark-val">${esc(pitchHint.replace(/^ · /, ""))}</span></div>
      <div class="coach-hit-bar">
        <span class="hit-head" style="width:${r.hit_head_pct}%" title="Head ${r.hit_head_pct}%"></span>
        <span class="hit-chest" style="width:${r.hit_chest_pct}%" title="Chest ${r.hit_chest_pct}%"></span>
        <span class="hit-stomach" style="width:${r.hit_stomach_pct}%" title="Stomach ${r.hit_stomach_pct}%"></span>
        <span class="hit-limb" style="width:${r.hit_limb_pct}%" title="Limbs ${r.hit_limb_pct}%"></span>
      </div>
      <div class="coach-hit-legend">
        <span>Head ${r.hit_head_pct.toFixed(0)}%</span>
        <span>Chest ${r.hit_chest_pct.toFixed(0)}%</span>
        <span>Stomach ${r.hit_stomach_pct.toFixed(0)}%</span>
        <span>Limbs ${r.hit_limb_pct.toFixed(0)}%</span>
      </div>
    </div>
    <div class="coach-ranges">
      ${(r.ranges || []).map((rg) => `<div class="range-box"><span class="spark-label">${esc(rg.band)}</span><strong>${rg.kd.toFixed(2)} K/D</strong><span class="meta-text">${rg.kills}K / ${rg.deaths}D · ${rg.damage} dmg</span></div>`).join("")}
    </div>`;

  renderCoachDetailTable();
}

function sortCoachRows(rows, col, dir) {
  if (!col) return rows;
  const mult = dir === "asc" ? 1 : -1;
  return rows.slice().sort((a, b) => {
    const va = a[col], vb = b[col];
    if (typeof va === "string" || typeof vb === "string") return String(va || "").localeCompare(String(vb || "")) * mult;
    return ((Number(va ?? -Infinity)) - (Number(vb ?? -Infinity))) * mult;
  });
}

function coachSortHeader(cols) {
  const sort = state.coachSort || { tab: "", col: "", dir: "desc" };
  return `<tr>${cols.map(([key, label, num]) => {
    if (!key) return `<th${num ? ` class="num"` : ""}>${esc(label)}</th>`;
    const active = sort.tab === state.coachSubtab && sort.col === key;
    const ind = active ? (sort.dir === "asc" ? " ▴" : " ▾") : "";
    return `<th class="sortable${num ? " num" : ""}${active ? " sort-on" : ""}" data-coach-sort="${esc(key)}">${esc(label)}<span class="sort-ind">${ind}</span></th>`;
  }).join("")}</tr>`;
}

function inlineBarStyle(val, max, color = "rgba(245, 158, 11, 0.14)") {
  const pct = max > 0 ? Math.max(0, Math.min(100, (val / max) * 100)) : 0;
  return `style="background:linear-gradient(90deg, ${color} ${pct.toFixed(1)}%, transparent ${pct.toFixed(1)}%)"`;
}

function renderCoachDetailTable() {
  const r = state.coachData?.report;
  const head = $("coach-detail-head");
  const body = $("coach-detail-body");
  const tblWrap = $("coach-table-wrap");
  const sprayWrap = $("coach-spray-wrap");
  const extraWrap = $("coach-extra-wrap");
  if (!r) {
    head.innerHTML = ""; body.innerHTML = "";
    if (sprayWrap) sprayWrap.innerHTML = "";
    if (extraWrap) extraWrap.innerHTML = "";
    return;
  }

  const isSpray = state.coachSubtab === "spray";
  const isExtra = ["sides", "trades", "discipline", "utility", "benchmarks", "heatmaps"].includes(state.coachSubtab);
  if (tblWrap) tblWrap.classList.toggle("hidden", isSpray || isExtra);
  if (sprayWrap) sprayWrap.classList.toggle("hidden", !isSpray);
  if (extraWrap) extraWrap.classList.toggle("hidden", !isExtra);
  if (isSpray) {
    renderCoachSpray();
    return;
  }
  if (isExtra && typeof renderCoachExtraTab === "function") {
    renderCoachExtraTab(state.coachSubtab, r, extraWrap);
    return;
  }

  const sort = state.coachSort && state.coachSort.tab === state.coachSubtab ? state.coachSort : { col: "", dir: "desc" };

  if (state.coachSubtab === "maps") {
    head.innerHTML = coachSortHeader([
      ["map_display", "Map", false], ["matches", "Matches", true], ["win_pct", "Win%", true],
      ["rating", "Score", true], ["adr", "ADR", true], ["kast_pct", "KAST", true],
      ["opening_wr", "Opening", true], ["", "Workshop", false],
    ]);
    const list = sortCoachRows(r.maps || [], sort.col, sort.dir);
    body.innerHTML = list.map((m) => `<tr>
      <td><strong>${esc(m.map_display)}</strong></td>
      <td class="mono num">${m.matches}</td>
      <td class="mono num cell-bar" ${inlineBarStyle(m.win_pct, 100, "rgba(16, 185, 129, 0.13)")}>${m.win_pct.toFixed(0)}%</td>
      <td class="mono num">${m.rating.toFixed(2)}</td>
      <td class="mono num">${m.adr.toFixed(1)}</td>
      <td class="mono num">${m.kast_pct.toFixed(0)}%</td>
      <td class="mono num">${m.opening_wr.toFixed(0)}%</td>
      <td><a class="ext-link" href="#" data-open-url="${esc(m.workshop_url)}">Lineups ↗</a></td>
    </tr>`).join("");
    return;
  }

  if (state.coachSubtab === "matches") {
    head.innerHTML = coachSortHeader([
      ["map", "Map", false], ["won", "Result", false], ["kills", "K/D/A", true],
      ["rating", "Score", true], ["adr", "ADR", true], ["kast_pct", "KAST", true],
      ["hs_pct", "HS%", true], ["counter_strafe_pct", "Strafe%", true],
      ["ttd_ms", "TTD", true], ["crosshair_err_deg", "Pre-aim", true],
    ]);
    const base = (r.trends || []).slice().reverse();
    const list = sortCoachRows(base, sort.col, sort.dir);
    body.innerHTML = list.map((t) => `<tr>
      <td><strong>${esc(t.map)}</strong></td>
      <td class="${t.won ? "coach-won" : "coach-lost"}">${t.won ? "W" : "L"}</td>
      <td class="mono num">${t.kills}/${t.deaths}/${t.assists}</td>
      <td class="mono num">${t.rating.toFixed(2)}</td>
      <td class="mono num">${t.adr.toFixed(1)}</td>
      <td class="mono num">${t.kast_pct.toFixed(0)}%</td>
      <td class="mono num cell-bar" ${inlineBarStyle(t.hs_pct, 100, "rgba(56, 189, 248, 0.13)")}>${t.hs_pct.toFixed(0)}%</td>
      <td class="mono num">${t.counter_strafe_pct.toFixed(0)}%</td>
      <td class="mono num">${t.ttd_ms != null ? `${Math.round(t.ttd_ms)}ms` : "—"}</td>
      <td class="mono num">${t.crosshair_err_deg != null ? `${t.crosshair_err_deg.toFixed(1)}°` : "—"}</td>
    </tr>`).join("");
    return;
  }

  head.innerHTML = coachSortHeader([
    ["weapon", "Weapon", false], ["kills", "Kills", true], ["shots", "Shots", true],
    ["accuracy_pct", "Acc%", true], ["hs_pct", "HS%", true], ["spray_acc_pct", "Spray%", true],
    ["counter_strafe_pct", "Strafe%", true],
  ]);
  const weapons = sortCoachRows(r.weapons || [], sort.col, sort.dir);
  const maxKills = Math.max(1, ...weapons.map((w) => w.kills || 0));
  body.innerHTML = weapons.map((w) => {
    const hasSpray = Array.isArray(w.spray_pattern) && w.spray_pattern.length > 0;
    const wIco = typeof csWeaponIcon === "function" ? csWeaponIcon(w.weapon) : "";
    const wName = typeof csWeaponName === "function" ? csWeaponName(w.weapon) : w.weapon;
    return `<tr${hasSpray ? ` class="spray-wpn-row" data-jump-spray="${esc(w.weapon)}" title="Click to inspect ${esc(wName)} spray pattern"` : ""}>
    <td><span class="wpn-chip mono">${wIco}<strong>${esc(wName)}</strong></span></td>
    <td class="mono num cell-bar" ${inlineBarStyle(w.kills, maxKills, "rgba(245, 158, 11, 0.16)")}>${w.kills}</td>
    <td class="mono num">${w.shots}</td>
    <td class="mono num cell-bar" ${inlineBarStyle(w.accuracy_pct, 100, "rgba(16, 185, 129, 0.13)")}>${w.accuracy_pct.toFixed(1)}%</td>
    <td class="mono num cell-bar" ${inlineBarStyle(w.hs_pct, 100, "rgba(56, 189, 248, 0.13)")}>${w.hs_pct.toFixed(0)}%</td>
    <td class="mono num">${w.spray_acc_pct.toFixed(1)}%</td>
    <td class="mono num">${w.counter_strafe_pct.toFixed(0)}%</td>
  </tr>`;
  }).join("");
  body.querySelectorAll("[data-jump-spray]").forEach((trEl) => {
    trEl.addEventListener("click", () => {
      state.coachSprayWeapon = trEl.dataset.jumpSpray;
      state.coachSubtab = "spray";
      document.querySelectorAll(".coach-subtab").forEach((el) => el.classList.toggle("active", el.dataset.subtab === "spray"));
      renderCoachDetailTable();
    });
  });
}


