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
      <td><strong>CS2 and Steam</strong></td>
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
      <td><strong>GPU encoder</strong></td>
      <td><span class="${st.gpu_encoder?.encoder ? "st-ok" : "st-miss"}">${esc(st.gpu_encoder?.label || "Not checked")}</span><div class="meta-text">${esc((st.gpu_names || []).join(", "))}</div>${st.hardware_profile?.summary ? `<div class="meta-text mono">Auto-tuned: ${esc(st.hardware_profile.summary)}</div>` : ""}</td>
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
    toast(`Couldn't open the folder picker: ${e.message}`, 5000, "err");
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
    toast(`Couldn't start QR sign-in: ${e.message}`, 5000, "err");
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
      else if (s.running) $("sync-msg").textContent = `${s.message} (${s.kept} kept, ${s.discarded} discarded, ${s.expired} expired)`;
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
    ? `${p.base_pack_id ? `Base: ${p.base_pack_id} (protocol ${p.base_protocol})` : "Nothing to reuse (full download)"}\nReused: ${formatArchiveBytes(p.reused_bytes)} (${formatArchiveBytes(p.hardlink_bytes)} shared)\nTo download: ${formatArchiveBytes(p.changed_data_bytes)} · Extra disk space: ${formatArchiveBytes(p.additional_disk_bytes)}`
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
      if (!p.error) toast(p.message || "Version saved.");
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
    $("archive-usage-pill").textContent = `Versions ${fmt(poolB)} · Demos ${fmt(demosB)} · Free ${fmt(freeB)}`;
  } catch (_) {}

  try {
    const brData = await ipc("archive.branches.list");
    const bEl = $("branches-list");
    const activeRows = [];
    const unarchivedRows = [];
    for (const b of brData.branches || []) {
      const status = b.is_live
        ? `<span class="st-ok">Live CS2</span>`
        : b.installed ? `<span class="st-ok">Saved</span>` : `<span class="st-miss">Not saved</span>`;
      const actions = b.is_live
        ? `<span class="meta-text">Active</span>`
        : b.installed
          ? (b.can_delete ? `<button class="btn btn-sm btn-danger" data-action="delete-build" data-csgo-dir="${esc(b.csgo_dir)}">Delete</button>` : `<span class="meta-text">External</span>`)
          : `<button class="btn btn-sm btn-primary" data-action="auto-branch" data-branch-name="${esc(b.branch_name)}" data-protocol="${esc(b.protocol ?? 0)}">Download</button><button class="btn btn-sm" data-action="guided-branch" data-branch-name="${esc(b.branch_name)}" data-protocol="${esc(b.protocol ?? 0)}">Guided</button>`;
      const rowHtml = `
        <div class="pack-row">
          <div>
            <strong>CS2 ${esc(b.branch_name)}</strong> <span class="mono meta-text">protocol ${b.protocol}${b.date ? ` • ${esc(b.date)}` : ""}</span> ${status}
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
            <strong>${esc(a.id)}</strong> <span class="mono meta-text">${esc(a.patch_version || "?")} • protocol ${a.protocol || "?"} (${esc(a.source)})</span> <span class="st-ok">Saved</span>
            <div class="meta-text mono selectable">${esc(a.csgo_dir)}</div>
          </div>
          <div class="bar-group pack-actions">${btn}</div>
        </div>`);
    }
    let branchesHtml = activeRows.join("");
    if (unarchivedRows.length) {
      branchesHtml += `<details class="unarchived-group"${activeRows.length ? "" : " open"}><summary>Show ${unarchivedRows.length} version${unarchivedRows.length === 1 ? "" : "s"} not saved ▾</summary>${unarchivedRows.join("")}</details>`;
    }
    bEl.innerHTML = branchesHtml || `<div class="meta-text" style="padding:8px;">Steam hasn't listed any CS2 beta versions yet.</div>`;
  } catch (_) {}

  const packs = await ipc("archive.packs.list");
  const el = $("packs-list");
  el.innerHTML = packs.map((p) => {
    const targets = p.guided_targets || [];
    const allArchived = targets.length > 0 && targets.every((t) => t.installed);
    const status = allArchived
      ? `<span class="st-ok">Saved</span>`
      : p.installed
        ? `<span class="st-ok">Installed</span>`
        : targets.length
          ? `<span class="st-miss">Not saved</span>`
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
    $("archive-progress-msg").textContent = `Looking for a saved version close to ${branchName}...`;
    await ipc("archive.automatic.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Download failed: ${e.message}`, 5000); }
};

window.startGuidedBranch = async function (branchName, protocol) {
  try {
    $("archive-auto-row").classList.add("hidden");
    $("archive-bar").style.width = "3%";
    $("archive-progress-msg").textContent = `Opening CS2 in Steam for ${branchName}...`;
    await ipc("archive.guided.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Couldn't save that version: ${e.message}`, 5000); }
};

window.deleteArchivedBuild = async function (csgoDir) {
  if (!confirm(`Delete this saved version?\n${csgoDir}`)) return;
  try {
    const res = await ipc("archive.build.delete", { csgo_dir: csgoDir });
    toast(`Deleted (${(res.reclaimed_bytes / 1e9).toFixed(2)} GB reclaimed)`);
    refreshPacks();
  } catch (e) { toast(`Couldn't delete: ${e.message}`, 5000, "err"); }
};

window.removeExtraBuild = async function (csgoDir, deleteFiles) {
  try {
    await ipc("archive.extra.remove", { path: csgoDir, delete_files: deleteFiles });
    toast("Removed folder from list.");
    refreshPacks();
  } catch (e) { toast(`Error: ${e.message}`, 5000); }
};

function formatGiB(bytes) {
  const b = Number(bytes || 0);
  return `${(b / (1024 * 1024 * 1024)).toFixed(2)} GiB`;
}

function renderArchiveHealthReport(r) {
  if (!r) return;
  $("health-logical").textContent = formatGiB(r.logical_bytes);
  $("health-unique").textContent = formatGiB(r.unique_bytes);
  $("health-saved").textContent = formatGiB(r.hardlink_savings_bytes);
  const recEl = $("health-reclaimable");
  recEl.textContent = formatGiB(r.reclaimable_duplicate_bytes);
  recEl.classList.toggle("st-miss", Number(r.reclaimable_duplicate_bytes || 0) > 0);
  const parts = [`${r.scanned_files || 0} files scanned`];
  if (Number(r.duplicate_group_count || 0) > 0) {
    parts.push(`${r.duplicate_file_count} duplicates (${r.duplicate_group_count} group${r.duplicate_group_count === 1 ? "" : "s"})`);
  } else {
    parts.push("no duplicates");
  }
  if (Number(r.mutable_skipped_files || 0) > 0) parts.push(`${r.mutable_skipped_files} changing files skipped`);
  if (Number(r.overlay_unique_bytes || 0) > 0) parts.push(`overlays ${formatGiB(r.overlay_unique_bytes)}`);
  if (Number(r.skipped_errors || 0) > 0) parts.push(`${r.skipped_errors} skipped`);
  $("health-status-msg").textContent = parts.join(" · ");
}

function setArchiveHealthBusy(busy) {
  const scanBtn = $("btn-health-scan");
  const repairBtn = $("btn-health-repair");
  const moveBtn = $("btn-archive-move");
  if (scanBtn) scanBtn.disabled = busy;
  if (repairBtn) repairBtn.disabled = busy;
  if (moveBtn) moveBtn.disabled = busy;
}

window.scanArchiveHealth = async function () {
  setArchiveHealthBusy(true);
  $("health-status-msg").textContent = "Comparing files. This can take several minutes for large archives...";
  try {
    const report = await ipc("archive.health.scan");
    renderArchiveHealthReport(report);
    toast(
      Number(report.reclaimable_duplicate_bytes || 0) > 0
        ? `Found ${formatGiB(report.reclaimable_duplicate_bytes)} can be freed.`
        : "No duplicates to merge.",
      3500,
      "ok"
    );
  } catch (e) {
    $("health-status-msg").textContent = `Scan failed: ${e.message}`;
    toast(`Scan failed: ${e.message}`, 5000, "err");
  } finally {
    setArchiveHealthBusy(false);
  }
};

window.repairArchiveHardlinks = async function () {
  if (!confirm("Merge identical files in your archived CS2 builds?\n\nEvery file is checked with SHA-256 first. Large files that match your installed CS2 will share its copy on disk. Your installed game is not changed. This can take several minutes.")) {
    return;
  }
  setArchiveHealthBusy(true);
  $("health-status-msg").textContent = "Checking and merging files. This can take several minutes...";
  try {
    const res = await ipc("archive.health.repair");
    const errPart = Number(res.skipped_errors || 0) > 0 ? `, ${res.skipped_errors} skipped` : "";
    const msg = `Merged ${res.repaired_files || 0} file(s) (${formatGiB(res.reclaimed_bytes)} freed${errPart}).`;
    $("health-status-msg").textContent = msg;
    toast(msg, 4500, Number(res.skipped_errors || 0) > 0 ? "info" : "ok");
    const report = await ipc("archive.health.scan");
    renderArchiveHealthReport(report);
    refreshPacks().catch(() => {});
  } catch (e) {
    $("health-status-msg").textContent = `Merge failed: ${e.message}`;
    toast(`Merge failed: ${e.message}`, 5000, "err");
  } finally {
    setArchiveHealthBusy(false);
  }
};

window.moveArchiveSameVolume = async function () {
  const input = $("inp-archive-move-dst");
  const dst = input ? input.value.trim() : "";
  if (!dst) {
    toast("Enter a destination folder path.", 3500, "err");
    input?.focus();
    return;
  }
  const hintBox = $("archive-move-hint-box");
  const hintMsg = $("archive-move-hint-msg");
  const cmdEl = $("archive-move-cmd");
  hintBox.classList.add("hidden");
  setArchiveHealthBusy(true);
  try {
    const res = await ipc("archive.move_same_volume", { destination: dst });
    if (res.ok) {
      $("archive-root-label").textContent = res.destination || dst;
      if ($("cfg-archive_root")) $("cfg-archive_root").value = res.destination || dst;
      toast(`Archive moved to ${res.destination}.`, 4000, "ok");
      await refreshStatus(false).catch(() => {});
      await refreshPacks().catch(() => {});
      await refreshVault().catch(() => {});
      await refreshLedger().catch(() => {});
      return;
    }
    hintMsg.textContent = res.message || "Couldn't move the archive.";
    if (res.command_hint) {
      cmdEl.textContent = res.command_hint;
      cmdEl.classList.remove("hidden");
      $("btn-archive-move-copy").classList.remove("hidden");
    } else {
      cmdEl.textContent = "";
      cmdEl.classList.add("hidden");
      $("btn-archive-move-copy").classList.add("hidden");
    }
    hintBox.classList.remove("hidden");
    toast(res.cross_volume ? "Can't move to another drive. Copy it with the command below." : (res.message || "Couldn't move the archive."), 5000, "err");
  } catch (e) {
    toast(`Couldn't move the archive: ${e.message}`, 5000, "err");
  } finally {
    setArchiveHealthBusy(false);
  }
};

async function refreshVault() {
  try {
    const data = await ipc("vault.list");
    const items = data.items || [];
    state.vaultBulk = data.bulk_candidates || { count: 0, bytes: 0, estimated_vault_bytes: 0 };
    const chip = $("vault-count-chip");
    if (chip) chip.textContent = String(data.count || 0);
    const note = $("vault-meta-note");
    if (note) {
      const totalTxt = formatArchiveBytes(data.total_compressed_bytes || 0);
      note.textContent = items.length
        ? `${totalTxt} stored · compressed with nothing lost, about 72% of the original size`
        : "Vaulted demos are compressed with nothing lost, to about 72% of their size.";
    }
    const tbody = $("vault-list");
    if (!tbody) return;
    tbody.innerHTML = items.length
      ? items.map((v) => {
        const s = (v.status || "").toLowerCase();
        const cls = s === "kept" || s === "rendered" ? "live_ready" : s === "discarded" ? "discarded" : s === "expired" ? "expired" : "unknown";
        const sizeCell = v.exists === false ? `<span class="st-err">Missing</span>` : formatArchiveBytes(v.compressed_bytes);
        const btn = v.exists === false
          ? ""
          : `<button class="btn btn-sm" data-action="vault-restore" data-match-id="${esc(v.match_id)}">Restore</button>`;
        return `
        <tr>
          <td class="mono">${esc(v.match_id)}</td>
          <td>${esc(v.map || "unknown")}</td>
          <td class="mono">${v.protocol || "-"}</td>
          <td><span class="proto-badge ${cls}">${esc(v.status || "kept")}</span></td>
          <td class="mono">${esc(v.orig_name || "")}</td>
          <td class="mono">${sizeCell}</td>
          <td class="col-act">${btn}</td>
        </tr>`;
      }).join("")
      : `<tr><td colspan="7" class="meta-text" style="text-align:center;padding:14px;">No vaulted demos yet.</td></tr>`;
  } catch (e) {
    toast(`Vault failed: ${e.message}`, 4000, "err");
  }
}

async function openVaultBulkModal() {
  openModalEl("modal-vault-bulk");
  const summary = $("vault-bulk-summary");
  const confirmBtn = $("btn-vault-bulk-confirm");
  summary.textContent = "Checking non-highlight demos...";
  confirmBtn.disabled = true;
  try {
    const data = await ipc("vault.list");
    const bulk = data.bulk_candidates || { count: 0, bytes: 0, estimated_vault_bytes: 0 };
    state.vaultBulk = bulk;
    if (!bulk.count) {
      summary.textContent = "No demos without highlights left to vault.";
      return;
    }
    const curGb = (Number(bulk.bytes || 0) / 1e9).toFixed(2);
    const estGb = (Number(bulk.estimated_vault_bytes || 0) / 1e9).toFixed(2);
    summary.textContent = `${bulk.count} non-highlight demo${bulk.count === 1 ? "" : "s"}\nCurrent size: ${curGb} GB\nAfter vaulting: about ${estGb} GB\n\nEach compressed copy is checked against the original before the original is deleted.`;
    confirmBtn.disabled = false;
  } catch (e) {
    summary.textContent = `Error: ${e.message}`;
  }
}

async function confirmVaultBulk() {
  const btn = $("btn-vault-bulk-confirm");
  btn.disabled = true;
  try {
    const res = await ipc("vault.compress_bulk");
    const savedBytes = Math.max(0, Number(res.bytes_before || 0) - Number(res.bytes_after || 0));
    const msg = res.failed_count > 0
      ? `Vaulted ${res.vaulted_count}, failed ${res.failed_count} (${formatArchiveBytes(savedBytes)} saved).`
      : `Vaulted ${res.vaulted_count} demo${res.vaulted_count === 1 ? "" : "s"} (${formatArchiveBytes(savedBytes)} saved).`;
    toast(msg, 4500, res.failed_count > 0 ? "err" : "ok");
    closeModalEl("modal-vault-bulk");
    await refreshVault();
    await refreshLedger();
    await refreshPacks();
    if (typeof refetchHighlightsInstant === "function" && state.demosScanned > 0) refetchHighlightsInstant();
  } catch (e) {
    toast(`Vaulting failed: ${e.message}`, 5000, "err");
  } finally {
    btn.disabled = false;
  }
}

window.vaultMatchDemo = async function (matchId, demoPath, protocol, btnEl = null) {
  if (!matchId) return;
  if (btnEl) btnEl.disabled = true;
  try {
    const entry = await ipc("vault.compress", {
      match_id: matchId,
      demo_path: demoPath || null,
      protocol: Number.isFinite(Number(protocol)) ? Number(protocol) : 0,
    });
    toast(`Vaulted ${entry.orig_name || matchId} (${formatArchiveBytes(entry.compressed_bytes)}).`, 3500, "ok");
    refreshVault().catch(() => {});
    refreshLedger().catch(() => {});
    refreshPacks().catch(() => {});
    if (typeof refetchHighlightsInstant === "function" && state.demosScanned > 0) refetchHighlightsInstant();
  } catch (e) {
    toast(`Vault failed: ${e.message}`, 5000, "err");
    if (btnEl) btnEl.disabled = false;
  }
};

window.restoreVaultDemo = async function (matchId) {
  if (!matchId) return;
  try {
    const res = await ipc("vault.restore", { match_id: matchId });
    toast(`Restored ${res.restored_path}.`, 4000, "ok");
    refreshVault().catch(() => {});
    refreshLedger().catch(() => {});
    refreshPacks().catch(() => {});
    if (typeof triggerScan === "function") triggerScan().catch(() => {});
  } catch (e) {
    toast(`Couldn't restore the demo: ${e.message}`, 5000, "err");
  }
};

async function refreshLedger() {
  const rows = await ipc("ledger.list");
  $("ledger-list").innerHTML = rows.length
    ? rows.map((r) => {
      const s = (r.status || "").toLowerCase();
      const cls = s === "kept" || s === "rendered" ? "live_ready" : s === "discarded" ? "discarded" : s === "expired" ? "expired" : "unknown";
      const act = r.vault_path
        ? `<button class="btn btn-sm" data-action="vault-restore" data-match-id="${esc(r.match_id)}">Restore</button>`
        : r.dem_path
          ? `<button class="btn btn-sm" data-action="vault-ledger" data-match-id="${esc(r.match_id)}" data-demo-path="${esc(r.dem_path)}" data-protocol="${esc(r.network_protocol || 0)}">Vault</button>`
          : "";
      return `
      <tr>
        <td class="mono">${esc(r.match_id)}</td>
        <td>${esc(r.map)}</td>
        <td class="mono">${r.network_protocol || "-"}</td>
        <td><span class="proto-badge ${cls}">${esc(r.status)}</span></td>
        <td class="mono">${r.best_kills}K / ${r.best_score}</td>
        <td>${esc((r.best_tags || []).join(", "))}</td>
        <td class="col-act">${act}</td>
      </tr>`;
    }).join("")
    : `<tr><td colspan="7" class="meta-text" style="text-align:center;padding:18px;">No synced matches yet.</td></tr>`;
}

