'use strict';
/* Dialogs, settings, and updates. */

// ===========================================================================
// Dialogs
// ===========================================================================

function confirmDialog(title, text, okLabel = 'OK') {
  const dlg = $('#confirmDialog');
  $('#confirmTitle').textContent = title;
  $('#confirmText').textContent = text;
  $('#confirmOk').textContent = okLabel;
  dlg.returnValue = '';
  dlg.showModal();
  return new Promise((resolve) => {
    dlg.onclose = () => resolve(dlg.returnValue === 'ok');
  });
}

function ask(title, value = '') {
  const dlg = $('#promptDialog');
  $('#promptTitle').textContent = title;
  const input = $('#promptInput');
  input.value = value;
  dlg.returnValue = '';
  dlg.showModal();
  input.select();
  return new Promise((resolve) => {
    dlg.onclose = () => resolve(dlg.returnValue === 'ok' ? input.value.trim() : null);
  });
}

async function openSettings() {
  const form = $('#settingsForm');
  try {
    const s = await api('/api/settings');
    for (const [k, v] of Object.entries(s)) {
      const el = form.elements[k];
      if (!el) continue;
      if (el.type === 'checkbox') el.checked = !!v;
      else el.value = v;
    }
  } catch (err) {
    toast(err.message, { error: true });
  }
  $('#exePathInput').placeholder = state.status?.spotify?.exe || 'Auto-detect (%APPDATA%\\Spotify\\Spotify.exe)';
  $('#normalizeToggle').checked = P.normalize;
  checkUpdate();
  const saveAccess = await setupSettingsAccess();
  const dlg = $('#settingsDialog');
  dlg.returnValue = '';
  dlg.showModal();
  refreshStatus();
  dlg.onclose = async () => {
    if (dlg.returnValue !== 'save') return;
    const body = Object.fromEntries(new FormData(form));
    for (const el of form.querySelectorAll('input[type=checkbox][name]')) body[el.name] = el.checked;
    try {
      await api('/api/settings', { method: 'PUT', body });
      await saveAccess?.();
      toast('Settings saved');
      refreshStatus();
      // Re-run a failed Spotify search (e.g. after fixing the exe path).
      if (state.search.q && state.search.results.spotify?.error) runSearch(state.search.q);
    } catch (err) {
      toast(err.message, { error: true });
    }
  };
}

// ===========================================================================
// Updates (Updater.cs)
// ===========================================================================

let update = null; // /api/update: { current, latest, available, canInstall, page, phase, progress, error }

/** Asks whether there's a newer release. The server only goes to GitHub every few hours unless forced. */
async function checkUpdate({ force = false } = {}) {
  try {
    update = await api('/api/update' + (force ? '?check=1' : ''));
  } catch (err) {
    if (force) toast(`Couldn't check for updates: ${err.message}`, { error: true });
  }
  renderUpdate();
}

function renderUpdate() {
  const u = update;
  const btn = $('#updateBtn');
  btn.hidden = !u?.available;
  btn.disabled = u?.phase !== 'idle';
  $('#updateLabel').textContent =
    u?.phase === 'downloading' ? `Downloading… ${Math.round(u.progress * 100)}%`
    : u?.phase === 'restarting' ? 'Restarting…'
    : `Update to ${u?.latest}`;
  $('#updateStatus').textContent = !u ? ''
    : u.available ? `Maestro ${u.current}. Version ${u.latest} is available.`
    : `Maestro ${u.current}. You're up to date.`;
}

/** Downloads the newer release and restarts into it, or opens its page when this copy can't update itself. */
async function installUpdate() {
  if (!update?.available) return;
  if (!update.canInstall) return void window.open(update.page);
  const ok = await confirmDialog(
    `Update to Maestro ${update.latest}?`,
    'Maestro downloads the update, then restarts. Playback stops for a moment, and your queue is kept.',
    'Update and restart',
  );
  if (!ok) return;
  try {
    update = await api('/api/update', { method: 'POST' });
  } catch (err) {
    return toast(err.message, { error: true });
  }
  renderUpdate();
  while (update.phase === 'downloading') {
    await sleep(400);
    update = await api('/api/update').catch(() => update);
    renderUpdate();
  }
  if (update.error) toast(`Couldn't update: ${update.error}`, { error: true, ms: 8000 });
}
