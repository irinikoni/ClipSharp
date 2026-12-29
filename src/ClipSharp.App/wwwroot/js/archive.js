/* ==================== VIDEO TOOLS ==================== */
async function loadToolSizes() {
  if (state.plan) return;
  try {
    state.plan = await ipc("deps.plan");
    renderVideoTools();
    renderSetup();
  } catch { } // offline: the page falls back to rough sizes
}

function renderVideoTools() {
  const st = state.status;
  if (!st) return;
  const deps = st.deps;
  const size = (key, fallback) => `${Math.round(state.plan?.[key]?.size_mb || fallback)} MB`;
  const row = (name, about, state_, path, action) => `
    <div class="set-row">
      <span class="set-label">${name} <small>${about}</small>${path ? `<small class="path">${esc(path)}</small>` : ""}</span>
      ${state_}${action}
    </div>`;
  const tool = (key, mode, name, about, mb, again) => {
    const d = deps[key] || {};
    const label = d.installed ? again : `Install, ${size(key, mb)}`;
    return row(name, about, `<span class="${d.installed ? "good" : "meta-text"}">${d.installed ? "Installed" : "Not installed"}</span>`, d.installed ? d.path : "",
      label ? `<button class="btn btn-sm ${!d.installed && key === "blur" ? "btn-primary" : ""}" data-action="install-dep" data-mode="${mode}" ${state.depInstalling ? "disabled" : ""}>${label}</button>` : "");
  };
  $("dep-list").innerHTML =
    row("Counter-Strike 2", "The game itself.", `<span class="${st.csgo_dir ? "good" : "bad"}">${st.csgo_dir ? "Found" : "Not found"}</span>`, st.csgo_dir, `<button class="btn btn-sm" data-action="browse-csgo">Choose folder</button>`) +
    tool("blur", "blur", "FFmpeg and blur", "Makes the video and adds motion blur. The one to install.", 172, "") +
    (deps.blur.installed ? "" : tool("ffmpeg", "ffmpeg", "FFmpeg only", "Smaller download, but clips have no motion blur.", 84, "")) +
    tool("hlae", "hlae", "HLAE", "Hides the spectator bar and keeps HUD animations at normal speed. Update it after CS2 updates.", 9, "Update") +
    tool("reshade", "reshade", "ReShade", "Adds the color looks. Installs HLAE too.", 5, "Reinstall") +
    row("Video encoder", esc((st.gpu_names || []).join(", ") || "No graphics card found, so the processor does the work."), `<span>${esc(st.gpu_encoder?.label || "Processor")}</span>`, "", "");
}

window.browseCsgoDir = async function () {
  try {
    const res = await ipc("dialog.browse", { mode: "csgo" });
    if (!res?.result) return;
    $("cfg-csgo_dir_override").value = res.result;
    if (!(await saveSettings({ csgo_dir_override: res.result }))) return;
    await refreshStatus(false);
    renderHighlights();
  } catch (e) {
    toast(`Couldn't open the folder picker: ${e.message}`, 5000, "err");
  }
};

function showInstall(message, pct, error = "") {
  state.depPct = pct;
  state.depError = error;
  $("dep-install-box").classList.toggle("hidden", !state.depInstalling && !error);
  $("dep-bar").style.width = `${pct}%`;
  $("dep-progress-msg").textContent = error || message;
  renderSetup();
}

window.installDep = async function (mode) {
  if (state.depInstalling) return;
  const stop = (error) => {
    state.depInstalling = false;
    showInstall("", 0, error ? `Couldn't install it: ${error}` : "");
    renderVideoTools();
  };
  state.depInstalling = true;
  showInstall("Downloading...", 2);
  renderVideoTools();
  try {
    await ipc("deps.install", { mode });
    startPolling("depPolling", async () => {
      const p = await ipc("deps.progress");
      if (p.running) { showInstall(p.message, p.pct || 2); return; }
      stopPolling("depPolling");
      try { await refreshStatus(true); } catch { }
      stop(p.error);
      if (p.done && !p.error) toast("Installed.", 3000, "ok");
      renderHighlights();
    }, 600, (e) => stop(e?.message || "no answer"));
  } catch (e) { stop(e.message); }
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
  const row = $("sync-progress");
  const fail = (message) => {
    row.classList.add("hidden");
    toast(`Couldn't get matches from Steam: ${message}`, 7000, "err");
    triggerScan(); // still pick up what is on disk
  };
  row.classList.remove("hidden");
  $("sync-msg").textContent = "Asking Steam for new matches...";
  try {
    await ipc("sync.start", { seed_share_code: seed || null });
    startPolling("syncPolling", async () => {
      const s = await ipc("sync.status");
      if (s.running) {
        const n = s.kept + s.discarded;
        $("sync-msg").textContent = n > 0 ? `Downloading matches: ${n} checked, ${s.kept} kept` : "Asking Steam for new matches...";
        return;
      }
      stopPolling("syncPolling");
      if (s.error) { fail(s.error); return; }
      row.classList.add("hidden");
      toast(s.kept > 0 ? `${plural(s.kept, "new match", "new matches")} downloaded.` : "No new matches on Steam worth keeping.", 4000, "ok");
      triggerScan();
      refreshLedger();
    }, 600, () => row.classList.add("hidden"));
  } catch (e) { fail(e.message); }
}

/* ==================== ARCHIVE PACKS & LEDGER ==================== */
window.openCs2InSteam = () => ipc("steam.openCs2").catch((e) => toast(e.message, 4000, "err"));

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
  $("btn-archive-auto-confirm").textContent = p.base_pack_id ? "Download the missing part" : "Download the full version";
  $("archive-auto-msg").textContent = p.awaiting_confirmation
    ? `${formatArchiveBytes(p.changed_data_bytes)} to download, ${formatArchiveBytes(p.additional_disk_bytes)} more disk space.${p.base_pack_id ? `\n${formatArchiveBytes(p.reused_bytes)} is reused from a version you already have.` : ""}`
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
      $("archive-progress-row").classList.add("hidden");
      toast(`Couldn't save that version: ${e.message}`, 6000, "err");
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
      if (!p.error) $("archive-progress-row").classList.add("hidden");
      toast(p.error ? `Couldn't save that version: ${p.error}` : p.message || "Version saved.", 5000, p.error ? "err" : "ok");
      if (onComplete) await onComplete(p);
    }
  }, 600, (e) => {
    $("archive-progress-row").classList.add("hidden");
    if (onComplete) onComplete({ running: false, phase: "error", error: e?.message || "no answer" });
  });
}

async function refreshPacks() {
  const problems = [];
  const part = async (fn) => { try { await fn(); } catch (e) { problems.push(e.message); } };
  await Promise.all([part(refreshUsage), part(refreshVersions), part(refreshYears)]);
  if (problems.length) toast(`Couldn't load everything in the Archive: ${problems[0]}`, 5000, "err");
}

async function refreshUsage() {
  const u = await ipc("archive.usage");
  const pool = Number(u.pool_bytes || 0), demos = Number(u.demos_bytes || 0), free = Number(u.free_drive_bytes || 0);
  const total = Math.max(1, pool + demos + free);
  const width = (b) => `${b > 0 ? Math.max(1, (b / total) * 100) : 0}%`;
  $("usage-seg-pool").style.width = width(pool);
  $("usage-seg-demos").style.width = width(demos);
  const text = [["pool", "CS2 versions", pool], ["demos", "Demos", demos], ["free", "Free on this drive", free]];
  $("usage-meter").setAttribute("aria-label", text.map(([, l, b]) => `${l} ${formatArchiveBytes(b)}`).join(", "));
  $("archive-usage-text").innerHTML = text.map(([c, l, b]) => `<span><i class="${c}"></i>${l} <b>${formatArchiveBytes(b)}</b></span>`).join("");
}

function versionRow(name, about, status, actions, path = "") {
  return `<div class="set-row"><span class="set-label">${esc(name)} <small>${esc(about)}</small>${path ? `<small class="path">${esc(path)}</small>` : ""}</span>${status}<span class="bar-group">${actions}</span></div>`;
}
function versionDownloadButtons(name, protocol) {
  const d = `data-branch-name="${esc(name)}" data-protocol="${esc(protocol ?? 0)}"`;
  return `<button class="btn btn-sm" data-action="auto-branch" ${d}>Download</button><button class="link-btn" data-action="guided-branch" ${d}>Use Steam instead</button>`;
}
const VERSION_SAVED = `<span class="good">Saved</span>`;

async function refreshVersions() {
  const data = await ipc("archive.branches.list");
  const branches = data.branches || [];
  const del = (dir) => `<button class="btn btn-sm btn-danger" data-action="delete-build" data-csgo-dir="${esc(dir)}">Delete</button>`;
  const mine = [], others = [];
  for (const b of branches) {
    const have = b.is_live || b.installed;
    const status = b.is_live ? `<span class="good">Installed in Steam</span>` : b.installed ? VERSION_SAVED : "";
    const actions = !have ? versionDownloadButtons(b.branch_name, b.protocol) : !b.is_live && b.can_delete ? del(b.csgo_dir) : "";
    (have ? mine : others).push(versionRow(`CS2 ${b.branch_name}`, b.date || "", status, actions, have ? b.csgo_dir : ""));
  }
  const known = new Set(branches.map((b) => (b.csgo_dir || "").toLowerCase()));
  for (const a of data.archived_builds || []) {
    if (known.has((a.csgo_dir || "").toLowerCase())) continue;
    const actions = (a.source === "extra" ? `<button class="btn btn-sm" data-action="remove-extra" data-csgo-dir="${esc(a.csgo_dir)}">Remove from list</button>` : "") + (a.can_delete ? del(a.csgo_dir) : "");
    mine.push(versionRow(a.patch_version ? `CS2 ${a.patch_version}` : a.id, a.source === "extra" ? "A folder you added" : "", VERSION_SAVED, actions, a.csgo_dir));
  }
  $("branches-list").innerHTML = mine.join("") + (others.length
    ? `<details class="version-group" ${mine.length ? "" : "open"}><summary>${plural(others.length, "more version")} you can download</summary>${others.join("")}</details>`
    : mine.length ? "" : `<p class="meta-text">Steam hasn't listed any CS2 versions yet.</p>`);
}

async function refreshYears() {
  const packs = await ipc("archive.packs.list");
  $("packs-list").innerHTML = packs.map((p) => {
    const targets = p.guided_targets || [];
    const missing = targets.filter((t) => !t.installed);
    const have = p.installed || (targets.length > 0 && !missing.length);
    return versionRow(p.display_name, p.era_description, have ? VERSION_SAVED : targets.length ? "" : `<span class="meta-text">Can't be downloaded</span>`,
      have ? "" : missing.map((t) => versionDownloadButtons(t.branch_name, t.protocol)).join(""));
  }).join("");
}

window.startAutomaticBranch = async function (branchName, protocol) {
  try {
    $("archive-bar").style.width = "3%";
    $("archive-progress-msg").textContent = `Getting CS2 ${branchName} ready to download...`;
    await ipc("archive.automatic.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Couldn't download that version: ${e.message}`, 5000, "err"); }
};

window.startGuidedBranch = async function (branchName, protocol) {
  try {
    $("archive-auto-row").classList.add("hidden");
    $("archive-bar").style.width = "3%";
    $("archive-progress-msg").textContent = `Opening CS2 in Steam for ${branchName}...`;
    await ipc("archive.guided.start", { branch_name: branchName, protocol });
    startArchivePolling();
  } catch (e) { toast(`Couldn't save that version: ${e.message}`, 5000, "err"); }
};

window.deleteArchivedBuild = async function (csgoDir) {
  if (!(await askConfirm({ title: "Delete this CS2 version?", text: `${csgoDir}\nDemos from that version stop working until you download it again.`, yes: "Delete", danger: true }))) return;
  try {
    const res = await ipc("archive.build.delete", { csgo_dir: csgoDir });
    toast(`Deleted, ${formatArchiveBytes(res.reclaimed_bytes)} freed.`, 3500, "ok");
    refreshPacks();
  } catch (e) { toast(`Couldn't delete: ${e.message}`, 5000, "err"); }
};

window.removeExtraBuild = async function (csgoDir) {
  try {
    await ipc("archive.extra.remove", { path: csgoDir, delete_files: false });
    toast("Removed from the list. The folder is still on your PC.");
    refreshPacks();
  } catch (e) { toast(`Couldn't remove it: ${e.message}`, 5000, "err"); }
};

function renderArchiveHealthReport(r) {
  if (!r) return;
  const canFree = Number(r.reclaimable_duplicate_bytes || 0);
  $("health-facts").classList.remove("hidden");
  $("health-logical").textContent = formatArchiveBytes(r.logical_bytes);
  $("health-unique").textContent = formatArchiveBytes(r.unique_bytes);
  $("health-saved").textContent = formatArchiveBytes(r.hardlink_savings_bytes);
  $("health-reclaimable").textContent = formatArchiveBytes(canFree);
  $("btn-health-repair").classList.toggle("hidden", canFree <= 0);
  $("health-status-msg").textContent = canFree > 0
    ? `${plural(r.duplicate_file_count || 0, "duplicate file")} found. Merging frees ${formatArchiveBytes(canFree)}.`
    : `No duplicates in ${plural(r.scanned_files || 0, "file")}.`;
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
  $("health-status-msg").textContent = "Comparing files. This can take several minutes...";
  try {
    const report = await ipc("archive.health.scan");
    renderArchiveHealthReport(report);
  } catch (e) {
    $("health-status-msg").textContent = `Couldn't compare the files: ${e.message}`;
    toast(`Couldn't compare the files: ${e.message}`, 5000, "err");
  } finally {
    setArchiveHealthBusy(false);
  }
};

window.repairArchiveHardlinks = async function () {
  if (!(await askConfirm({
    title: "Merge duplicate files?",
    text: "Every file is checked first (SHA-256), then identical ones share one copy on disk, also with your installed CS2. The installed game isn't changed. This can take several minutes.",
    yes: "Merge",
  }))) return;
  setArchiveHealthBusy(true);
  $("health-status-msg").textContent = "Checking and merging files. This can take several minutes...";
  try {
    const res = await ipc("archive.health.repair");
    const errPart = Number(res.skipped_errors || 0) > 0 ? `, ${res.skipped_errors} skipped` : "";
    const msg = `Merged ${plural(res.repaired_files || 0, "file")}, ${formatArchiveBytes(res.reclaimed_bytes)} freed${errPart}.`;
    $("health-status-msg").textContent = msg;
    toast(msg, 4500, Number(res.skipped_errors || 0) > 0 ? "info" : "ok");
    const report = await ipc("archive.health.scan");
    renderArchiveHealthReport(report);
    refreshPacks().catch(() => {});
  } catch (e) {
    $("health-status-msg").textContent = `Couldn't merge the files: ${e.message}`;
    toast(`Couldn't merge the files: ${e.message}`, 5000, "err");
  } finally {
    setArchiveHealthBusy(false);
  }
};

window.moveArchiveSameVolume = async function () {
  const input = $("inp-archive-move-dst");
  const dst = input ? input.value.trim() : "";
  if (!dst) {
    toast("Choose a new folder first.", 3500, "err");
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
      $("btn-archive-move-copy").classList.remove("hidden");
    } else {
      cmdEl.textContent = "";
      $("btn-archive-move-copy").classList.add("hidden");
    }
    hintBox.classList.remove("hidden");
    toast(res.cross_volume ? "That's another drive. Use the command shown to copy it there." : (res.message || "Couldn't move the archive."), 5000, "err");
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
    $("btn-vault-bulk").disabled = !data.bulk_candidates?.count;
    $("vault-meta-note").textContent = items.length
      ? `${plural(items.length, "demo")}, ${formatArchiveBytes(data.total_compressed_bytes || 0)}. Restore one to make clips from it.`
      : "Compressing saves about a quarter of the space and loses nothing. You can restore a demo at any time.";
    $("vault-table").classList.toggle("hidden", !items.length);
    $("vault-list").innerHTML = items.map((v) => `
      <tr>
        <td class="mono">${esc(v.match_id)}</td>
        <td>${esc(mapName(v.map))}</td>
        <td class="num">${v.exists === false ? `<span class="bad">File missing</span>` : formatArchiveBytes(v.compressed_bytes)}</td>
        <td class="num">${v.exists === false ? "" : `<button class="btn btn-sm" data-action="vault-restore" data-match-id="${esc(v.match_id)}">Restore</button>`}</td>
      </tr>`).join("");
  } catch (e) {
    toast(`Couldn't load compressed demos: ${e.message}`, 4000, "err");
  }
}

function mapName(map) {
  const m = String(map || "").replace(/^(de|cs)_/, "");
  return m === "dust2" ? "Dust II" : m ? m[0].toUpperCase() + m.slice(1) : "Unknown map";
}

async function compressPlainDemos() {
  const btn = $("btn-vault-bulk");
  btn.disabled = true;
  try {
    const bulk = (await ipc("vault.list")).bulk_candidates || { count: 0 };
    if (!bulk.count) { toast("Every demo without highlights is already compressed."); return; }
    const saves = Math.max(0, Number(bulk.bytes || 0) - Number(bulk.estimated_vault_bytes || 0));
    if (!(await askConfirm({
      title: `Compress ${plural(bulk.count, "demo")}?`,
      text: `These have no highlights. Compressing frees about ${formatArchiveBytes(saves)}. Each copy is checked before the original is removed, and you can restore it later.`,
      yes: "Compress",
    }))) return;
    toast("Compressing. This can take a few minutes.", 6000);
    const res = await ipc("vault.compress_bulk");
    const saved = Math.max(0, Number(res.bytes_before || 0) - Number(res.bytes_after || 0));
    toast(`${plural(res.vaulted_count, "demo")} compressed, ${formatArchiveBytes(saved)} freed.${res.failed_count > 0 ? ` ${res.failed_count} failed.` : ""}`, 5000, res.failed_count > 0 ? "err" : "ok");
    afterDemoChange();
  } catch (e) {
    toast(`Couldn't compress the demos: ${e.message}`, 5000, "err");
  } finally {
    btn.disabled = false;
  }
}

function afterDemoChange() {
  refreshVault();
  refreshLedger();
  refreshPacks();
  if (state.demosScanned > 0) refetchHighlightsInstant();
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
    toast(`Demo compressed to ${formatArchiveBytes(entry.compressed_bytes)}. Restore it in the Archive when you need it.`, 5000, "ok");
    afterDemoChange();
  } catch (e) {
    toast(`Couldn't compress the demo: ${e.message}`, 5000, "err");
    if (btnEl) btnEl.disabled = false;
  }
};

window.restoreVaultDemo = async function (matchId) {
  if (!matchId) return;
  try {
    await ipc("vault.restore", { match_id: matchId });
    toast("Demo restored.", 4000, "ok");
    afterDemoChange();
    triggerScan();
  } catch (e) {
    toast(`Couldn't restore the demo: ${e.message}`, 5000, "err");
  }
};

const DEMO_STATUS = {
  kept: ["Kept", "good"], rendered: ["Kept, clip made", "good"], discarded: ["Not kept, no highlight", "meta-text"], expired: ["Gone from Steam", "meta-text"],
};

async function refreshLedger() {
  let rows;
  try {
    rows = await ipc("ledger.list");
  } catch (e) {
    toast(`Couldn't load your matches: ${e.message}`, 4000, "err");
    return;
  }
  $("ledger-list").innerHTML = rows.length
    ? rows.map((r) => {
      const [word, cls] = r.vault_path ? ["Compressed", "good"] : DEMO_STATUS[(r.status || "").toLowerCase()] || [r.status || "Unknown", "meta-text"];
      const act = r.vault_path
        ? `<button class="btn btn-sm" data-action="vault-restore" data-match-id="${esc(r.match_id)}">Restore</button>`
        : r.dem_path
          ? `<button class="btn btn-sm" data-action="vault-ledger" data-match-id="${esc(r.match_id)}" data-demo-path="${esc(r.dem_path)}" data-protocol="${esc(r.network_protocol || 0)}">Compress</button>`
          : "";
      const best = r.best_kills > 0 ? [r.best_kills >= 5 ? "Ace" : plural(r.best_kills, "kill"), ...(r.best_tags || []).map(tagText)].join(", ") : "";
      return `
      <tr>
        <td class="mono">${esc(r.match_id)}</td>
        <td>${esc(mapName(r.map))}</td>
        <td>${esc(best)}</td>
        <td><span class="${cls}">${esc(word)}</span></td>
        <td class="num">${act}</td>
      </tr>`;
    }).join("")
    : `<tr><td colspan="5" class="meta-text">No matches yet.</td></tr>`;
}
