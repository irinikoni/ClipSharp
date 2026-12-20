/* ==================== COACH EXTENDED SUB-TABS ==================== */
/* Sides & Econ | Trades & Clutch | Utility | Benchmarks | Heatmaps */

const COACH_BENCHMARKS = [
  { key: "adr", label: "ADR", unit: "", higherBetter: true, tiers: [62, 74, 84, 96], get: (r) => r.adr },
  { key: "kast", label: "KAST %", unit: "%", higherBetter: true, tiers: [62, 68, 73, 78], get: (r) => r.kast_pct },
  { key: "hs", label: "Headshot %", unit: "%", higherBetter: true, tiers: [34, 42, 49, 56], get: (r) => r.hs_pct },
  { key: "strafe", label: "Counter-Strafe %", unit: "%", higherBetter: true, tiers: [62, 72, 80, 88], get: (r) => r.counter_strafe_pct },
  { key: "spray", label: "Spray Acc %", unit: "%", higherBetter: true, tiers: [16, 22, 28, 34], get: (r) => r.spray_acc_pct },
  { key: "ttd", label: "Time-to-Damage", unit: "ms", higherBetter: false, tiers: [650, 560, 480, 410], get: (r) => r.avg_ttd_ms },
  { key: "preaim", label: "Pre-aim Error", unit: "°", higherBetter: false, tiers: [13, 10, 7.5, 5.5], get: (r) => r.avg_crosshair_err_deg },
  { key: "util", label: "Utility Dmg / Match", unit: "", higherBetter: true, tiers: [28, 48, 70, 95], get: (r) => r.util_dmg_per_match },
];
const BENCH_LABELS = ["Silver / Nova", "MG / DMG", "LE / FACEIT 6", "FACEIT 10+"];

function renderCoachExtraTab(tab, r, wrap) {
  if (!wrap || !r) return;
  if (tab === "sides") return renderCoachSidesAndEcon(r, wrap);
  if (tab === "trades") return renderCoachTradesAndClutch(r, wrap);
  if (tab === "discipline") return renderCoachDiscipline(r, wrap);
  if (tab === "utility") return renderCoachUtility(r, wrap);
  if (tab === "benchmarks") return renderCoachBenchmarks(r, wrap);
  if (tab === "heatmaps") return renderCoachHeatmaps(r, wrap);
}

function renderCoachSidesAndEcon(r, wrap) {
  const ct = r.side_ct;
  const t = r.side_t;
  const econ = r.econ || [];
  const ecoDelta = r.eco_adjusted_rating != null ? (r.eco_adjusted_rating - r.local_score) : null;

  const sideRow = (s) => {
    if (!s) return `<tr><td colspan="8" class="meta-text">Rescan demos to populate CT/T side splits.</td></tr>`;
    const cls = s.side === "CT" ? "side-ct" : "side-t";
    return `<tr>
      <td><span class="side-tag ${cls}">${esc(s.side)}</span></td>
      <td class="mono num">${s.rounds}</td>
      <td class="mono num cell-bar" ${inlineBarStyle(s.win_pct, 100, s.side === "CT" ? "rgba(56,189,248,0.16)" : "rgba(245,158,11,0.16)")}>${s.win_pct.toFixed(0)}%</td>
      <td class="mono num">${s.kills}/${s.deaths}</td>
      <td class="mono num">${s.kd.toFixed(2)}</td>
      <td class="mono num">${s.adr.toFixed(1)}</td>
      <td class="mono num">${s.kast_pct.toFixed(0)}%</td>
      <td class="mono num">${s.opening_wr.toFixed(0)}%</td>
    </tr>`;
  };

  const maxEconK = Math.max(1, ...econ.map((e) => e.kills || 0));
  const econRows = econ.map((e) => `<tr>
    <td><strong>${esc(e.band)}</strong></td>
    <td class="mono num cell-bar" ${inlineBarStyle(e.kills, maxEconK, "rgba(245,158,11,0.15)")}>${e.kills}</td>
    <td class="mono num">${e.deaths}</td>
    <td class="mono num">${e.kd.toFixed(2)}</td>
    <td class="mono num">${e.damage}</td>
  </tr>`).join("");

  const hasData = Boolean(ct || t || econ.some((e) => e.kills || e.deaths || e.damage));
  let sideTip = "";
  if (ct && t && ct.rounds >= 10 && t.rounds >= 10) {
    const gap = ct.adr - t.adr;
    if (gap <= -12) sideTip = `CT side trails T by ${Math.abs(gap).toFixed(1)} ADR. Anchor from safer fall-back angles and spend utility earlier to delay executes.`;
    else if (gap >= 12) sideTip = `T side trails CT by ${gap.toFixed(1)} ADR. Pair entry peeks with teammate flashes instead of dry-swinging anchors.`;
    else sideTip = `CT and T sides are balanced (${Math.abs(gap).toFixed(1)} ADR gap). Focus on converting Force and Full-Buy duels.`;
  }
  wrap.innerHTML = `
    <div class="coach-extra-grid">
      <div class="ce-pane">
        <div class="ce-head"><span class="section-title">CT vs T Split</span></div>
        <table class="hl-table">
          <thead><tr><th>Side</th><th class="num">Rds</th><th class="num">Win%</th><th class="num">K/D</th><th class="num">Ratio</th><th class="num">ADR</th><th class="num">KAST</th><th class="num">Open%</th></tr></thead>
          <tbody>${sideRow(ct)}${sideRow(t)}</tbody>
        </table>
      </div>
      <div class="ce-pane">
        <div class="ce-head">
          <span class="section-title">Economy Duels</span>
          ${r.eco_adjusted_rating != null ? `<span class="meta-text mono">Eco-adj: <strong class="ce-hi">${r.eco_adjusted_rating.toFixed(2)}</strong> (${ecoDelta >= 0 ? "+" : ""}${ecoDelta.toFixed(2)})</span>` : ""}
        </div>
        <table class="hl-table">
          <thead><tr><th>Opponent Gear</th><th class="num">Kills</th><th class="num">Deaths</th><th class="num">K/D</th><th class="num">Damage</th></tr></thead>
          <tbody>${econRows || `<tr><td colspan="5" class="meta-text">No economy data yet.</td></tr>`}</tbody>
        </table>
        ${!hasData ? `<div class="meta-text mt8">Rescan demos in <strong>Demos</strong> to fill side and economy breakdowns for older cached matches.</div>` : ""}
      </div>
    </div>
    ${sideTip ? `<div class="ce-action-note"><strong>Action:</strong> ${esc(sideTip)}</div>` : ""}`;
}

function renderCoachTradesAndClutch(r, wrap) {
  const td = r.trade_detail || {};
  const pos = r.positioning || {};
  const tiers = r.clutch_tiers || [];

  const tradeStats = [
    ["Trade Kills (You → Mate)", td.trade_kills ?? 0, td.avg_trade_ms != null ? `${Math.round(td.avg_trade_ms)}ms avg` : "—"],
    ["Your Deaths Traded", `${td.deaths_traded ?? 0} / ${td.total_deaths ?? 0}`, `${(td.death_traded_pct ?? r.trade_pct ?? 0).toFixed(0)}% traded`],
    ["Avg Mate Distance on Death", pos.avg_mate_dist_m != null ? `${pos.avg_mate_dist_m.toFixed(1)}m` : "—", "Lower = easier trade"],
    ["Crossfire Deaths (2+ enemies)", `${pos.crossfire_deaths ?? 0}`, `${(pos.crossfire_pct ?? 0).toFixed(0)}% of deaths`],
  ];

  const clutchRows = tiers.map((c) => `<tr>
    <td><strong>${esc(c.tier)}</strong></td>
    <td class="mono num">${c.attempts}</td>
    <td class="mono num">${c.wins}</td>
    <td class="mono num cell-bar" ${inlineBarStyle(c.win_pct, 100, "rgba(16,185,129,0.16)")}>${c.win_pct.toFixed(0)}%</td>
  </tr>`).join("");
  const mateDist = pos.avg_mate_dist_m;
  const tradeTip = mateDist != null && mateDist > 12
    ? `Average nearest teammate on death is ${mateDist.toFixed(1)}m away. Play closer so teammates can refrag you.`
    : (pos.crossfire_pct ?? 0) >= 28
      ? `${(pos.crossfire_pct ?? 0).toFixed(0)}% of deaths are crossfires (2+ enemies). Isolate 1v1 angles with off-angles or smoke off one lane.`
      : (td.death_traded_pct ?? 0) < 20 && (td.total_deaths ?? 0) >= 10
        ? `Only ${(td.death_traded_pct ?? 0).toFixed(0)}% of your deaths are traded. Call your contact before swinging.`
        : "Solid trade spacing. Keep swinging together on entries and retakes.";

  wrap.innerHTML = `
    <div class="coach-extra-grid">
      <div class="ce-pane">
        <div class="ce-head"><span class="section-title">Trades &amp; Positioning</span></div>
        <div class="ce-kv-grid">
          ${tradeStats.map(([lbl, val, sub]) => `<div class="ce-kv"><span class="ce-k">${esc(lbl)}</span><span class="ce-v mono">${esc(val)}</span><span class="meta-text">${esc(sub)}</span></div>`).join("")}
        </div>
      </div>
      <div class="ce-pane">
        <div class="ce-head"><span class="section-title">Clutch Breakdown</span><span class="meta-text mono">Overall ${r.clutch_wr.toFixed(0)}% WR</span></div>
        <table class="hl-table">
          <thead><tr><th>Situation</th><th class="num">Attempts</th><th class="num">Wins</th><th class="num">Win%</th></tr></thead>
          <tbody>${clutchRows || `<tr><td colspan="4" class="meta-text">No clutches tracked yet.</td></tr>`}</tbody>
        </table>
      </div>
    </div>
    <div class="ce-action-note"><strong>Action:</strong> ${esc(tradeTip)}</div>`;
}

function renderCoachDiscipline(r, wrap) {
  const d = r.discipline || {};
  const score = d.score ?? 0;
  const sCls = score >= 80 ? "st-ok" : score < 50 ? "st-err" : "st-miss";
  const cards = [
    ["Greedy Re-peeks", d.greedy_repeeks ?? 0, `${(d.greedy_repeeks_per_100k ?? 0).toFixed(1)} per 100 kills`],
    ["2v1 Swung After Kill", d.swung_after_kill ?? 0, "Multi-enemy swing / no shot back"],
    ["Bad Reload Deaths", d.bad_reload_deaths ?? 0, `${(d.bad_reload_pct_of_deaths ?? 0).toFixed(1)}% of deaths (≥10 left)`],
    ["Caught w/ Util / Knife", `${d.caught_util_deaths ?? 0} / ${d.caught_knife_deaths ?? 0}`, `${(d.caught_pct_of_deaths ?? 0).toFixed(1)}% of deaths · ${d.caught_c4_deaths ?? 0} C4`],
    ["Early Crouch %", `${(d.early_crouch_pct ?? 0).toFixed(0)}%`, "Bullets 1–2 crouched (rifles)"],
    ["Bullet-1 Hit, Lost", d.b1_hit_lost ?? 0, "Landed first hit but lost duel"],
    ["Man-Up Throw Deaths", d.man_up_deaths ?? 0, `${(d.man_up_pct_of_deaths ?? 0).toFixed(1)}% of deaths (advantage)`],
    ["Post-Plant T / Saves", `${d.post_plant_t_deaths ?? 0} / ${d.saves ?? 0}`, "T post-plant / saved rifles"],
    ["Self-Flashes", d.self_flashes ?? 0, `${d.self_blind_deaths ?? 0} died self-blinded`],
  ];

  const fat = d.fatigue || [];
  const fatRows = fat.map((f) => `<tr>
    <td><strong>${esc(f.game_num)}</strong></td>
    <td class="mono num">${f.matches}</td>
    <td class="mono num">${f.avg_rating.toFixed(2)}</td>
    <td class="mono num cell-bar" ${inlineBarStyle(f.avg_adr, 110, "rgba(245,158,11,0.16)")}>${f.avg_adr.toFixed(1)}</td>
  </tr>`).join("");

  const h1Adr = d.h1_adr ?? 0, h2Adr = d.h2_adr ?? 0;
  const hDelta = h2Adr - h1Adr;
  const sideAdjTxt = d.side_adj_h2_delta != null
    ? ` · Side-adj: ${d.side_adj_h2_delta >= 0 ? "+" : ""}${d.side_adj_h2_delta.toFixed(1)}`
    : "";

  const leaks = [
    ["bad reload", d.bad_reload_pct_of_deaths ?? 0, "Only reload behind hard cover or under 10 bullets."],
    ["caught out", d.caught_pct_of_deaths ?? 0, "Clear angles before pulling out nades, knife, or C4."],
    ["greedy re-peek", d.greedy_repeeks_per_100k ?? 0, "Fall back right after kill 1 instead of challenging the same angle."],
    ["man-up throw", d.man_up_pct_of_deaths ?? 0, "Hold crossfires when up a player; let enemies walk into you."],
  ].sort((a, b) => b[1] - a[1]);
  const topLeak = leaks[0] && leaks[0][1] > 0 ? `Biggest leak: ${leaks[0][0]} (${leaks[0][1].toFixed(1)}%). ${leaks[0][2]}` : "Clean discipline so far. Keep resetting after picks.";

  wrap.innerHTML = `
    <div class="coach-extra-grid">
      <div class="ce-pane">
        <div class="ce-head">
          <span class="section-title">Fight &amp; Round Discipline</span>
          <span class="meta-text mono">Score: <strong class="${sCls}">${score}/100</strong></span>
        </div>
        <div class="ce-util-grid" style="grid-template-columns:repeat(3,minmax(0,1fr));">
          ${cards.map(([lbl, val, sub]) => `<div class="ce-kv"><span class="ce-k">${esc(lbl)}</span><span class="ce-v mono">${esc(val)}</span><span class="meta-text">${esc(sub)}</span></div>`).join("")}
        </div>
      </div>
      <div class="ce-pane">
        <div class="ce-head">
          <span class="section-title">Halves &amp; Session Fatigue</span>
          <span class="meta-text mono">H1→H2 ADR: ${hDelta >= 0 ? "+" : ""}${hDelta.toFixed(1)}${sideAdjTxt}</span>
        </div>
        <div class="ce-kv-grid" style="margin-bottom:10px;">
          <div class="ce-kv"><span class="ce-k">Half 1 (R1–12)</span><span class="ce-v mono">${h1Adr.toFixed(1)} ADR</span><span class="meta-text">${(d.h1_kd ?? 0).toFixed(2)} K/D</span></div>
          <div class="ce-kv"><span class="ce-k">Half 2 (R13–24)</span><span class="ce-v mono">${h2Adr.toFixed(1)} ADR</span><span class="meta-text">${(d.h2_kd ?? 0).toFixed(2)} K/D</span></div>
        </div>
        <table class="hl-table">
          <thead><tr><th>Session Game</th><th class="num">Matches</th><th class="num">Avg Score</th><th class="num">Avg ADR</th></tr></thead>
          <tbody>${fatRows || `<tr><td colspan="4" class="meta-text">No session history yet.</td></tr>`}</tbody>
        </table>
      </div>
    </div>
    <div class="ce-action-note"><strong>Action:</strong> ${esc(topLeak)}</div>`;
}

function renderCoachUtility(r, wrap) {
  const u = r.utility || {};
  const flashIco = typeof csWeaponIcon === "function" ? csWeaponIcon("flashbang") : "";
  const heIco = typeof csWeaponIcon === "function" ? csWeaponIcon("hegrenade") : "";
  const smkIco = typeof csWeaponIcon === "function" ? csWeaponIcon("smokegrenade") : "";
  const molIco = typeof csWeaponIcon === "function" ? csWeaponIcon("molotov") : "";

  const cards = [
    [flashIco, "Flashes Thrown", u.flashes_thrown ?? 0, `${(u.enemies_per_flash ?? 0).toFixed(2)} enemies / flash`],
    [flashIco, "Enemies Blinded", u.enemies_flashed ?? 0, `${(u.enemy_flash_s ?? 0).toFixed(1)}s total · ${u.flash_assists ?? 0} assists`],
    [flashIco, "Team Flashes", u.team_flashes ?? 0, `${(u.team_flash_s ?? 0).toFixed(1)}s total friendly blind`],
    [smkIco, "Smokes Thrown", u.smokes_thrown ?? 0, `${((u.smokes_thrown ?? 0) / Math.max(1, r.match_count)).toFixed(1)} / match`],
    [heIco, "HE Grenades", u.hes_thrown ?? 0, `${u.he_damage ?? 0} dmg total`],
    [molIco, "Molotov / Incendiary", u.molotovs_thrown ?? 0, `${u.fire_damage ?? 0} dmg total`],
    [heIco, "Unused on Death", u.unused_util_count ?? 0, `$${(u.unused_util_value ?? 0).toLocaleString()} lost`],
    [heIco, "Util Dmg / Match", r.util_dmg_per_match.toFixed(1), `${r.unused_util_per_death.toFixed(2)} nades left / death`],
  ];

  const utilTip = (u.team_flash_s ?? 0) >= Math.max(4, (u.enemy_flash_s ?? 0) * 0.6)
    ? `Team blind time (${(u.team_flash_s ?? 0).toFixed(1)}s) is almost matching enemy blind time. Throw high pop-flashes behind teammates.`
    : (u.unused_util_value ?? 0) >= 800 && r.unused_util_per_death >= 1.2
      ? `$${(u.unused_util_value ?? 0).toLocaleString()} in unused utility lost on death. Spend early HEs/mollies on defaults before taking dry duels.`
      : (u.enemies_per_flash ?? 0) < 0.7 && (u.flashes_thrown ?? 0) >= 5
        ? `Only ${(u.enemies_per_flash ?? 0).toFixed(2)} enemies blinded per flash. Learn one pop-flash per site entry.`
        : "Good utility discipline. Keep trading info smokes and pop-flashes for teammates.";
  wrap.innerHTML = `
    <div class="ce-head"><span class="section-title">Utility Efficiency</span></div>
    <div class="ce-util-grid">
      ${cards.map(([ico, lbl, val, sub]) => `<div class="ce-kv">
        <span class="ce-k">${ico}<span>${esc(lbl)}</span></span>
        <span class="ce-v mono">${esc(val)}</span>
        <span class="meta-text">${esc(sub)}</span>
      </div>`).join("")}
    </div>
    <div class="ce-action-note"><strong>Action:</strong> ${esc(utilTip)}</div>`;
}

function renderCoachBenchmarks(r, wrap) {
  const rows = COACH_BENCHMARKS.map((b) => {
    const val = b.get(r);
    if (val == null || !Number.isFinite(val)) {
      return `<tr><td><strong>${esc(b.label)}</strong></td><td class="mono num">—</td><td colspan="4" class="meta-text">Insufficient data</td></tr>`;
    }
    let tierIdx = 0;
    for (let i = 0; i < b.tiers.length; i++) {
      if (b.higherBetter ? val >= b.tiers[i] : val <= b.tiers[i]) tierIdx = i + 1;
    }
    const min = b.tiers[0], max = b.tiers[3];
    const pct = b.higherBetter
      ? Math.max(2, Math.min(98, ((val - min) / (max - min)) * 100))
      : Math.max(2, Math.min(98, ((min - val) / (min - max)) * 100));
    const badge = tierIdx >= 4 ? "FACEIT 10+" : tierIdx === 0 ? "Below Nova" : BENCH_LABELS[tierIdx - 1];
    const bCls = tierIdx >= 3 ? "st-ok" : tierIdx <= 1 ? "st-err" : "meta-text";
    return `<tr>
      <td><strong>${esc(b.label)}</strong></td>
      <td class="mono num"><strong>${val.toFixed(b.unit === "ms" ? 0 : b.unit === "°" ? 1 : 0)}${esc(b.unit)}</strong></td>
      <td class="bench-bar-cell">
        <div class="bench-track">
          <span class="bench-tick" style="left:25%"></span>
          <span class="bench-tick" style="left:50%"></span>
          <span class="bench-tick" style="left:75%"></span>
          <span class="bench-marker" style="left:${pct.toFixed(1)}%"></span>
        </div>
      </td>
      <td class="mono num ${bCls}">${esc(badge)}</td>
    </tr>`;
  }).join("");

  const scored = COACH_BENCHMARKS.map((b) => {
    const val = b.get(r);
    if (val == null || !Number.isFinite(val)) return null;
    const min = b.tiers[0], max = b.tiers[3];
    const pct = b.higherBetter ? ((val - min) / (max - min)) * 100 : ((min - val) / (min - max)) * 100;
    return { label: b.label, pct, val, unit: b.unit, target: b.tiers[2] };
  }).filter(Boolean).sort((a, b) => a.pct - b.pct);
  const weakBench = scored[0];
  const benchTip = weakBench
    ? `Lowest benchmark: ${weakBench.label} (${weakBench.val.toFixed(weakBench.unit === "ms" ? 0 : weakBench.unit === "°" ? 1 : 0)}${weakBench.unit} vs LE/FACEIT 6 target ${weakBench.target}${weakBench.unit}). Focus drills on that metric first.`
    : "Scan more matches to compare against rank benchmarks.";

  wrap.innerHTML = `
    <div class="ce-head">
      <span class="section-title">Rank Benchmarks</span>
      <span class="meta-text mono">${BENCH_LABELS.join(" · ")}</span>
    </div>
    <table class="hl-table">
      <thead><tr><th>Metric</th><th class="num">You</th><th>Tier Scale (Low → Pro)</th><th class="num">Bracket</th></tr></thead>
      <tbody>${rows}</tbody>
    </table>
    <div class="ce-action-note"><strong>Action:</strong> ${esc(benchTip)}</div>`;
}

function renderCoachHeatmaps(r, wrap) {
  const allPts = r.heatmap_points || [];
  const maps = [...new Set(allPts.map((p) => p.map))];
  if (!maps.length) {
    wrap.innerHTML = `<div class="meta-text" style="padding:12px 0;">No map coordinates recorded yet. Rescan demos in <strong>Demos</strong> to capture kill, death, flash, and smoke positions.</div>`;
    return;
  }
  const selMap = maps.includes(state.coachHeatMap) ? state.coachHeatMap : maps[0];
  state.coachHeatMap = selMap;
  const sideFilter = state.coachHeatSide || "all";
  const pts = allPts.filter((p) => p.map === selMap && (sideFilter === "all" || String(p.s) === sideFilter));

  let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
  for (const p of allPts.filter((q) => q.map === selMap)) {
    if (p.x < minX) minX = p.x; if (p.x > maxX) maxX = p.x;
    if (p.y < minY) minY = p.y; if (p.y > maxY) maxY = p.y;
  }
  const padX = Math.max(200, (maxX - minX) * 0.08);
  const padY = Math.max(200, (maxY - minY) * 0.08);
  minX -= padX; maxX += padX; minY -= padY; maxY += padY;
  const spanX = Math.max(1, maxX - minX), spanY = Math.max(1, maxY - minY);

  const circles = pts.map((p) => {
    const cx = (((p.x - minX) / spanX) * 400).toFixed(1);
    const cy = (400 - ((p.y - minY) / spanY) * 400).toFixed(1);
    const col = p.k === "k" ? "#10B981" : p.k === "d" ? "#EF4444" : p.k === "f" ? "#F59E0B" : "#38BDF8";
    const lbl = p.k === "k" ? "Kill" : p.k === "d" ? "Death" : p.k === "f" ? "Flash" : "Smoke";
    return `<circle cx="${cx}" cy="${cy}" r="${p.k === "k" || p.k === "d" ? 4.2 : 3.2}" fill="${col}" fill-opacity="0.78"><title>${lbl} (${p.s === 3 ? "CT" : "T"})</title></circle>`;
  }).join("");

  const pills = maps.map((m) => `<button class="spray-pill${m === selMap ? " active" : ""}" data-heat-map="${esc(m)}">${esc(m.replace(/^de_/, ""))}</button>`).join("");
  const sides = [["all", "All"], ["3", "CT"], ["2", "T"]].map(([id, lbl]) =>
    `<button class="spray-pill${sideFilter === id ? " active" : ""}" data-heat-side="${id}">${lbl}</button>`).join("");

  wrap.innerHTML = `
    <div class="spray-toolbar">
      <div class="spray-weapon-pills">${pills}</div>
      <div class="bar-group">
        <div class="spray-weapon-pills">${sides}</div>
        <span class="spray-legend">
          <span><i class="spray-leg-dot" style="background:#10B981"></i>Kill</span>
          <span><i class="spray-leg-dot" style="background:#EF4444"></i>Death</span>
          <span><i class="spray-leg-dot" style="background:#F59E0B"></i>Flash</span>
          <span><i class="spray-leg-dot" style="background:#38BDF8"></i>Smoke</span>
        </span>
      </div>
    </div>
    <div class="heat-stage">
      <svg viewBox="0 0 400 400" class="heat-svg" role="img" aria-label="2D match event heatmap">
        <rect x="0" y="0" width="400" height="400" fill="none" stroke="rgba(255,255,255,0.06)" />
        <line x1="200" y1="0" x2="200" y2="400" stroke="rgba(255,255,255,0.04)" />
        <line x1="0" y1="200" x2="400" y2="200" stroke="rgba(255,255,255,0.04)" />
        ${circles}
      </svg>
      <div class="meta-text mono">${pts.length} events plotted · world X/Y auto-fit (100% offline)</div>
    </div>`;

  wrap.querySelectorAll("[data-heat-map]").forEach((btn) => btn.addEventListener("click", () => {
    state.coachHeatMap = btn.dataset.heatMap;
    renderCoachHeatmaps(r, wrap);
  }));
  wrap.querySelectorAll("[data-heat-side]").forEach((btn) => btn.addEventListener("click", () => {
    state.coachHeatSide = btn.dataset.heatSide;
    renderCoachHeatmaps(r, wrap);
  }));
}
