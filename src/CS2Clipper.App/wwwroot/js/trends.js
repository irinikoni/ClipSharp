/* ==================== COACH (Tier 1 + Tier 2) ==================== */
function fmtShortMatchDate(ts) {
  if (!ts) return "";
  try { return new Date(ts * 1000).toLocaleDateString(undefined, { month: "short", day: "numeric" }); }
  catch { return ""; }
}

const _sparkStore = new Map();
let _sparkSeq = 1;

function buildSparklinePlot(trends, getter, fmtVal, color = "#e0922f", invert = false, metricLabel = "") {
  const ptsData = (trends || []).map((t, i) => ({ t, i, v: getter(t) }));
  const valid = ptsData.filter((p) => typeof p.v === "number" && Number.isFinite(p.v));
  if (valid.length < 2) {
    return { html: `<div class="spark-empty"></div>`, min: null, avg: null, max: null };
  }
  const min = Math.min(...valid.map((p) => p.v));
  const max = Math.max(...valid.map((p) => p.v));
  const avg = valid.reduce((s, p) => s + p.v, 0) / valid.length;
  const span = Math.max(0.001, max - min);
  const denom = Math.max(1, ptsData.length - 1);
  const mapped = valid.map((p) => {
    const xPct = 3 + (p.i / denom) * 94;
    const norm = (p.v - min) / span;
    const yPct = invert ? (14 + norm * 72) : (86 - norm * 72);
    return { ...p, xPct, yPct };
  });
  const avgNorm = (avg - min) / span;
  const avgY = invert ? (14 + avgNorm * 72) : (86 - avgNorm * 72);
  const poly = mapped.map((p) => `${p.xPct.toFixed(2)},${p.yPct.toFixed(2)}`).join(" ");
  const id = `sp${_sparkSeq++}`;
  _sparkStore.set(id, { mapped, fmtVal, color, metricLabel });

  const dots = mapped.map((p, idx) => {
    const isLast = idx === mapped.length - 1;
    return `<span class="spark-dot${isLast ? " is-last" : ""}" data-sidx="${idx}" style="left:${p.xPct.toFixed(2)}%;top:${p.yPct.toFixed(2)}%;background:${color};"></span>`;
  }).join("");
  const wlTicks = mapped.map((p, idx) =>
    `<span class="spark-wl-tick ${p.t.won ? "win" : "loss"}" data-sidx="${idx}" style="left:${p.xPct.toFixed(2)}%;"></span>`
  ).join("");
  const dFirst = fmtShortMatchDate(mapped[0].t.played_at_utc);
  const dMid = fmtShortMatchDate(mapped[Math.floor(mapped.length / 2)].t.played_at_utc);
  const dLast = fmtShortMatchDate(mapped[mapped.length - 1].t.played_at_utc);

  return {
    min, avg, max,
    html: `<div class="spark-plot" data-spark-id="${id}">
      <div class="spark-avg-line" style="top:${avgY.toFixed(2)}%"></div>
      <div class="spark-cursor"></div>
      <svg class="spark-svg" viewBox="0 0 100 100" preserveAspectRatio="none">
        <polyline fill="none" stroke="${color}" stroke-width="1.6" vector-effect="non-scaling-stroke" stroke-linejoin="round" stroke-linecap="round" points="${poly}"/>
      </svg>
      ${dots}
    </div>
    <div class="spark-wl-strip">${wlTicks}</div>
    <div class="spark-axis-x"><span>${esc(dFirst)}</span><span>${esc(dMid)}</span><span>${esc(dLast)}</span></div>`,
  };
}

let _activeSparkPlot = null;
let _activeSparkIdx = -1;

function hideSparkTooltip() {
  const tip = $("spark-tooltip");
  if (tip) tip.classList.add("hidden");
  if (_activeSparkPlot) {
    _activeSparkPlot.classList.remove("is-hovering");
    _activeSparkPlot.querySelectorAll(".is-active").forEach((el) => el.classList.remove("is-active"));
    _activeSparkPlot.nextElementSibling?.querySelectorAll(".is-active").forEach((el) => el.classList.remove("is-active"));
    _activeSparkPlot = null;
    _activeSparkIdx = -1;
  }
}

function showSparkTooltip(plot, clientX) {
  const info = _sparkStore.get(plot.dataset.sparkId);
  if (!info || !info.mapped.length) return;
  const rect = plot.getBoundingClientRect();
  const relX = ((clientX - rect.left) / Math.max(1, rect.width)) * 100;
  let bestIdx = 0;
  let bestDist = Infinity;
  for (let i = 0; i < info.mapped.length; i++) {
    const d = Math.abs(info.mapped[i].xPct - relX);
    if (d < bestDist) { bestDist = d; bestIdx = i; }
  }
  const p = info.mapped[bestIdx];
  const cursor = plot.querySelector(".spark-cursor");
  if (cursor) cursor.style.left = `${p.xPct.toFixed(2)}%`;

  if (_activeSparkPlot !== plot || _activeSparkIdx !== bestIdx) {
    if (_activeSparkPlot && _activeSparkPlot !== plot) hideSparkTooltip();
    plot.querySelectorAll(".spark-dot.is-active").forEach((el) => el.classList.remove("is-active"));
    plot.nextElementSibling?.querySelectorAll(".spark-wl-tick.is-active").forEach((el) => el.classList.remove("is-active"));
    plot.querySelector(`.spark-dot[data-sidx="${bestIdx}"]`)?.classList.add("is-active");
    plot.nextElementSibling?.querySelector(`.spark-wl-tick[data-sidx="${bestIdx}"]`)?.classList.add("is-active");
    plot.classList.add("is-hovering");
    _activeSparkPlot = plot;
    _activeSparkIdx = bestIdx;

    const t = p.t;
    const day = fmtShortMatchDate(t.played_at_utc);
    const tip = $("spark-tooltip");
    tip.innerHTML = `
      <div class="stt-head">
        <div><span class="stt-map">${esc(t.map)}</span>${day ? ` <span class="stt-date">· ${esc(day)}</span>` : ""}</div>
        <span class="stt-res ${t.won ? "win" : "loss"}">${t.won ? "W" : "L"}</span>
      </div>
      <div class="stt-primary">
        <span class="stt-pri-lbl">${esc(info.metricLabel || "Value")}</span>
        <span class="stt-pri-val" style="color:${esc(info.color)}">${esc(info.fmtVal(p.v))}</span>
      </div>
      <div class="stt-grid">
        <div class="stt-kv"><span class="stt-k">Score</span><span class="stt-v">${t.rating.toFixed(2)}</span></div>
        <div class="stt-kv"><span class="stt-k">K/D/A</span><span class="stt-v">${t.kills}/${t.deaths}/${t.assists}</span></div>
        <div class="stt-kv"><span class="stt-k">ADR</span><span class="stt-v">${t.adr.toFixed(1)}</span></div>
        <div class="stt-kv"><span class="stt-k">KAST</span><span class="stt-v">${t.kast_pct.toFixed(0)}%</span></div>
        <div class="stt-kv"><span class="stt-k">HS%</span><span class="stt-v">${t.hs_pct.toFixed(0)}%</span></div>
        <div class="stt-kv"><span class="stt-k">Strafe</span><span class="stt-v">${t.counter_strafe_pct.toFixed(0)}%</span></div>
        <div class="stt-kv"><span class="stt-k">Acc</span><span class="stt-v">${t.accuracy_pct.toFixed(1)}%</span></div>
        <div class="stt-kv"><span class="stt-k">Spray</span><span class="stt-v">${t.spray_acc_pct.toFixed(1)}%</span></div>
        <div class="stt-kv"><span class="stt-k">TTD</span><span class="stt-v">${t.ttd_ms != null ? `${Math.round(t.ttd_ms)}ms` : "—"}</span></div>
        <div class="stt-kv"><span class="stt-k">Pre-aim</span><span class="stt-v">${t.crosshair_err_deg != null ? `${t.crosshair_err_deg.toFixed(1)}°` : "—"}</span></div>
      </div>`;
    tip.classList.remove("hidden");
  }

  const tip = $("spark-tooltip");
  const dotX = rect.left + (p.xPct / 100) * rect.width;
  const dotY = rect.top + (p.yPct / 100) * rect.height;
  const tw = tip.offsetWidth || 220;
  const th = tip.offsetHeight || 150;
  let left = dotX + 14;
  if (left + tw > window.innerWidth - 10) left = dotX - tw - 14;
  left = Math.max(8, left);
  let top = dotY - th / 2;
  top = Math.max(46, Math.min(window.innerHeight - th - 10, top));
  tip.style.left = `${Math.round(left)}px`;
  tip.style.top = `${Math.round(top)}px`;
}

