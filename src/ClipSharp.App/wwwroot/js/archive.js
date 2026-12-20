/* ==================== SETUP MODAL ==================== */
async function openSetupModal() {
  openModalEl("modal-setup");
  renderDepsModal();
  try {
    state.plan = await ipc("deps.plan");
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
      <td><span class="${st.csgo_dir ? "st-ok" : "st-err"}">${st.csgo_dir ? "Found" : "Not found"}</span> (${st.steam_running ? "Steam open" : "Steam closed"})<div class="meta-text mono">${esc(st.csgo_dir || "Select game/csgo folder")}</div></td>
      <td><button class="btn btn-sm" data-action="browse-csgo">Locate</button></td>
    </tr>
    <tr>
      <td><strong>blur + FFmpeg</strong><div class="meta-text">github.com/f0e/blur</div></td>
      <td><span class="${deps.blur.installed ? "st-ok" : "st-miss"}">${deps.blur.installed ? "Installed" : `Not installed (${esc(blurVer)}, ${esc(blurMb)})`}</span><div class="meta-text mono">${esc(deps.blur.path || deps.blur.install_dir)}</div></td>
      <td>${deps.blur.installed ? "Ready" : `<button class="btn btn-sm btn-primary" data-action="install-dep" data-mode="blur" ${state.depInstalling ? "disabled" : ""}>Install</button>`}</td>
    </tr>
    <tr>
      <td><strong>FFmpeg only</strong><div class="meta-text">No motion blur</div></td>
      <td><span class="${deps.ffmpeg.installed ? "st-ok" : "st-err"}">${deps.ffmpeg.installed ? "Installed" : `Not installed (${esc(ffMb)})`}</span><div class="meta-text mono">${esc(deps.ffmpeg.path || deps.ffmpeg.install_dir)}</div></td>
      <td>${deps.ffmpeg.installed ? "Ready" : `<button class="btn btn-sm" data-action="install-dep" data-mode="ffmpeg" ${state.depInstalling ? "disabled" : ""}>Install</button>`}</td>
    </tr>
    <tr>
      <td><strong>GPU Encoder</strong></td>
      <td><span class="${st.gpu_encoder?.encoder ? "st-ok" : "st-miss"}">${esc(st.gpu_encoder?.label || "Not probed")}</span><div class="meta-text">${esc((st.gpu_names || []).join(", "))}</div>${st.hardware_profile?.summary ? `<div class="meta-text mono">Auto-tuned: ${esc(st.hardware_profile.summary)}</div>` : ""}</td>
      <td>Auto</td>
    </tr>`;
}

window.browseCsgoDir = async function () {
  try {
    const res = await ipc("dialog.browse", { mode: "csgo" });
    const dir = res && res.result;
    if (dir) {
      // Wire the picked folder into the CSGO directory override field and persist
      // it through the existing settings-save flow (server merges the partial patch).
      $("cfg-csgo_dir_override").value = dir;
      const saved = await ipc("settings.save", { csgo_dir_override: dir });
      if (saved && saved.settings && state.status) state.status.settings = saved.settings;
      toast("CS2 folder saved.", 2500, "ok");
    }
  } catch (e) {
    toast(`Browse error: ${e.message}`, 5000, "err");
  }
  try { await refreshStatus(false); } catch { }
  renderDepsModal();
};

window.installDep = async function (mode) {
  if (state.depInstalling) return;
  state.depInstalling = true;
  renderDepsModal();
  $("dep-install-box").classList.remove("hidden");
  $("dep-bar").style.width = "5%";
  $("dep-progress-msg").textContent = "Downloading...";
  try {
    await ipc("deps.install", { mode });
    startPolling("depPolling", async () => {
      const p = await ipc("deps.progress");
      $("dep-bar").style.width = `${p.pct || 0}%`;
      $("dep-progress-msg").textContent = p.error ? `Error: ${p.error}` : p.message;
      if (!p.running) {
        stopPolling("depPolling");
        state.depInstalling = false;
        try { await refreshStatus(false); } catch { }
        renderDepsModal();
        if (p.done) toast("Dependencies installed.", 3000, "ok");
      }
    }, 600);
  } catch (e) {
    state.depInstalling = false;
    renderDepsModal();
    $("dep-progress-msg").textContent = `Error: ${e.message}`;
  }
};

/* ==================== STEAM QR & AUTO-FETCH ==================== */
async function openQrModal() {
  if (state.qrCloseTimer) { clearTimeout(state.qrCloseTimer); state.qrCloseTimer = null; }
  openModalEl("modal-qr");
  $("qr-img").classList.add("hidden");
  $("qr-status").textContent = "Connecting to Steam...";
  try {
    await ipc("steam.qr.start");
  } catch (e) {
    $("qr-status").textContent = `Error: ${e.message}`;
    toast(`QR start error: ${e.message}`, 5000, "err");
    return;
  }
  startPolling("qrPolling", async () => {
    const q = await ipc("steam.qr.status");
    $("qr-status").textContent = q.error ? `Error: ${q.error}` : q.message;
    if (q.qr_data_uri) {
      $("qr-img").src = q.qr_data_uri;
      $("qr-img").classList.remove("hidden");
    }
    if (!q.running) {
      stopPolling("qrPolling");
      if (q.logged_in) {
        toast(`Signed in as ${q.account_name}`, 3000, "ok");
        try { await refreshStatus(false); } catch { }
        state.qrCloseTimer = setTimeout(() => { state.qrCloseTimer = null; closeModalEl("modal-qr"); }, 900);
      }
    }
  }, 500);
}

async function startMatchSync() {
  const seed = $("inp-seed-share").value.trim();
  $("sync-progress").classList.remove("hidden");
  $("btn-sync-cancel").classList.remove("hidden");
  $("sync-msg").textContent = "Starting match sync...";
  try {
    await ipc("sync.start", { seed_share_code: seed || null });
    startPolling("syncPolling", async () => {
      const s = await ipc("sync.status");
      if (s.error) $("sync-msg").textContent = `Error: ${s.error}`;
      else if (s.running) $("sync-msg").textContent = `${s.message} (kept ${s.kept}, discarded ${s.discarded}, expired ${s.expired})`;
      else $("sync-msg").textContent = s.message;
      if (!s.running) {
        stopPolling("syncPolling");
        $("btn-sync-cancel").classList.add("hidden");
        if (!s.error) {
          toast(s.message);
          triggerScan();
          refreshLedger();
        }
      }
    }, 600);
  } catch (e) {
    $("btn-sync-cancel").classList.add("hidden");
    $("sync-msg").textContent = `Error: ${e.message}`;
  }
}

/* ==================== ARCHIVE PACKS & LEDGER ==================== */
window.openCs2InSteam = () => ipc("steam.openCs2");

function formatArchiveBytes(value) {
  const b = Number(value || 0);
  if (b >= 1e9) return `${(b / 1e9).toFixed(2)} GB`;
  if (b >= 1e6) return `${(b / 1e6).toFixed(1)} MB`;
  if (b >= 1e3) return `${(b / 1e3).toFixed(1)} kB`;
  return `${b} B`;
}

function updateAutomaticArchiveRow(p) {
  const automatic = p.mode === "automatic";
  const show = automatic && (p.awaiting_confirmation || p.qr_ascii || p.can_fallback_guided);
  const row = $("archive-auto-row");
  row.classList.toggle("hidden", !show);
  if (!show) return;
  row.dataset.branchName = p.branch_name || "";
  row.dataset.protocol = p.target_protocol || 0;
  $("btn-archive-auto-confirm").classList.toggle("hidden", !p.awaiting_confirmation);
  $("btn-archive-auto-guided").classList.toggle("hidden", !p.can_fallback_guided);
  $("btn-archive-auto-confirm").textContent = p.base_pack_id ? "Download missing chunks" : "Download full build";
  $("archive-auto-msg").textContent = p.awaiting_confirmation
    ? `${p.base_pack_id ? `Base: ${p.base_pack_id} (proto ${p.base_protocol})` : "No base pack — full download"}\nReused: ${formatArchiveBytes(p.reused_bytes)} (${formatArchiveBytes(p.hardlink_bytes)} hardlinked)\nDelta: ${formatArchiveBytes(p.changed_data_bytes)} · Extra disk: ${formatArchiveBytes(p.additional_disk_bytes)}`
    : (p.error ? `Error: ${p.error}` : p.message);
  $("archive-qr").classList.toggle("hidden", !p.qr_ascii);
  $("archive-qr").textContent = p.qr_ascii || "";
}

function startArchivePolling(onComplete = null) {
  $("archive-progress-row").classList.remove("hidden");
  $("archive-auto-row").classList.add("hidden");
  $("btn-archive-skip").classList.add("hidden");
  $("btn-archive-cancel").classList.remove("hidden");
  startPolling("archivePolling", async () => {
    let p;
    try {
      p = await ipc("archive.guided.status");
    } catch (e) {
      stopPolling("archivePolling");
      $("archive-progress-msg").textContent = `Error: ${e.message}`;
      $("btn-archive-skip").classList.add("hidden");
      $("btn-archive-cancel").classList.add("hidden");
      $("archive-auto-row").classList.add("hidden");
      if (onComplete) await onComplete({ running: false, phase: "error", error: e.message, message: e.message });
      return;
    }
    const automatic = p.mode === "automatic";
    $("archive-bar").style.width = `${p.pct || 0}%`;
    $("archive-progress-msg").textContent = p.error ? `Error: ${p.error}` : p.message;
    $("btn-archive-skip").classList.toggle("hidden", !p.running || automatic);
    $("btn-archive-cancel").classList.toggle("hidden", !p.running);
    updateAutomaticArchiveRow(p);
    if (!p.running) {
      stopPolling("archivePolling");
      $("btn-archive-skip").classList.add("hidden");
      $("btn-archive-cancel").classList.add("hidden");
      $("btn-archive-auto-confirm").classList.add("hidden");
      refreshPacks();
      if (!p.error) toast(p.message || "Snapshot complete.");
      if (onComplete) await onComplete(p);
    }
  }, 600);
}

async function refreshPacks() {
  try {
    const u = await ipc("archive.usage");
    const fmt = (b) => `${(b / 1e9).toFixed(2)} GB`;
    const poolB = Number(u.pool_bytes || 0);
    const demosB = Number(u.demos_bytes || 0);
    const freeB = Number(u.free_drive_bytes || 0);
    const totalB = Math.max(1, poolB + demosB + freeB);
    $("usage-seg-pool").style.width = `${Math.max(poolB > 0 ? 1.5 : 0, (poolB / totalB) * 100)}%`;
    $("usage-seg-demos").style.width = `${Math.max(demosB > 0 ? 1.5 : 0, (demosB / totalB) * 100)}%`;
    $("archive-usage-pill").textContent = `Pool ${fmt(poolB)} · Demos ${fmt(demosB)} · Free ${fmt(freeB)}`;
  } catch (_) {}

  try {
    const brData = await ipc("archive.branches.list");
    const bEl = $("branches-list");
    const activeRows = [];
    const unarchivedRows = [];
    for (const b of brData.branches || []) {
      const status = b.is_live
        ? `<span class="st-ok">Live CS2</span>`
        : b.installed ? `<span class="st-ok">Archived</span>` : `<span class="st-miss">Not archived</span>`;
      const actions = b.is_live
        ? `<span class="meta-text">Active</span>`
        : b.installed
          ? (b.can_delete ? `<button class="btn btn-sm btn-danger" data-action="delete-build" data-csgo-dir="${esc(b.csgo_dir)}">Delete</button>` : `<span class="meta-text">External</span>`)
          : `<button class="btn btn-sm btn-primary" data-action="auto-branch" data-branch-name="${esc(b.branch_name)}" data-protocol="${esc(b.protocol ?? 0)}">Auto Delta</button><button class="btn btn-sm" data-action="guided-branch" data-branch-name="${esc(b.branch_name)}" data-protocol="${esc(b.protocol ?? 0)}">Guided</button>`;
      const rowHtml = `
        <div class="pack-row">
          <div>
            <strong>CS2 ${esc(b.branch_name)}</strong> <span class="mono meta-text">proto ${b.protocol}${b.date ? ` • ${esc(b.date)}` : ""}</span> ${status}
            ${b.csgo_dir ? `<div class="meta-text mono selectable">${esc(b.csgo_dir)}</div>` : ""}
          </div>
          <div class="bar-group pack-actions">${actions}</div>
        </div>`;
      if (b.is_live || b.installed) activeRows.push(rowHtml);
      else unarchivedRows.push(rowHtml);
    }
    for (const a of brData.archived_builds || []) {
      if ((brData.branches || []).some((b) => b.csgo_dir && b.csgo_dir.toLowerCase() === (a.csgo_dir || "").toLowerCase())) continue;
      const btn = a.source === "extra"
        ? `<button class="btn btn-sm" data-action="remove-extra" data-csgo-dir="${esc(a.csgo_dir)}" data-delete-files="false">Unregister</button>` +
          (a.can_delete ? ` <button class="btn btn-sm btn-danger" data-action="delete-build" data-csgo-dir="${esc(a.csgo_dir)}">Delete</button>` : "")
        : (a.can_delete ? `<button class="btn btn-sm btn-danger" data-action="delete-build" data-csgo-dir="${esc(a.csgo_dir)}">Delete</button>` : "");
      activeRows.push(`
        <div class="pack-row">
          <div>
            <strong>${esc(a.id)}</strong> <span class="mono meta-text">${esc(a.patch_version || "?")} • proto ${a.protocol || "?"} (${esc(a.source)})</span> <span class="st-ok">Archived</span>
            <div class="meta-text mono selectable">${esc(a.csgo_dir)}</div>
          </div>
          <div class="bar-group pack-actions">${btn}</div>
        </div>`);
    }
    let branchesHtml = activeRows.join("");
    if (unarchivedRows.length) {
      branchesHtml += `<details class="unarchived-group"${activeRows.length ? "" : " open"}><summary>Show ${unarchivedRows.length} unarchived build${unarchivedRows.length === 1 ? "" : "s"} ▾</summary>${unarchivedRows.join("")}</details>`;
    }
    bEl.innerHTML = branchesHtml || `<div class="meta-text" style="padding:8px;">No CS2 beta branches detected in local Steam appcache yet.</div>`;
  } catch (_) {}

  const packs = await ipc("archive.packs.list");
  const el = $("packs-list");
  el.innerHTML = packs.map((p) => {
    const targets = p.guided_targets || [];
    const allArchived = targets.length > 0 && targets.every((t) => t.installed);
    const status = allArchived
      ? `<span class="st-ok">Archived</span>`
      : p.installed
        ? `<span class="st-ok">Installed</span>`
        : targets.length
          ? `<span class="st-miss">Not archived</span>`
          : `<span class="meta-text">Metadata</span>`;
    const actions = targets.length
      ? targets.map((t) => t.installed
        ? `<span class="st-ok" title="${esc(t.csgo_dir || "")}">✓ ${esc(t.branch_name)}</span>`
        : `<button class="btn btn-sm btn-primary" data-action="auto-branch" data-branch-name="${esc(t.branch_name)}" data-protocol="${esc(t.protocol)}">Auto ${esc(t.branch_name)}</button><button class="btn btn-sm" data-action="guided-branch" data-branch-name="${esc(t.branch_name)}" data-protocol="${esc(t.protocol)}">Guided</button>`).join(" ")
      : `<span class="meta-text">${p.installed ? "Installed" : "Unavailable"}</span>`;
    return `
      <div class="pack-row">
        <div>
          <strong>${esc(p.display_name)}</strong> ${status}
          <div class="meta-text">${esc(p.era_description)}</div>
        </div>
        <div class="bar-group">${actions}</div>
      </div>`;
  }).join("");
}

window.startAutomaticBranch = async function (branchName, protocol) {
  try {
    $("archive-bar").style.width = "3%";
    $("archive-progress-msg").textContent = `Finding the nearest archived base for ${branchName}...`;
    await ipc("archive.automatic.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Automatic acquisition error: ${e.message}`, 5000); }
};

window.startGuidedBranch = async function (branchName, protocol) {
  try {
    $("archive-auto-row").classList.add("hidden");
    $("archive-bar").style.width = "3%";
    $("archive-progress-msg").textContent = `Opening CS2 in Steam for ${branchName}...`;
    await ipc("archive.guided.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Guided snapshot error: ${e.message}`, 5000); }
};

window.deleteArchivedBuild = async function (csgoDir) {
  if (!confirm(`Delete archived build?\n${csgoDir}`)) return;
  try {
    const res = await ipc("archive.build.delete", { csgo_dir: csgoDir });
    toast(`Deleted (${(res.reclaimed_bytes / 1e9).toFixed(2)} GB reclaimed)`);
    refreshPacks();
  } catch (e) { toast(`Delete blocked: ${e.message}`, 5000, "err"); }
};

window.removeExtraBuild = async function (csgoDir, deleteFiles) {
  try {
    await ipc("archive.extra.remove", { path: csgoDir, delete_files: deleteFiles });
    toast("Removed folder from list.");
    refreshPacks();
  } catch (e) { toast(`Error: ${e.message}`, 5000); }
};

async function refreshLedger() {
  const rows = await ipc("ledger.list");
  $("ledger-list").innerHTML = rows.length
    ? rows.map((r) => {
      const s = (r.status || "").toLowerCase();
      const cls = s === "kept" || s === "rendered" ? "live_ready" : s === "discarded" ? "discarded" : s === "expired" ? "expired" : "unknown";
      return `
      <tr>
        <td class="mono">${esc(r.match_id)}</td>
        <td>${esc(r.map)}</td>
        <td class="mono">${r.network_protocol || "-"}</td>
        <td><span class="proto-badge ${cls}">${esc(r.status)}</span></td>
        <td class="mono">${r.best_kills}K / ${r.best_score}</td>
        <td>${esc((r.best_tags || []).join(", "))}</td>
      </tr>`;
    }).join("")
    : `<tr><td colspan="6" class="meta-text" style="text-align:center;padding:18px;">No synced matches yet.</td></tr>`;
}

