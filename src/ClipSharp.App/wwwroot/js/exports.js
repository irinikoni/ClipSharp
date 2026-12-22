/* ==================== EXPORTS ==================== */
function renderClipsList() {
  const all = state.allClips;
  const q = state.clipSearch.trim().toLowerCase();
  const clips = q ? all.filter((c) => c.name.toLowerCase().includes(q)) : all;
  const listEl = $("clips-list");
  if (!all.length) {
    listEl.innerHTML = `<div class="empty-box" style="border:none;background:transparent;">No clips yet</div>`;
    return;
  }
  if (!clips.length) {
    listEl.innerHTML = `<div class="empty-box" style="border:none;background:transparent;">No matches</div>`;
    return;
  }
  listEl.innerHTML = clips.map((c) => `
    <div class="clip-row ${state.selectedClip?.name === c.name ? "active" : ""}" data-clip="${esc(c.name)}">
      <div class="clip-row-flex">
        ${c.thumb_url ? `<img class="clip-thumb" src="${esc(c.thumb_url)}" alt="" loading="lazy" />` : ""}
        <div class="clip-meta">
          <div class="clip-name">${esc(c.name)}</div>
          <div class="clip-sub"><span>${c.size_mb} MB</span><span>${esc((c.mtime_str || "").length > 11 ? c.mtime_str.slice(5) : c.mtime_str)}</span></div>
        </div>
      </div>
    </div>`).join("");
  listEl.querySelectorAll(".clip-row").forEach((el) => {
    el.addEventListener("click", () => {
      const found = all.find((c) => c.name === el.dataset.clip);
      if (found) selectClip(found, all);
    });
  });
}

function variantChipLabel(filename) {
  const stem = String(filename || "").replace(/\.mp4$/i, "");
  const disc = stem.match(/_discord(\d+)mb(?:_copy\d+)?$/i);
  if (disc) return `${disc[1]} MB`;
  const trim = stem.match(/_trim(\d*)$/i);
  if (trim) return `Trim${trim[1]}`;
  if (/_lowflash_xray(?:_copy\d+)?$/i.test(stem)) return "LowFlash";
  if (/_xray(?:_copy\d+)?$/i.test(stem)) return "X-Ray";
  if (/_fragmovie(?:_copy\d+)?$/i.test(stem)) return "Frag";
  if (/_cinematic(?:_copy\d+)?$/i.test(stem)) return "Cine";
  if (/_slowmo(?:_copy\d+)?$/i.test(stem)) return "0.5x";
  if (/_review(?:_copy\d+)?$/i.test(stem)) return "Review";
  if (/^hype_/i.test(stem)) {
    const hm = stem.match(/_(regular|aura|collage)$/i);
    if (hm) return hm[1][0].toUpperCase() + hm[1].slice(1).toLowerCase();
  }
  return "Live";
}

let clipResume = null;

/** Frees the decoded video, and remembers the position for when Exports is opened again. */
function unloadClipVideo() {
  const vid = $("clip-video");
  if (!vid.getAttribute("src")) return;
  clipResume = state.selectedClip ? { name: state.selectedClip.name, time: vid.currentTime } : null;
  vid.pause();
  vid.removeAttribute("src");
  vid.load();
}

async function refreshClips() {
  let data;
  try {
    data = await ipc("clips.list");
  } catch (e) {
    toast(`Couldn't load your clips: ${e.message}`, 4000, "err");
    return;
  }
  $("btn-open-output-folder").dataset.tooltip = data.output_dir || "";
  const clips = data.clips || [];
  state.allClips = clips;
  $("tab-clips-count").textContent = String(clips.length);
  const existing = state.selectedClip ? clips.find((c) => c.name === state.selectedClip.name) : null;
  if (state.selectedClip && !existing) {
    state.selectedClip = null;
    unloadClipVideo();
    $("player-wrap").classList.add("hidden");
    $("player-placeholder").classList.remove("hidden");
  }
  renderClipsList();
  if (existing) selectClip(existing, clips);
  else if (!state.selectedClip && clips.length) selectClip(clips[0], clips);
}

function selectClip(clip, allClips = []) {
  const changed = state.selectedClip?.name !== clip.name;
  state.selectedClip = clip;
  $("player-placeholder").classList.add("hidden");
  $("player-wrap").classList.remove("hidden");
  if (changed) $("discord-status").classList.add("hidden");
  $("player-title").textContent = clip.name;
  $("player-info").textContent = `${clip.size_mb} MB, ${clip.mtime_str}`;
  if (changed) {
    $("inp-trim-start").value = "";
    $("inp-trim-end").value = "";
  }
  const vid = $("clip-video");
  // Lists also refresh in the background; only load the video while Exports is open.
  if ($("view-clips").classList.contains("active") && vid.getAttribute("src") !== clip.url) {
    vid.src = clip.url;
    if (clipResume?.name === clip.name) vid.currentTime = clipResume.time;
    clipResume = null;
  }
  updateTrimScrubber();
  document.querySelectorAll(".clip-row").forEach((el) => el.classList.toggle("active", el.dataset.clip === clip.name));

  // Sibling A/B variant switcher
  const sibBar = $("sibling-bar");
  const sibs = clip.siblings || [];
  sibBar.innerHTML = sibs.length
    ? `<span class="meta-text">A/B:</span>` + sibs.map((sn) => {
        const short = variantChipLabel(sn);
        const isCurrent = sn === clip.name;
        return `<button class="btn btn-sm ${isCurrent ? "btn-sib-active" : ""}" data-sib="${esc(sn)}" title="${esc(sn)}">${esc(short)}</button>`;
      }).join("")
    : "";
  sibBar.querySelectorAll("[data-sib]").forEach((btn) => {
    btn.addEventListener("click", () => {
      const target = allClips.find((c) => c.name === btn.dataset.sib);
      if (target) selectClip(target, allClips);
    });
  });
}

function formatTrimTime(sec) {
  if (!Number.isFinite(sec) || sec < 0) sec = 0;
  const m = Math.floor(sec / 60);
  const s = sec - m * 60;
  return `${String(m).padStart(2, "0")}:${s.toFixed(1).padStart(4, "0")}`;
}

function updateTrimScrubber() {
  const vid = $("clip-video");
  const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : 0;
  const cur = Number.isFinite(vid.currentTime) ? vid.currentTime : 0;
  const rawIn = parseFloat($("inp-trim-start").value);
  const rawOut = parseFloat($("inp-trim-end").value);
  const tIn = Number.isFinite(rawIn) ? Math.max(0, Math.min(rawIn, dur || rawIn)) : 0;
  const tOut = Number.isFinite(rawOut) ? Math.max(tIn, Math.min(rawOut, dur || rawOut)) : dur;

  $("trim-timecode").textContent = `${formatTrimTime(cur)} / ${formatTrimTime(dur)}`;
  $("trim-duration").textContent = `Sel ${Math.max(0, tOut - tIn).toFixed(1)}s`;

  const pctIn = dur > 0 ? (tIn / dur) * 100 : 0;
  const pctOut = dur > 0 ? (tOut / dur) * 100 : 100;
  const pctCur = dur > 0 ? (cur / dur) * 100 : 0;

  $("trim-range-fill").style.left = `${pctIn}%`;
  $("trim-range-fill").style.width = `${Math.max(0, pctOut - pctIn)}%`;
  $("trim-playhead").style.left = `${pctCur}%`;
  $("trim-handle-in").style.left = `${pctIn}%`;
  $("trim-handle-out").style.left = `${pctOut}%`;
}

function initTrimScrubber() {
  const vid = $("clip-video");
  const track = $("trim-track");
  if (!vid || !track) return;

  vid.addEventListener("loadedmetadata", updateTrimScrubber);
  vid.addEventListener("timeupdate", updateTrimScrubber);
  vid.addEventListener("seeked", updateTrimScrubber);
  $("inp-trim-start").addEventListener("input", updateTrimScrubber);
  $("inp-trim-end").addEventListener("input", updateTrimScrubber);

  let dragMode = null;
  const ratioFromEvent = (e) => {
    const rect = track.getBoundingClientRect();
    return Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width)));
  };
  const applyDrag = (e) => {
    const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : 0;
    if (dur <= 0 || !dragMode) return;
    const t = ratioFromEvent(e) * dur;
    if (dragMode === "in") {
      const outVal = parseFloat($("inp-trim-end").value);
      const maxIn = Number.isFinite(outVal) ? outVal : dur;
      const clamped = Math.max(0, Math.min(t, maxIn));
      $("inp-trim-start").value = clamped.toFixed(1);
      vid.currentTime = clamped;
    } else if (dragMode === "out") {
      const inVal = parseFloat($("inp-trim-start").value);
      const minOut = Number.isFinite(inVal) ? inVal : 0;
      const clamped = Math.max(minOut, Math.min(t, dur));
      $("inp-trim-end").value = clamped.toFixed(1);
      vid.currentTime = clamped;
    } else if (dragMode === "seek") {
      vid.currentTime = t;
    }
    updateTrimScrubber();
  };

  track.addEventListener("pointerdown", (e) => {
    const h = e.target.closest("[data-handle]");
    dragMode = h ? h.dataset.handle : "seek";
    track.setPointerCapture(e.pointerId);
    applyDrag(e);
  });
  track.addEventListener("pointermove", (e) => { if (dragMode) applyDrag(e); });
  const endDrag = (e) => {
    if (!dragMode) return;
    try { track.releasePointerCapture(e.pointerId); } catch { }
    dragMode = null;
  };
  track.addEventListener("pointerup", endDrag);
  track.addEventListener("pointercancel", endDrag);
}

async function makeDiscordCopy(mb) {
  if (!state.selectedClip) return;
  const targetName = state.selectedClip.name;
  const note = $("discord-status");
  const actionIds = ["btn-copy-clip", "btn-discord-send", "btn-discord-20", "btn-discord-50", "btn-trim-apply", "btn-delete-clip"];
  actionIds.forEach((id) => { $(id).disabled = true; });
  note.textContent = `Compressing under ${mb} MB...`;
  note.classList.remove("hidden");
  try {
    const res = await ipc("clips.discord", { name: targetName, mb });
    if (state.selectedClip?.name === targetName) note.textContent = `Saved: ${res.name}`;
    toast(`Saved ${res.name}`, 3500, "ok");
    await refreshClips();
  } catch (e) {
    if (state.selectedClip?.name === targetName) note.textContent = `Couldn't trim: ${e.message}`;
    toast(`Couldn't trim: ${e.message}`, 5000, "err");
  } finally {
    actionIds.forEach((id) => { $(id).disabled = false; });
  }
}

