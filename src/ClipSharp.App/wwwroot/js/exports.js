/* ==================== CLIPS ==================== */
const VERSION_SUFFIXES = [
  [/_lowflash_xray(?:_copy\d+)?$/i, "X-ray, dim flashes"],
  [/_xray(?:_copy\d+)?$/i, "X-ray"],
  [/_fragmovie(?:_copy\d+)?$/i, "Fragmovie"],
  [/_cinematic(?:_copy\d+)?$/i, "Cinematic"],
  [/_slowmo(?:_copy\d+)?$/i, "Slow motion"],
  [/_review(?:_copy\d+)?$/i, "Death review"],
];

function clipVersion(filename) {
  let stem = String(filename || "").replace(/\.mp4$/i, "");
  const extra = [];
  const small = stem.match(/_discord(\d+)mb(?:_copy\d+)?$/i);
  if (small) { extra.push(`${small[1]} MB copy`); stem = stem.slice(0, small.index); }
  const trim = stem.match(/_trim(\d*)$/i);
  if (trim) { extra.push(`trimmed${trim[1] ? ` ${trim[1]}` : ""}`); stem = stem.slice(0, trim.index); }
  const known = VERSION_SUFFIXES.find(([re]) => re.test(stem));
  return [known ? known[1] : "Normal", ...extra].join(", ");
}

/** "dust2_8oks_R19_2K_AWP_name_xray.mp4" reads as "Dust II, round 19: 2 kills, AWP". */
function clipTitle(filename) {
  const stem = String(filename || "").replace(/\.mp4$/i, "");
  const m = stem.match(/^([a-z0-9]+)(?:_[a-z0-9]{4})?_R(\d+)_(\dK|ACE)(?:_(1v\d))?(?:_([^_]+))?/i);
  if (!m) return stem;
  const map = /^dust2$/i.test(m[1]) ? "Dust II" : m[1][0].toUpperCase() + m[1].slice(1);
  const kills = /ace/i.test(m[3]) ? "ace" : plural(parseInt(m[3], 10), "kill");
  const weapon = m[5] && !/^(live|xray|lowflash|fragmovie|cinematic|slowmo|review)$/i.test(m[5]) ? `, ${m[5]}` : "";
  return `${map}, round ${m[2]}: ${kills}${m[4] ? ` in a ${m[4]}` : ""}${weapon}`;
}

function renderClipsList() {
  const all = state.allClips;
  const q = state.clipSearch.trim().toLowerCase();
  const clips = q ? all.filter((c) => `${c.name} ${clipTitle(c.name)} ${clipVersion(c.name)}`.toLowerCase().includes(q)) : all;
  const listEl = $("clips-list");
  $("player-placeholder-text").innerHTML = all.length
    ? "Pick one on the left to watch, trim or share it."
    : `Your videos show up here after you render them. <button class="link-btn" data-action="open-highlights">Go to Highlights</button>`;
  if (!clips.length) {
    listEl.innerHTML = `<p class="empty">${all.length ? "No clip matches your search." : "No clips yet."}</p>`;
    return;
  }
  listEl.innerHTML = clips.map((c) => `
    <button class="clip-row ${state.selectedClip?.name === c.name ? "active" : ""}" data-clip="${esc(c.name)}" title="${esc(c.name)}">
      ${c.thumb_url ? `<img class="clip-thumb" src="${esc(c.thumb_url)}" alt="" loading="lazy" />` : `<span class="clip-thumb"></span>`}
      <span class="clip-meta"><span class="clip-name">${esc(clipTitle(c.name))}</span><span class="clip-sub">${esc(clipVersion(c.name))}</span><span class="clip-sub">${esc(dayText(c.mtime_str))}, ${Math.round(c.size_mb)} MB</span></span>
    </button>`).join("");
}

let clipResume = null;

/** Frees the decoded video, and remembers the position for when Clips is opened again. */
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
    showKeys = !!data.show_keys;
  } catch (e) {
    toast(`Couldn't load your clips: ${e.message}`, 4000, "err");
    return;
  }
  $("btn-open-output-folder").title = data.output_dir || "";
  const clips = data.clips || [];
  state.allClips = clips;
  $("count-clips").textContent = clips.length || "";
  const existing = state.selectedClip ? clips.find((c) => c.name === state.selectedClip.name) : null;
  if (state.selectedClip && !existing) {
    state.selectedClip = null;
    unloadClipVideo();
    $("player-wrap").classList.add("hidden");
    $("player-placeholder").classList.remove("hidden");
  }
  renderClipsList();
  if (existing) selectClip(existing);
  else if (!state.selectedClip && clips.length) selectClip(clips[0]);
}

function selectClip(clip) {
  const changed = state.selectedClip?.name !== clip.name;
  state.selectedClip = clip;
  $("player-placeholder").classList.add("hidden");
  $("player-wrap").classList.remove("hidden");
  if (changed) $("discord-status").classList.add("hidden");
  $("player-title").textContent = clipTitle(clip.name);
  $("player-info").textContent = `${clipVersion(clip.name)}, ${clip.size_mb} MB, ${clip.name}`;
  if (changed) {
    $("inp-trim-start").value = "";
    $("inp-trim-end").value = "";
  }
  const vid = $("clip-video");
  // Lists also refresh in the background; only load the video while Clips is open.
  if ($("view-clips").classList.contains("active") && vid.getAttribute("src") !== clip.url) {
    vid.src = clip.url;
    if (clipResume?.name === clip.name) vid.currentTime = clipResume.time;
    clipResume = null;
  }
  updateTrimScrubber();
  updateKeysBox();
  drawKeys();
  document.querySelectorAll(".clip-row").forEach((el) => el.classList.toggle("active", el.dataset.clip === clip.name));

  const sibs = clip.siblings || [];
  $("sibling-section").classList.toggle("hidden", sibs.length < 2);
  $("sibling-bar").innerHTML = sibs.map((sn) =>
    `<button class="choice ${sn === clip.name ? "active" : ""}" data-sib="${esc(sn)}" title="${esc(sn)}">${esc(clipVersion(sn))}</button>`).join("");
}

function selectClipByName(name) {
  const clip = state.allClips.find((c) => c.name === name);
  if (clip) selectClip(clip);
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
  $("trim-duration").textContent = `${Math.max(0, tOut - tIn).toFixed(1)}s selected`;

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

const CLIP_BUTTONS = ["btn-copy-clip", "btn-discord-send", "btn-discord-20", "btn-discord-50", "btn-trim-apply", "btn-delete-clip"];

/** Runs one job on the selected clip: buttons off, a line saying what happens, then the result. */
async function runClipJob(busyText, failText, job) {
  if (!state.selectedClip) return;
  const name = state.selectedClip.name;
  const note = $("discord-status");
  const show = (text, cls) => {
    if (state.selectedClip?.name !== name) return;
    note.className = `notice ${cls}`;
    note.textContent = text;
  };
  CLIP_BUTTONS.forEach((id) => { $(id).disabled = true; });
  show(busyText, "");
  try {
    const done = await job(name);
    show(done, "");
    toast(done, 3500, "ok");
  } catch (e) {
    show(`${failText}: ${e.message}`, "bad");
    toast(`${failText}: ${e.message}`, 5000, "err");
  } finally {
    CLIP_BUTTONS.forEach((id) => { $(id).disabled = false; });
  }
}

function makeDiscordCopy(mb) {
  return runClipJob(`Making a copy under ${mb} MB...`, "Couldn't make the copy", async (name) => {
    const res = await ipc("clips.discord", { name, mb });
    await refreshClips();
    return `Saved ${res.name}`;
  });
}

function sendToDiscord() {
  if (!state.status?.integrations?.has_discord_webhook) { openSettings("set-discord", "sec-discord_webhook_url"); return; }
  runClipJob("Uploading to Discord...", "Couldn't send it to Discord", async (name) => {
    const res = await ipc("clips.discordSend", { name });
    return `Sent to Discord (${res.size_mb} MB${res.compressed ? ", made smaller to fit" : ""}).`;
  });
}

function trimClip() {
  const start = parseFloat($("inp-trim-start").value || "0");
  const end = parseFloat($("inp-trim-end").value || String($("clip-video").duration || 0));
  if (!(end > start)) { toast("The end has to be after the start.", 4000, "err"); return; }
  runClipJob("Saving the trimmed copy...", "Couldn't trim the clip", async (name) => {
    const res = await ipc("clips.trim", { name, start_s: start, end_s: end });
    await refreshClips();
    return `Saved ${res.name}`;
  });
}

async function deleteClip() {
  if (!state.selectedClip) return;
  const name = state.selectedClip.name;
  if (!(await askConfirm({ title: "Delete this clip?", text: `${name}\nThis can't be undone.`, yes: "Delete", danger: true }))) return;
  unloadClipVideo();
  try {
    await ipc("clips.delete", { name });
    toast("Clip deleted.");
  } catch (e) { toast(`Couldn't delete the clip: ${e.message}`, 4000, "err"); }
  await refreshClips();
}

// Keys layer: the same board InputOverlayAss burns into shared copies.
const KEY_CAPS = [
  [1, 126, 8, 44, 44, "W", 20], [16, 8, 58, 58, 44, "Shift", 14], [2, 72, 58, 44, 44, "A", 20],
  [4, 121, 58, 44, 44, "S", 20], [8, 170, 58, 44, 44, "D", 20], [32, 8, 108, 58, 40, "Ctrl", 14],
  [64, 72, 108, 191, 40, "Space", 14],
];
const KEY_MOUSE = [
  [128, "M315 8 C292 8 280 26 280 52 L280 68 L315 68 Z"],
  [256, "M319 8 C342 8 354 26 354 52 L354 68 L319 68 Z"],
];
let showKeys = false;
let keysFrame = 0;

function buildKeysLayer() {
  const layer = $("keys-layer");
  if (layer.firstChild) return layer;
  const caps = KEY_CAPS.map(([k, x, y, w, h, label, size]) =>
    `<g data-key="${k}"><rect x="${x}" y="${y}" width="${w}" height="${h}" rx="7"/>` +
    `<text x="${x + w / 2}" y="${y + h / 2 + size * 0.36}" font-size="${size}">${label}</text></g>`).join("");
  const mouse = KEY_MOUSE.map(([k, d]) => `<g data-key="${k}"><path d="${d}"/></g>`).join("");
  layer.innerHTML = `<g transform="translate(36 820)">${caps}${mouse}` +
    `<path class="keys-body" d="M280 72 H354 V110 C354 135 339 148 317 148 C295 148 280 135 280 110 Z"/>` +
    `<rect class="keys-wheel" x="314" y="24" width="6" height="22" rx="3"/></g>`;
  return layer;
}

function keysAt(changes, time) {
  let held = 0;
  for (const c of changes) {
    if (c.t > time) break;
    held = c.k;
  }
  return held;
}

function drawKeys() {
  cancelAnimationFrame(keysFrame);
  const vid = $("clip-video");
  const changes = state.selectedClip?.keys;
  const layer = buildKeysLayer();
  layer.classList.toggle("hidden", !showKeys || !changes);
  if (!showKeys || !changes) return;
  const held = keysAt(changes, vid.currentTime);
  layer.querySelectorAll("[data-key]").forEach((g) => g.classList.toggle("on", (held & Number(g.dataset.key)) !== 0));
  if (!vid.paused && !vid.ended) keysFrame = requestAnimationFrame(drawKeys);
}

function updateKeysBox() {
  const has = !!state.selectedClip?.keys;
  $("chk-keys").disabled = !has;
  $("chk-keys").checked = has && showKeys;
  $("row-keys").classList.toggle("is-disabled", !has);
  $("keys-hint").textContent = has ? "WASD, jump, crouch and mouse buttons, in the video and in shared copies." : "This clip was made without them. Render it again to add them.";
}

["play", "seeked", "timeupdate", "loadeddata"].forEach((ev) => $("clip-video").addEventListener(ev, drawKeys));
$("chk-keys").addEventListener("change", async (e) => {
  showKeys = e.target.checked;
  drawKeys();
  try {
    await ipc("clips.showKeys", { on: showKeys });
  } catch (err) {
    toast(`Couldn't save that: ${err.message}`, 4000, "err");
  }
});
