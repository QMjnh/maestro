'use strict';
/* Maestro — one queue, three engines (YouTube iframe or youtube.com page + Spotify desktop + SoundCloud widget).
   Loads last of the player UI: wires up the page and starts it. agent.js and chat.js build on top. */

// ===========================================================================
// Drag and drop (reorder + drop on sidebar playlists)
// ===========================================================================

let drag = null;

function setupDragAndDrop() {
  const main = $('#main');

  document.addEventListener('dragstart', (e) => {
    const row = e.target.closest?.(TRACK_EL);
    if (!row) return;
    const { ctx, index, item } = rowContext(row);
    if (!item) return;
    drag = { ctx, index, item, row };
    row.classList.add('dragging');
    e.dataTransfer.effectAllowed = 'copyMove';
    e.dataTransfer.setData('text/plain', item.title);
  });
  document.addEventListener('dragend', () => {
    drag?.row.classList.remove('dragging');
    $$('.drop-before, .drop-after, .drop').forEach((el) => el.classList.remove('drop-before', 'drop-after', 'drop'));
    drag = null;
  });

  const clearMarks = () => $$('.drop-before, .drop-after').forEach((el) => el.classList.remove('drop-before', 'drop-after'));
  const target = (e) => {
    const row = e.target.closest('.sortable .track');
    if (!row || !drag || row.dataset.ctx !== drag.ctx || drag.ctx === 'results') return null;
    const r = row.getBoundingClientRect();
    return { row, after: e.clientY > r.top + r.height / 2 };
  };
  main.addEventListener('dragover', (e) => {
    const t = target(e);
    clearMarks();
    if (!t) return;
    e.preventDefault();
    t.row.classList.add(t.after ? 'drop-after' : 'drop-before');
  });
  main.addEventListener('drop', (e) => {
    const t = target(e);
    clearMarks();
    if (!t) return;
    e.preventDefault();
    const from = drag.index;
    let to = +t.row.dataset.index + (t.after ? 1 : 0);
    if (to > from) to--;
    if (drag.ctx === 'queue') moveInQueue(from, to);
    else if (drag.ctx === 'playlist') {
      const pl = state.playlists.find((p) => p.id === state.view.id);
      const items = pl.items.slice();
      const [it] = items.splice(from, 1);
      items.splice(to, 0, it);
      savePlaylist({ ...pl, items });
    }
  });

  const nav = $('#playlistNav');
  nav.addEventListener('dragover', (e) => {
    const b = e.target.closest('button[data-pl]');
    $$('.drop', nav).forEach((el) => el !== b && el.classList.remove('drop'));
    if (!b || !drag) return;
    e.preventDefault();
    b.classList.add('drop');
  });
  nav.addEventListener('dragleave', (e) => e.target.closest?.('button[data-pl]')?.classList.remove('drop'));
  nav.addEventListener('drop', (e) => {
    const b = e.target.closest('button[data-pl]');
    if (!b || !drag) return;
    e.preventDefault();
    b.classList.remove('drop');
    const pl = state.playlists.find((p) => p.id === b.dataset.pl);
    if (pl) addToPlaylist(pl, [drag.item]);
  });
}

// ===========================================================================
// Wiring
// ===========================================================================

function setupBar(el, { onSeek, onInput }) {
  const valueAt = (e) => {
    const r = el.getBoundingClientRect();
    return Math.max(0, Math.min(1, (e.clientX - r.left) / r.width));
  };
  el.addEventListener('pointerdown', (e) => {
    el.setPointerCapture(e.pointerId);
    dragging = { el, value: valueAt(e) };
    onInput?.(dragging.value);
    renderProgress();
  });
  el.addEventListener('pointermove', (e) => {
    if (dragging?.el !== el) return;
    dragging.value = valueAt(e);
    onInput?.(dragging.value);
    renderProgress();
  });
  el.addEventListener('pointerup', (e) => {
    if (dragging?.el !== el) return;
    const v = valueAt(e);
    dragging = null;
    onSeek(v);
  });
}

function wire() {
  hydrateIcons();

  // Sidebar
  $('.sidebar').addEventListener('click', (e) => {
    const nav = e.target.closest('[data-view]');
    if (nav) return go({ name: nav.dataset.view });
    const pl = e.target.closest('[data-pl]');
    if (pl) return go({ name: 'playlist', id: pl.dataset.pl });
  });
  $('#newPlaylist').onclick = async () => {
    const pl = await createPlaylist();
    if (pl) go({ name: 'playlist', id: pl.id });
  };
  $('#openSettings').onclick = openSettings;
  $('#updateBtn').onclick = installUpdate;
  $('#updateCheck').onclick = () => checkUpdate({ force: true });
  $('#spotifyStatus').onclick = () => {
    const s = state.status?.spotify;
    if (s?.needsRestart) restartSpotify();
    else if (s?.needsLogin) api('/api/spotify/show', { method: 'POST' }).catch((err) => toast(err.message, { error: true }));
  };
  $('#restartSpotify').onclick = restartSpotify;
  $('#normalizeToggle').onchange = (e) => {
    P.normalize = e.target.checked;
    syncNormalizer();
    persist();
  };
  $('#autostartToggle').onchange = async (e) => {
    try {
      const autostart = await api('/api/spotify/autostart', { method: 'POST', body: { enable: e.target.checked } });
      state.status.spotify.autostart = autostart;
      toast(autostart.enabled ? 'Spotify will start with Maestro support from now on' : 'Spotify startup entry restored');
    } catch (err) {
      toast(err.message, { error: true });
    }
    renderStatus();
  };
  for (const b of $$('[data-close]')) b.onclick = () => b.closest('dialog').close('cancel');

  // Player bar
  $('#btnPlay').onclick = togglePlay;
  $('#btnNext').onclick = () => next();
  $('#btnPrev').onclick = prev;
  $('#btnShuffle').onclick = toggleShuffle;
  $('#btnRepeat').onclick = cycleRepeat;
  $('#btnMute').onclick = toggleMute;
  for (const btn of $$('[data-favorite-current]')) btn.onclick = () => toggleFavorite(current());
  for (const btn of $$('[data-save-current]')) btn.onclick = () => {
    const item = current();
    if (item) openMenu(btn.getBoundingClientRect(), saveTrackEntries(item));
  };
  setupBar($('#progress'), { onSeek: (v) => seek(v * P.duration) });
  setupBar($('#volume'), { onSeek: (v) => setVolume(v * 100), onInput: (v) => setVolume(v * 100) });

  // Main area (delegated)
  const main = $('#main');
  let debounce;
  main.addEventListener('input', (e) => {
    if (e.target.id !== 'q') return;
    clearTimeout(debounce);
    const q = e.target.value;
    // Links resolve right away on paste; text searches wait for a pause in typing.
    debounce = setTimeout(() => runSearch(q), looksLikeUrl(q) ? 0 : 450);
  });
  main.addEventListener('submit', (e) => {
    if (e.target.id !== 'searchForm') return;
    e.preventDefault();
    clearTimeout(debounce);
    runSearch($('#q').value);
  });
  main.addEventListener('click', (e) => {
    const f = e.target.closest('#filter [data-f]');
    if (f) {
      state.search.filter = f.dataset.f;
      $$('#filter button').forEach((b) => b.classList.toggle('on', b === f));
      if (state.search.q && !state.search.resolved) runSearch(state.search.q);
      else renderSearchBody();
      return;
    }
    if (e.target.closest('#homeRefresh')) return loadHome({ force: true });
    const arrow = e.target.closest('[data-shelf-scroll]');
    if (arrow) {
      const row = $('.shelf-row', arrow.closest('.shelf'));
      return row.scrollBy({ left: +arrow.dataset.shelfScroll * row.clientWidth * 0.9, behavior: 'smooth' });
    }
    const card = e.target.closest('[data-card]');
    if (card) return activateCard(card, !!e.target.closest('[data-card-play]'));
    const song = e.target.closest('.song-card');
    if (song) return onRowActivate(song, 'play');
    if (e.target.closest('[data-open-settings]')) return openSettings();
    if (e.target.closest('[data-restart-spotify]')) {
      return restartSpotify().then((ok) => ok && state.search.q && runSearch(state.search.q));
    }
    const act = e.target.closest('[data-act]');
    const row = e.target.closest('.track');
    if (act && row) return onRowActivate(row, act.dataset.act);
  });
  main.addEventListener('dblclick', (e) => {
    const row = e.target.closest('.track');
    if (row && !e.target.closest('[data-act]')) onRowActivate(row, 'play');
  });
  main.addEventListener('scroll', (e) => e.target.classList?.contains('shelf-row') && syncShelfArrows(e.target), true);
  main.addEventListener('contextmenu', (e) => {
    const row = e.target.closest(TRACK_EL);
    if (!row) return;
    e.preventDefault();
    const { ctx, index, item } = rowContext(row);
    if (item) openTrackMenu({ left: e.clientX, top: e.clientY, bottom: e.clientY }, { ctx, index, item });
  });

  // "Next up" in the now-playing panel
  $('#npNext').addEventListener('dblclick', (e) => {
    const row = e.target.closest('.track');
    if (row) playIndex(+row.dataset.index);
  });

  document.addEventListener('pointerdown', (e) => {
    if (!e.target.closest('#menu')) closeMenu();
  });
  window.addEventListener('blur', closeMenu);
  window.addEventListener('resize', () => {
    closeMenu();
    $$('.shelf-row').forEach(syncShelfArrows);
  });

  // Keyboard
  document.addEventListener('keydown', (e) => {
    const typing = e.target.closest('input, textarea, [contenteditable]');
    if (e.key === 'Escape') closeMenu();
    if (typing) return;
    if (e.code === 'Space' && !e.target.closest('button')) {
      e.preventDefault();
      togglePlay();
    } else if (e.key === 'ArrowRight' && (e.ctrlKey || e.metaKey)) next();
    else if (e.key === 'ArrowLeft' && (e.ctrlKey || e.metaKey)) prev();
    else if (e.key === 'ArrowRight' && e.shiftKey) seek(livePosition() + 10000);
    else if (e.key === 'ArrowLeft' && e.shiftKey) seek(livePosition() - 10000);
    else if (e.key === '/' || (e.key === 'k' && (e.ctrlKey || e.metaKey))) {
      e.preventDefault();
      if (state.view.name !== 'search') go({ name: 'search' });
      $('#q')?.focus();
      $('#q')?.select();
    }
  });

  // Hardware media keys / Windows media overlay (MediaControls.cs), unified across all three sources.
  window.chrome?.webview?.addEventListener('message', (e) => {
    const cmd = e.data?.mediaCommand;
    if (!cmd) return;
    if (cmd === 'toggle') {
      togglePlay();
    } else if (cmd === 'play') {
      if (!P.playing && !P.loading) togglePlay();
    } else if (cmd === 'pause' || cmd === 'stop') {
      if (P.playing || P.loading) pausePlayback();
    } else if (cmd === 'next') {
      next();
    } else if (cmd === 'prev') {
      prev();
    }
  });

  // Fallback hardware media keys when running outside Maestro's WebView2 shell.
  if (!window.chrome?.webview && 'mediaSession' in navigator) {
    navigator.mediaSession.setActionHandler('play', () => !P.playing && !P.loading && togglePlay());
    navigator.mediaSession.setActionHandler('pause', () => (P.playing || P.loading) && pausePlayback());
    navigator.mediaSession.setActionHandler('nexttrack', () => next());
    navigator.mediaSession.setActionHandler('previoustrack', prev);
  }

  setupDragAndDrop();
}

// ===========================================================================
// Boot
// ===========================================================================

function boot() {
  wire();
  // Carry over what an older version kept in localStorage. It stays there too, so going back to that version works.
  if (legacy.player) persist();
  if (legacy.listens) saveListens(() => listens);
  loadYouTube();
  loadSoundCloud();
  renderAll();
  renderMain();
  loadFavorites();
  loadPlaylists().then(() => loadHome());
  refreshStatus().then(paintHome);
  setTimeout(checkUpdate, 5000);
  setInterval(checkUpdate, 60 * 60 * 1000);
  setInterval(() => {
    if (P.engine !== 'spotify') {
      refreshStatus();
      if (P.playing) pauseSpotifyQuiet(true);
    }
  }, 15000);
  setInterval(() => {
    if (P.loaded && !dragging) renderProgress();
    countListen();
  }, 250);

  // Restore the last track (cued, not playing).
  if (current()?.source === 'youtube' || current()?.source === 'soundcloud') playIndex(P.index, { autoplay: false });

  // Deep link: /?q=some+song
  const q = new URLSearchParams(location.search).get('q');
  if (q) {
    go({ name: 'search' });
    $('#q').value = q;
    runSearch(q);
  }
}

boot();
