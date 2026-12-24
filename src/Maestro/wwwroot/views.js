'use strict';
/* The main area: switching views, and the queue, favorites, and playlist views. home.js and search.js draw theirs. */

// ===========================================================================
// Rendering — main views
// ===========================================================================

const TRACK_EL = '.track, .song-card';

function go(view) {
  state.view = view;
  renderSidebar();
  renderMain();
  $('#main').scrollTop = 0;
  if (view.name === 'home') loadHome();
}

function renderMain() {
  const v = state.view;
  if (v.name === 'home') renderHomeView();
  else if (v.name === 'queue') renderQueueView();
  else if (v.name === 'playlist') renderPlaylistView();
  else if (v.name === 'favorites') renderFavoritesView();
  else if (v.name === 'collection') renderCollectionView();
  else renderSearchView();
}

function renderAll() {
  renderSidebar();
  renderPlayer();
  // Avoid wiping the search box while typing, or the home page's scroll positions.
  if (!['search', 'home', 'collection'].includes(state.view.name)) renderMain();
  else for (const row of $$(`#main :is(${TRACK_EL})`)) row.classList.toggle('current', isRowCurrent(row));
}

function isRowCurrent(row) {
  const { item } = rowContext(row);
  const cur = current();
  return !!(item && cur && cur.source === item.source && cur.id === item.id);
}

// ---- queue ------------------------------------------------------------------

function renderQueueView() {
  const cur = current();
  const after = P.queue.slice(P.index + 1);
  const before = P.queue.slice(0, Math.max(0, P.index));
  $('#main').innerHTML = `
    <div class="view-head">
      <h1>Queue</h1>
      <div class="sub">${P.queue.length} tracks · ${totalDuration(P.queue)} · ${sourceSummary(P.queue)}</div>
      <div class="actions">
        <button class="btn ghost" id="qSave" ${P.queue.length ? '' : 'disabled'}>Save as playlist</button>
        <button class="btn ghost danger" id="qClear" ${P.queue.length > 1 ? '' : 'disabled'}>Clear queue</button>
        <div class="autoplay-pick" title="When your queue runs out, keep playing recommendations">
          <span>Autoplay</span>
          <div class="seg" id="autoplayMode">
            ${['off', 'same', 'both'].map((m) => `<button data-m="${m}" class="${P.autoplay === m ? 'on' : ''}">${{ off: 'Off', same: 'Same app', both: 'All apps' }[m]}</button>`).join('')}
          </div>
        </div>
      </div>
      ${P.autoplay !== 'off' && P.repeat === 'all' ? '<div class="sub">Autoplay is paused while Repeat all is on.</div>' : ''}
    </div>
    <div class="view-body">
      ${
        !P.queue.length
          ? '<div class="placeholder">Your queue is empty. Add songs from Search or a playlist.</div>'
          : `${cur ? `<div class="list-label">Now playing</div><ul class="tracks sortable">${trackRow(cur, { ctx: 'queue', index: P.index })}</ul>` : ''}
             ${upcomingGroups(after)}
             ${radio.busy ? '<div class="list-label">Finding recommendations…</div>' : ''}
             ${before.length ? `<div class="list-label">Played</div><ul class="tracks sortable">${before.map((e, k) => trackRow(e, { ctx: 'queue', index: k })).join('')}</ul>` : ''}`
      }
    </div>`;
  $('#qSave').onclick = () => createPlaylist(P.queue);
  $('#qClear').onclick = clearQueue;
  for (const b of $$('#autoplayMode button')) b.onclick = () => setAutoplay(b.dataset.m);
}

/** Upcoming tracks, split into runs of your picks ("Next up") and autoplay's ("Autoplay"). */
function upcomingGroups(after) {
  const groups = [];
  after.forEach((e, k) => {
    const auto = !!e.auto;
    if (!groups.length || groups.at(-1).auto !== auto) groups.push({ auto, rows: [] });
    groups.at(-1).rows.push(trackRow(e, { ctx: 'queue', index: P.index + 1 + k }));
  });
  return groups
    .map((g) => `<div class="list-label">${g.auto ? 'Autoplay · recommended for you' : 'Next up'}</div><ul class="tracks sortable">${g.rows.join('')}</ul>`)
    .join('');
}

// ---- favorites ----------------------------------------------------------------

function renderFavoritesView() {
  const items = state.favorites || [];
  const ready = state.favorites !== null;
  $('#main').innerHTML = `
    <div class="view-head favorites-head">
      <div class="favorites-heading">${icon('heartFilled', 32)}<h1>Favorites</h1></div>
      <div class="sub">${ready ? `${items.length} tracks · ${totalDuration(items)} · ${sourceSummary(items)}` : 'Your favorite songs from every app, together.'}</div>
      <div class="actions">
        <button class="btn primary" id="favPlay" ${items.length ? '' : 'disabled'}>${icon('play', 16)} Play</button>
        <button class="btn ghost" id="favShuffle" ${items.length ? '' : 'disabled'}>${icon('shuffle', 16)} Shuffle</button>
        <button class="btn ghost" id="favQueue" ${items.length ? '' : 'disabled'}>Add to queue</button>
      </div>
    </div>
    <div class="view-body">
      ${ready
        ? items.length
          ? `<ul class="tracks">${items.map((it, i) => trackRow(it, { ctx: 'favorites', index: i, numbered: true })).join('')}</ul>`
          : '<div class="placeholder"><h2>Keep the songs you love</h2>Tap the heart beside a song to save it here.<br>Your favorites are saved in Maestro on this computer.</div>'
        : state.favoritesError
          ? '<div class="placeholder">Could not load favorites.<br><button class="btn ghost" id="favRetry">Try again</button></div>'
          : '<div class="placeholder">Loading favorites…</div>'}
    </div>`;
  $('#favPlay').onclick = () => playList(items, 0);
  $('#favShuffle').onclick = () => playList(items, 0, { shuffle: true });
  $('#favQueue').onclick = () => (addToQueue(items), toast(`Added ${items.length} tracks to queue`));
  if ($('#favRetry')) $('#favRetry').onclick = loadFavorites;
}

// ---- playlist -----------------------------------------------------------------

function renderPlaylistView() {
  const pl = state.playlists.find((p) => p.id === state.view.id);
  if (!pl) return go({ name: 'home' });
  $('#main').innerHTML = `
    <div class="view-head">
      <h1>${esc(pl.name)}</h1>
      <div class="sub">${pl.items.length} tracks · ${totalDuration(pl.items)} · ${sourceSummary(pl.items)}</div>
      <div class="actions">
        <button class="btn primary" id="plPlay" ${pl.items.length ? '' : 'disabled'}>${icon('play', 16)} Play</button>
        <button class="btn ghost" id="plShuffle" ${pl.items.length ? '' : 'disabled'}>${icon('shuffle', 16)} Shuffle</button>
        <button class="btn ghost" id="plQueue" ${pl.items.length ? '' : 'disabled'}>Add to queue</button>
        <button class="btn ghost" id="plRename">Rename</button>
        <button class="btn ghost danger" id="plDelete">Delete</button>
      </div>
    </div>
    <div class="view-body">
      ${
        pl.items.length
          ? `<ul class="tracks sortable">${pl.items.map((it, i) => trackRow(it, { ctx: 'playlist', index: i, numbered: true })).join('')}</ul>`
          : '<div class="placeholder">This playlist is empty.<br>Use the ⋯ menu on any track, or drag tracks onto the playlist name.</div>'
      }
    </div>`;
  $('#plPlay').onclick = () => playList(pl.items, 0);
  $('#plShuffle').onclick = () => playList(pl.items, 0, { shuffle: true });
  $('#plQueue').onclick = () => (addToQueue(pl.items), toast(`Added ${pl.items.length} tracks to queue`));
  $('#plRename').onclick = async () => {
    const name = await ask('Rename playlist', pl.name);
    if (name) savePlaylist({ ...pl, name });
  };
  $('#plDelete').onclick = async () => {
    if (!(await confirmDialog('Delete playlist?', `“${pl.name}” will be removed. The songs stay on Spotify, YouTube, and SoundCloud.`, 'Delete'))) return;
    await api('/api/playlists/' + pl.id, { method: 'DELETE' });
    state.playlists = state.playlists.filter((p) => p.id !== pl.id);
    go({ name: 'home' });
  };
}
