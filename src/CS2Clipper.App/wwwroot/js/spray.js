function sprayHitClass(pct) {
  return pct >= 35 ? "hit-ok" : pct >= 18 ? "hit-mid" : "hit-err";
}

// Measured on CS2 1.41.9.0 (2026-10-09, imbaboost.com, 0.06° precision).
// Stored as [wallYawRight, wallPitchUp]; ideal mouse compensation = (pullDown: +wallPitchUp, horiz: -wallYawRight).
const IDEAL_SPRAY_PATTERNS = {
  ak47: {
    label: "AK-47",
    meta: "30 bullets · 600 rpm · CS2 1.41.9.0",
    pts: [
      [0.000, 0.000], [-0.048, 1.015], [0.018, 2.636], [0.036, 4.437], [-0.591, 6.065],
      [-1.009, 7.507], [-1.778, 8.706], [-0.895, 9.486], [1.307, 9.288], [2.594, 9.491],
      [1.927, 10.048], [2.737, 10.169], [4.069, 9.874], [4.337, 10.048], [2.350, 10.256],
      [1.152, 10.545], [0.322, 10.919], [-1.044, 10.936], [-2.928, 10.452], [-1.885, 10.464],
      [-2.118, 10.556], [-1.766, 10.879], [-1.313, 11.161], [-2.338, 10.982], [-2.612, 11.046],
      [-1.629, 11.184], [0.209, 11.028], [2.559, 10.135], [3.547, 10.071], [3.547, 10.071],
    ],
  },
  m4a1_silencer: {
    label: "M4A1-S",
    meta: "20 bullets · 600 rpm · CS2 1.41.9.0",
    pts: [
      [0.000, 0.000], [-0.006, 0.245], [0.191, 0.901], [-0.072, 1.921], [0.263, 2.928],
      [0.477, 3.939], [-0.281, 4.639], [-0.680, 5.249], [-1.593, 5.297], [-1.229, 5.634],
      [-0.418, 5.941], [0.782, 5.829], [1.796, 5.693], [2.690, 5.498], [2.523, 5.687],
      [2.106, 5.982], [2.588, 5.894], [3.130, 5.717], [3.005, 5.900], [2.981, 5.888],
    ],
  },
  m4a1: {
    label: "M4A4",
    meta: "30 bullets · 667 rpm · CS2 1.41.9.0",
    pts: [
      [0.000, 0.000], [0.018, 0.567], [0.215, 1.480], [-0.036, 2.743], [0.310, 3.951],
      [0.656, 5.267], [-0.197, 6.148], [-0.794, 6.931], [-2.016, 7.149], [-1.665, 7.518],
      [-0.800, 7.929], [0.734, 7.888], [2.130, 7.735], [3.434, 7.366], [3.547, 7.618],
      [3.100, 7.958], [3.648, 7.934], [4.372, 7.647], [4.301, 7.929], [2.559, 8.016],
      [1.855, 8.227], [0.507, 8.233], [-0.078, 8.432], [-0.674, 8.624], [-0.203, 8.717],
      [-0.370, 8.811], [-0.573, 8.921], [-0.764, 9.026], [-0.985, 9.108], [-0.991, 9.114],
    ],
  },
};

function getIdealCompensation(weapon) {
  const entry = IDEAL_SPRAY_PATTERNS[String(weapon || "").toLowerCase()];
  if (!entry) return null;
  return {
    label: entry.label,
    meta: entry.meta,
    pts: entry.pts.map(([wallYaw, wallPitch], i) => ({
      bullet: i + 1,
      ideal_down: wallPitch,
      ideal_horiz: -wallYaw,
    })),
  };
}

function renderCoachSpray() {
  const wrap = $("coach-spray-wrap");
  const r = state.coachData?.report;
  if (!wrap) return;
  if (state.coachShowIdealSpray === undefined) state.coachShowIdealSpray = true;
  if (state.coachSprayFullMag === undefined) state.coachSprayFullMag = false;

  const userWeapons = (r?.weapons || [])
    .filter((w) => Array.isArray(w.spray_pattern) && w.spray_pattern.length > 0)
    .sort((a, b) => {
      const sa = a.spray_pattern.reduce((s, p) => s + (p.samples || 0), 0);
      const sb = b.spray_pattern.reduce((s, p) => s + (p.samples || 0), 0);
      return sb - sa;
    });

  // Always offer measured reference weapons even if not sprayed yet in scanned demos
  const weaponIds = [];
  for (const w of userWeapons) if (!weaponIds.includes(w.weapon)) weaponIds.push(w.weapon);
  for (const refKey of Object.keys(IDEAL_SPRAY_PATTERNS)) if (!weaponIds.includes(refKey)) weaponIds.push(refKey);

  let selId = state.coachSprayWeapon;
  if (!selId || !weaponIds.includes(selId)) {
    selId = weaponIds[0];
    state.coachSprayWeapon = selId;
  }

  const selWpn = userWeapons.find((w) => w.weapon === selId) || null;
  const pts = selWpn ? selWpn.spray_pattern : [];
  const idealRef = getIdealCompensation(selId);
  const maxUserBullet = pts.length ? pts[pts.length - 1].bullet : 15;
  const idealVisible = idealRef
    ? (state.coachSprayFullMag || !pts.length ? idealRef.pts : idealRef.pts.filter((p) => p.bullet <= maxUserBullet))
    : [];
  const showIdeal = Boolean(idealRef && (state.coachShowIdealSpray || !pts.length));
  const idealByBullet = new Map(idealVisible.map((p) => [p.bullet, p]));

  const allDown = [
    4,
    ...pts.map((p) => Math.max(0, p.avg_pull_down_deg)),
    ...(showIdeal ? idealVisible.map((p) => Math.max(0, p.ideal_down)) : []),
  ];
  const allHoriz = [
    2.5,
    ...pts.map((p) => Math.abs(p.avg_horiz_deg)),
    ...(showIdeal ? idealVisible.map((p) => Math.abs(p.ideal_horiz)) : []),
  ];
  const maxDown = Math.max(...allDown);
  const maxHoriz = Math.max(...allHoriz);
  const toX = (h) => Math.max(7, Math.min(93, 50 + (h / maxHoriz) * 40));
  const toY = (d) => Math.max(7, Math.min(93, 14 + (d / maxDown) * 74));

  const mapped = pts.map((p) => ({ ...p, xPct: toX(p.avg_horiz_deg), yPct: toY(p.avg_pull_down_deg) }));
  const idealMapped = showIdeal ? idealVisible.map((p) => ({ ...p, xPct: toX(p.ideal_horiz), yPct: toY(p.ideal_down) })) : [];

  const polyUser = mapped.map((p) => `${p.xPct.toFixed(2)},${p.yPct.toFixed(2)}`).join(" ");
  const polyIdeal = idealMapped.map((p) => `${p.xPct.toFixed(2)},${p.yPct.toFixed(2)}`).join(" ");

  // Compute average pull error for bullets 2..10 when both actual and ideal exist
  let avgErrTxt = "";
  if (pts.length && idealRef) {
    const errs = [];
    for (const p of pts) {
      if (p.bullet < 2 || p.bullet > 10) continue;
      const idp = idealByBullet.get(p.bullet);
      if (!idp) continue;
      const dx = p.avg_horiz_deg - idp.ideal_horiz;
      const dy = p.avg_pull_down_deg - idp.ideal_down;
      errs.push(Math.sqrt(dx * dx + dy * dy));
    }
    if (errs.length) {
      const avg = errs.reduce((a, b) => a + b, 0) / errs.length;
      avgErrTxt = `<span class="spray-err-pill" title="Mean Euclidean angular error across bullets 2–10">Avg err ${avg.toFixed(1)}° (B2–10)</span>`;
    }
  }

  const pills = weaponIds.map((id) => {
    const hasData = userWeapons.some((w) => w.weapon === id);
    const hasRef = Boolean(IDEAL_SPRAY_PATTERNS[id]);
    const label = IDEAL_SPRAY_PATTERNS[id]?.label || (typeof csWeaponName === "function" ? csWeaponName(id) : id);
    const wIco = typeof csWeaponIcon === "function" ? csWeaponIcon(id) : "";
    return `<button class="spray-pill${id === selId ? " active" : ""}" data-spray-wpn="${esc(id)}" title="${hasData ? "Your demo data" : "Ideal reference only"}${hasRef ? " · ideal pattern available" : ""}">${wIco}<span>${esc(label)}${!hasData && hasRef ? " ★" : ""}</span></button>`;
  }).join("");

  const idealNodes = idealMapped.map((p) =>
    `<span class="spray-node-ideal" data-bullet="${p.bullet}" style="left:${p.xPct.toFixed(2)}%;top:${p.yPct.toFixed(2)}%;">${p.bullet}</span>`
  ).join("");
  const userNodes = mapped.map((p) =>
    `<span class="spray-node ${sprayHitClass(p.hit_pct)}${p.bullet === 1 ? " is-origin" : ""}" data-bullet="${p.bullet}" style="left:${p.xPct.toFixed(2)}%;top:${p.yPct.toFixed(2)}%;">${p.bullet}</span>`
  ).join("");

  const bars = pts.length
    ? pts.map((p) => {
        const cls = sprayHitClass(p.hit_pct);
        const idp = idealByBullet.get(p.bullet);
        let errCell = `<span class="meta-text num">—</span>`;
        if (idp && p.bullet >= 2) {
          const dd = p.avg_pull_down_deg - idp.ideal_down;
          const eCls = Math.abs(dd) <= 1.2 ? "spray-delta-ok" : Math.abs(dd) <= 2.6 ? "spray-delta-mid" : "spray-delta-err";
          errCell = `<span class="num ${eCls}" title="Pull-down minus ideal (negative = under-pulling)">${dd >= 0 ? "+" : ""}${dd.toFixed(1)}°</span>`;
        }
        return `<div class="spray-bar-row" data-bullet="${p.bullet}">
          <span class="meta-text">#${p.bullet}</span>
          <div class="spray-bar-track"><div class="spray-bar-fill ${cls}" style="width:${Math.min(100, p.hit_pct).toFixed(1)}%"></div></div>
          <span class="num">${p.hit_pct.toFixed(0)}%</span>
          <span class="meta-text num">${p.hits}/${p.samples}</span>
          <span class="meta-text num">↓${p.avg_pull_down_deg.toFixed(1)}°</span>
          ${errCell}
        </div>`;
      }).join("")
    : idealRef
      ? idealVisible.map((p) => `<div class="spray-bar-row" data-bullet="${p.bullet}">
          <span class="meta-text">#${p.bullet}</span>
          <div class="spray-bar-track"><div class="spray-bar-fill" style="width:${Math.min(100, (Math.max(0, p.ideal_down) / maxDown) * 100).toFixed(1)}%;background:var(--blue);opacity:0.65;"></div></div>
          <span class="meta-text num">ref</span>
          <span class="meta-text num">↓${p.ideal_down.toFixed(1)}°</span>
          <span class="meta-text num">${p.ideal_horiz >= 0 ? "→" : "←"}${Math.abs(p.ideal_horiz).toFixed(1)}°</span>
          <span class="meta-text num">—</span>
        </div>`).join("")
      : `<div class="meta-text" style="padding:8px;">Scan a demo in Demos to see your spray data.</div>`;

  const totalSamples = pts[0]?.samples || 0;
  const displayName = idealRef?.label || (typeof csWeaponName === "function" ? csWeaponName(selId) : selId.toUpperCase());
  const idealToggle = idealRef && pts.length
    ? `<button class="btn btn-sm${showIdeal ? " btn-sib-active" : ""}" id="btn-spray-toggle-ideal" type="button">Ideal</button>` +
      `<button class="btn btn-sm${state.coachSprayFullMag ? " btn-sib-active" : ""}" id="btn-spray-full-mag" type="button" title="Toggle 1–${maxUserBullet} vs full mag (1–${idealRef.pts.length})">${state.coachSprayFullMag ? `1–${idealRef.pts.length}` : `1–${maxUserBullet}`}</button>`
    : "";

  wrap.innerHTML = `
    <div class="spray-toolbar">
      <div class="bar-group">
        <div class="spray-weapon-pills">${pills}</div>
        ${idealToggle}
        ${avgErrTxt}
      </div>
      <div class="spray-legend">
        ${pts.length ? `<span><span class="spray-leg-dot" style="background:var(--accent)"></span>Your pull (${totalSamples} bursts)</span>` : ""}
        ${showIdeal ? `<span><span class="spray-leg-dot ideal"></span>Ideal (${esc(idealRef.meta)})</span>` : ""}
      </div>
    </div>
    <div class="spray-grid">
      <div class="spray-panel">
        <div class="spray-panel-head">
          <strong class="spark-label">${esc(displayName)} Mouse Pull-Down Path</strong>
          <span class="meta-text mono">max ↓${maxDown.toFixed(1)}° · ±${maxHoriz.toFixed(1)}°</span>
        </div>
        <div class="spray-canvas" id="spray-canvas">
          <span class="spray-axis-lbl top">0° (#1)</span>
          <span class="spray-axis-lbl bot">↓ ${maxDown.toFixed(1)}°</span>
          <span class="spray-axis-lbl left">← ${maxHoriz.toFixed(1)}°</span>
          <span class="spray-axis-lbl right">→ ${maxHoriz.toFixed(1)}°</span>
          <svg class="spray-svg" viewBox="0 0 100 100" preserveAspectRatio="none">
            ${polyIdeal ? `<polyline fill="none" stroke="rgba(56,189,248,0.75)" stroke-width="1.5" stroke-dasharray="4 3" vector-effect="non-scaling-stroke" stroke-linejoin="round" stroke-linecap="round" points="${polyIdeal}"/>` : ""}
            ${polyUser ? `<polyline fill="none" stroke="rgba(245,158,11,0.8)" stroke-width="1.8" vector-effect="non-scaling-stroke" stroke-linejoin="round" stroke-linecap="round" points="${polyUser}"/>` : ""}
          </svg>
          ${idealNodes}
          ${userNodes}
        </div>
      </div>
      <div class="spray-panel">
        <div class="spray-panel-head">
          <strong class="spark-label">${pts.length ? "Hit Rate & Pull Error by Bullet #" : "Ideal Compensation by Bullet #"}</strong>
          <span class="meta-text mono">${pts.length ? "Δ↓ vs ideal (− = under-pull)" : esc(idealRef?.meta || "")}</span>
        </div>
        <div class="spray-bars">${bars}</div>
      </div>
    </div>`;

  const setActiveBullet = (bNum, evt) => {
    wrap.querySelectorAll(".is-active").forEach((el) => el.classList.remove("is-active"));
    if (!bNum) { $("spark-tooltip")?.classList.add("hidden"); return; }
    wrap.querySelectorAll(`[data-bullet="${bNum}"]`).forEach((el) => el.classList.add("is-active"));
    const n = Number(bNum);
    const p = pts.find((x) => x.bullet === n);
    const idp = idealByBullet.get(n);
    if ((!p && !idp) || !evt) return;
    const tip = $("spark-tooltip");
    if (p) {
      const col = p.hit_pct >= 35 ? "var(--ok)" : p.hit_pct >= 18 ? "var(--accent-hi)" : "var(--err)";
      const errBlock = idp
        ? `<div class="stt-kv"><span class="stt-k">Ideal ↓</span><span class="stt-v" style="color:var(--blue)">${idp.ideal_down.toFixed(2)}°</span></div>
           <div class="stt-kv"><span class="stt-k">Ideal →</span><span class="stt-v" style="color:var(--blue)">${idp.ideal_horiz >= 0 ? "+" : ""}${idp.ideal_horiz.toFixed(2)}°</span></div>
           <div class="stt-kv"><span class="stt-k">Δ↓ err</span><span class="stt-v">${(p.avg_pull_down_deg - idp.ideal_down >= 0 ? "+" : "")}${(p.avg_pull_down_deg - idp.ideal_down).toFixed(2)}°</span></div>
           <div class="stt-kv"><span class="stt-k">Δ→ err</span><span class="stt-v">${(p.avg_horiz_deg - idp.ideal_horiz >= 0 ? "+" : "")}${(p.avg_horiz_deg - idp.ideal_horiz).toFixed(2)}°</span></div>`
        : "";
      tip.innerHTML = `
        <div class="stt-head"><span class="stt-map">${esc(displayName)} · Bullet #${p.bullet}</span><span class="stt-date">${p.samples} shots</span></div>
        <div class="stt-primary"><span class="stt-pri-lbl">Hit Rate</span><span class="stt-pri-val" style="color:${col}">${p.hit_pct.toFixed(1)}%</span></div>
        <div class="stt-grid">
          <div class="stt-kv"><span class="stt-k">Hits</span><span class="stt-v">${p.hits}/${p.samples}</span></div>
          <div class="stt-kv"><span class="stt-k">Phase</span><span class="stt-v">${p.bullet <= 3 ? "Burst" : "Spray"}</span></div>
          <div class="stt-kv"><span class="stt-k">Pull ↓</span><span class="stt-v">${p.avg_pull_down_deg.toFixed(2)}°</span></div>
          <div class="stt-kv"><span class="stt-k">Horiz →</span><span class="stt-v">${p.avg_horiz_deg >= 0 ? "+" : ""}${p.avg_horiz_deg.toFixed(2)}°</span></div>
          ${errBlock}
        </div>`;
    } else {
      tip.innerHTML = `
        <div class="stt-head"><span class="stt-map">${esc(displayName)} · Ideal #${idp.bullet}</span><span class="stt-date">CS2 1.41.9.0</span></div>
        <div class="stt-primary"><span class="stt-pri-lbl">Pull Down</span><span class="stt-pri-val" style="color:var(--blue)">↓ ${idp.ideal_down.toFixed(2)}°</span></div>
        <div class="stt-grid">
          <div class="stt-kv"><span class="stt-k">Horiz →</span><span class="stt-v">${idp.ideal_horiz >= 0 ? "+" : ""}${idp.ideal_horiz.toFixed(2)}°</span></div>
          <div class="stt-kv"><span class="stt-k">Dir</span><span class="stt-v">${idp.ideal_horiz < -0.15 ? "Pull Left" : idp.ideal_horiz > 0.15 ? "Pull Right" : "Straight"}</span></div>
        </div>`;
    }
    tip.classList.remove("hidden");
    const tw = tip.offsetWidth || 220, th = tip.offsetHeight || 130;
    let left = evt.clientX + 14;
    if (left + tw > window.innerWidth - 10) left = evt.clientX - tw - 14;
    tip.style.left = `${Math.max(8, Math.round(left))}px`;
    tip.style.top = `${Math.max(46, Math.min(window.innerHeight - th - 10, Math.round(evt.clientY - th / 2)))}px`;
  };

  wrap.querySelectorAll("[data-spray-wpn]").forEach((btn) => {
    btn.addEventListener("click", () => {
      state.coachSprayWeapon = btn.dataset.sprayWpn;
      hideSparkTooltip();
      renderCoachSpray();
    });
  });
  $("btn-spray-toggle-ideal")?.addEventListener("click", () => {
    state.coachShowIdealSpray = !state.coachShowIdealSpray;
    hideSparkTooltip();
    renderCoachSpray();
  });
  $("btn-spray-full-mag")?.addEventListener("click", () => {
    state.coachSprayFullMag = !state.coachSprayFullMag;
    hideSparkTooltip();
    renderCoachSpray();
  });
  wrap.onpointermove = (e) => {
    const target = e.target.closest("[data-bullet]");
    setActiveBullet(target ? target.dataset.bullet : null, e);
  };
  wrap.onpointerleave = () => setActiveBullet(null);
}

