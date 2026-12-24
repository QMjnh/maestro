'use strict';
/* Drawing what every view shares: the player bar, the sidebar, track rows, and the context menu. */

// ===========================================================================
// Rendering — player bar & now playing
// ===========================================================================

function setNote(text) {
  $('#npNote').innerHTML = text ? icon('info', 16) + `<span>${esc(text)}</span>` : '';
}

function renderPlayer() {
  const item = current();
  const src = item?.source || '';
  $('.player').className = 'player ' + src;
  $('#plTitle').textContent = item?.title || '';
  $('#plArtist').textContent = item?.artist || '';
  const art = $('#plArt');
  if (item?.art) art.src = item.art;
  else art.removeAttribute('src');
  $('#sourceChip').innerHTML = item ? sourceBadge(item.source) : '';

  const playBtn = $('#btnPlay');
  setIcon(playBtn, P.playing ? 'pause' : 'play');
  playBtn.classList.toggle('loading', P.loading);
  $('#btnShuffle').classList.toggle('on', P.shuffle);
  $('#btnRepeat').classList.toggle('on', P.repeat !== 'off');
  setIcon($('#btnRepeat'), P.repeat === 'one' ? 'repeatOne' : 'repeat');
  $('#btnRepeat').title = { off: 'Repeat: off', all: 'Repeat: all', one: 'Repeat: one' }[P.repeat];
  $('#btnPrev').disabled = $('#btnNext').disabled = !P.queue.length;

  // Now-playing panel
  const np = $('#nowPlaying');
  np.className = 'nowplaying ' + (P.engine === 'youtube' && !ytPage.active ? 'youtube' : item ? 'art' : '');
  const npArt = $('#npArt');
  if (!item?.art) npArt.removeAttribute('src');
  else if (npArt.getAttribute('src') !== item.art) npArt.src = item.art;
  $('#npTitle').textContent = item?.title || '';
  $('#npArtist').textContent = item?.artist || '';
  syncFavoriteButtons();
  const upcoming = P.queue.slice(P.index + 1, P.index + 4);
  $('#npNext').innerHTML = upcoming.length
    ? `<div class="list-label">${upcoming[0].auto ? 'Next up · Autoplay' : 'Next up'}</div><ul class="tracks">${upcoming.map((e, k) => trackRow(e, { ctx: 'queue', index: P.index + 1 + k, compact: true, actions: false, badge: false })).join('')}</ul>`
    : radio.busy
      ? '<div class="list-label">Finding recommendations…</div>'
      : '';

  if (window.chrome?.webview) {
    window.chrome.webview.postMessage({
      media: item
        ? {
            status: P.playing || P.loading ? 'playing' : 'paused',
            title: item.title || '',
            artist: item.artist || '',
            art: item.art || '',
            hasQueue: P.queue.length > 0,
          }
        : { status: 'closed', hasQueue: false },
    });
  } else if (item && 'mediaSession' in navigator) {
    navigator.mediaSession.metadata = new MediaMetadata({
      title: item.title,
      artist: item.artist,
      artwork: item.art ? [{ src: item.art, sizes: '512x512' }] : [],
    });
  }
  document.title = item && P.playing ? `${item.title} · ${item.artist} — Maestro` : 'Maestro';
  renderProgress();
  renderVolume();
}

function livePosition() {
  if (P.engine === 'youtube' && ytp()?.getCurrentTime && P.loaded) return ytp().getCurrentTime() * 1000;
  if (P.engine === 'spotify' && P.playing) return P.position + (performance.now() - sp.lastSync);
  return P.position;
}

let dragging = null;
function renderProgress() {
  const pos = dragging?.el === $('#progress') ? dragging.value * P.duration : Math.min(livePosition(), P.duration || Infinity);
  if (P.engine === 'youtube' && ytp()?.getDuration) P.duration = ytp().getDuration() * 1000 || P.duration;
  const pct = P.duration ? Math.min(100, (pos / P.duration) * 100) : 0;
  $('#progressFill').style.width = pct + '%';
  $('#timeCur').textContent = fmt(pos);
  $('#timeDur').textContent = fmt(P.duration);
}

function renderVolume() {
  $('#volumeFill').style.width = (P.muted ? 0 : P.volume) + '%';
  setIcon($('#btnMute'), P.muted || P.volume === 0 ? 'mute' : 'volume');
}

// ===========================================================================
// Rendering — sidebar
// ===========================================================================

function renderSidebar() {
  for (const b of $$('.nav-item[data-view]')) b.classList.toggle('active', state.view.name === b.dataset.view);
  $('#queueCount').textContent = P.queue.length || '';
  $('#favoritesCount').textContent = state.favorites?.length || '';
  const nav = $('#playlistNav');
  nav.innerHTML = state.playlists.length
    ? state.playlists
        .map(
          (p) => `<li><button data-pl="${esc(p.id)}" class="${state.view.name === 'playlist' && state.view.id === p.id ? 'active' : ''}">
            <span class="name">${esc(p.name)}</span><span class="n">${p.items.length}</span></button></li>`,
        )
        .join('')
    : '<li class="empty">No playlists yet</li>';
  renderStatus();
}

function spotifyStatusText() {
  const s = state.status?.spotify;
  if (!s) return ['', 'Spotify: checking…'];
  if (!s.supported) return ['warn', 'Spotify control needs Windows'];
  if (s.connected) return ['ok', 'Spotify connected'];
  if (s.needsLogin) return ['warn clickable', 'Log in to Spotify'];
  if (s.needsRestart) return ['warn clickable', 'Spotify needs a restart — fix'];
  if (s.exe) return ['', 'Spotify opens when needed'];
  return ['warn', 'Spotify app not found'];
}

function renderStatus() {
  const [cls, text] = spotifyStatusText();
  for (const el of [$('#spotifyStatus'), $('#settingsSpotifyStatus')]) {
    el.className = 'status ' + cls;
    el.textContent = text;
  }
  const auto = state.status?.spotify?.autostart;
  const box = $('#autostartToggle');
  box.checked = !!auto?.enabled;
  box.disabled = !auto?.exists;
  box.closest('label').title = auto?.exists ? '' : "Turn on “Open Spotify automatically” in Spotify's settings first.";
}

/** Close and reopen Spotify with Maestro support. Asks first. */
async function restartSpotify() {
  const ok = await confirmDialog(
    'Restart Spotify?',
    'Spotify is open without Maestro support. Maestro will close it and reopen it minimized so it can connect. Anything playing in Spotify will stop.',
    'Restart Spotify',
  );
  if (!ok) return false;
  toast('Restarting Spotify…');
  try {
    state.status = { ...state.status, spotify: await api('/api/spotify/restart', { method: 'POST' }) };
    renderStatus();
    toast('Spotify connected');
    return true;
  } catch (err) {
    toast(err.message, { error: true, ms: 6000 });
    refreshStatus();
    return false;
  }
}

async function refreshStatus() {
  try {
    state.status = await api('/api/status');
  } catch {
    state.status = null;
  }
  renderStatus();
  if (state.status?.spotify?.connected && !spotifyHomeDone) loadSpotifyHome();
}

// ===========================================================================
// Rendering — track rows
// ===========================================================================

/**
 * ctx: 'results' | 'queue' | 'playlist' | 'favorites' — decides what clicking does.
 * index: position in the list being rendered.
 */
function trackRow(item, { ctx, index, compact = false, actions = true, numbered = false, badge = true }) {
  const cur = current();
  const isCurrent = ctx === 'queue' ? index === P.index : cur && cur.source === item.source && cur.id === item.id;
  const remove = ctx === 'queue' || ctx === 'playlist';
  return `<li class="track ${item.source}${isCurrent ? ' current' : ''}${compact || !numbered ? ' compact' : ''}"
      data-ctx="${ctx}" data-index="${index}" draggable="true" tabindex="-1">
    ${numbered && !compact ? `<span class="num">${index + 1}</span>` : ''}
    <img class="art" src="${esc(item.art)}" alt="" loading="lazy" />
    <div class="meta"><div class="t-title" title="${esc(item.title)}">${esc(item.title)}</div><div class="t-artist">${esc(item.artist)}</div></div>
    ${badge ? sourceBadge(item.source) : '<span></span>'}
    <span class="dur">${item.duration ? fmt(item.duration) : ''}</span>
    <div class="row-actions">${
      actions
        ? `<button class="icon-btn small" data-act="play" title="Play">${icon('play', 16)}</button>
           ${ctx !== 'queue' ? `<button class="icon-btn small" data-act="queue" title="Add to queue">${icon('addQueue', 16)}</button>` : ''}
           <button class="icon-btn small toggle${isFavorite(item) ? ' on' : ''}" data-act="favorite" title="${isFavorite(item) ? 'Remove from favorites' : 'Add to favorites'}" aria-label="${isFavorite(item) ? 'Remove from favorites' : 'Add to favorites'}" aria-pressed="${isFavorite(item)}" ${!state.favorites || favoritePending.has(trackKey(item)) ? 'disabled' : ''}>${icon(isFavorite(item) ? 'heartFilled' : 'heart', 16)}</button>
           ${remove ? `<button class="icon-btn small" data-act="remove" title="Remove">${icon('close', 16)}</button>` : ''}
           <button class="icon-btn small" data-act="more" title="More">${icon('more', 16)}</button>`
        : ''
    }</div>
  </li>`;
}

/** Resolve a rendered row back to its item (and the list it lives in). */
function rowContext(row) {
  const ctx = row.dataset.ctx;
  const index = +row.dataset.index;
  let list = [];
  if (ctx === 'queue') list = P.queue;
  else if (ctx === 'playlist') list = state.playlists.find((p) => p.id === state.view.id)?.items || [];
  else if (ctx === 'favorites') list = state.favorites || [];
  else if (ctx === 'results') list = resultList(row.dataset.list || row.closest('[data-list]')?.dataset.list);
  return { ctx, index, list, item: list[index] };
}

function resultList(name) {
  if (name === 'resolved') return state.search.resolved?.items || [];
  if (name === 'collection') return state.collection?.items || [];
  if (name?.startsWith('home:')) return homeSongs(name.slice(5));
  return state.search.results[name] || [];
}

function onRowActivate(row, act) {
  const { ctx, index, list, item } = rowContext(row);
  if (!item) return;
  if (act === 'play') {
    if (ctx === 'queue') playIndex(index);
    else if (ctx === 'playlist' || ctx === 'favorites' || list === state.collection?.items) playList(list, index);
    else playNow([item]);
  } else if (act === 'queue') {
    addToQueue([item]);
    toast(`Added “${item.title}” to queue`);
  } else if (act === 'favorite') {
    toggleFavorite(item);
  } else if (act === 'remove') {
    if (ctx === 'queue') removeFromQueue(index);
    else if (ctx === 'playlist') {
      const pl = state.playlists.find((p) => p.id === state.view.id);
      savePlaylist({ ...pl, items: pl.items.filter((_, i) => i !== index) });
    }
  } else if (act === 'more') {
    const btn = row.querySelector('[data-act="more"]');
    openTrackMenu(btn.getBoundingClientRect(), { ctx, index, item });
  }
}

// ===========================================================================
// Context menu
// ===========================================================================

function openMenu(rect, entries) {
  const menu = $('#menu');
  menu.innerHTML = entries
    .map((e, i) =>
      e === '-'
        ? '<hr>'
        : e.label && !e.run
          ? `<div class="label">${esc(e.label)}</div>`
          : `<button role="${e.checked === undefined ? 'menuitem' : 'menuitemradio'}" ${e.checked === undefined ? '' : `aria-checked="${e.checked}"`} data-i="${i}" ${e.disabled ? 'disabled' : ''}>${e.checked === undefined ? '' : `<span class="check">${e.checked ? icon('check', 14) : ''}</span>`}${e.desc ? `<span class="menu-text"><span>${esc(e.text)}</span><span class="menu-desc">${esc(e.desc)}</span></span>` : esc(e.text)}</button>`,
    )
    .join('');
  menu.hidden = false;
  const { innerWidth: W, innerHeight: H } = window;
  const mw = menu.offsetWidth;
  const mh = menu.offsetHeight;
  menu.style.left = Math.max(8, Math.min(rect.left, W - mw - 8)) + 'px';
  menu.style.top = (rect.bottom + mh + 8 > H ? Math.max(8, rect.top - mh - 4) : rect.bottom + 4) + 'px';
  menu.onclick = (ev) => {
    const b = ev.target.closest('button[data-i]');
    if (!b || b.disabled) return;
    closeMenu();
    Promise.resolve().then(() => entries[+b.dataset.i].run()).catch((err) => toast(err.message, { error: true }));
  };
  menu.setAttribute('role', 'menu');
  menu.querySelector('button:not(:disabled)')?.focus();
}
function closeMenu() {
  $('#menu').hidden = true;
}

function openTrackMenu(rect, { ctx, index, item }) {
  const entries = [
    { text: 'Play next', run: () => (addToQueue([item], { playNext: true }), toast('Playing next')) },
    { text: 'Add to queue', run: () => (addToQueue([item]), toast('Added to queue')) },
    '-',
    ...saveTrackEntries(item, ctx),
    '-',
    {
      text: { spotify: 'Open in Spotify', youtube: 'Open on YouTube', soundcloud: 'Open on SoundCloud' }[item.source] || 'Open',
      run: () => window.open(itemLink(item), '_blank'),
    },
    { text: 'Copy link', run: () => navigator.clipboard.writeText(itemLink(item)).then(() => toast('Link copied')) },
  ];
  if (ctx === 'queue') entries.splice(0, 2, { text: 'Remove from queue', run: () => removeFromQueue(index) });
  openMenu(rect, entries);
}
