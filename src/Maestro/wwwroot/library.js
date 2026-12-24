'use strict';
/* Playlists and favorites, saved by Store.cs. */

// ===========================================================================
// Playlists
// ===========================================================================

async function loadPlaylists() {
  try {
    state.playlists = await api('/api/playlists');
  } catch (err) {
    toast('Could not load playlists: ' + err.message, { error: true });
  }
  renderSidebar();
  paintHome();
}

async function savePlaylist(pl) {
  const savedPl = await api('/api/playlists', { method: 'POST', body: pl });
  const i = state.playlists.findIndex((p) => p.id === savedPl.id);
  if (i >= 0) state.playlists[i] = savedPl;
  else state.playlists.push(savedPl);
  renderSidebar();
  if (state.view.name === 'playlist' && state.view.id === savedPl.id) renderMain();
  paintHome();
  return savedPl;
}

async function createPlaylist(items = [], suggested = '') {
  const name = await ask('New playlist', suggested || `My mix #${state.playlists.length + 1}`);
  if (!name) return null;
  const pl = await savePlaylist({ name, items: items.map(stripEntry) });
  toast(`Created “${pl.name}”`);
  return pl;
}

async function addToPlaylist(pl, items) {
  await savePlaylist({ ...pl, items: [...pl.items, ...items.map(stripEntry)] });
  toast(`Added ${items.length === 1 ? '“' + items[0].title + '”' : items.length + ' tracks'} to ${pl.name}`);
}

function stripEntry({ qid, auto, ...rest }) {
  return rest;
}

// ===========================================================================
// Favorites (local to Maestro, across all three sources)
// ===========================================================================

const trackKey = (item) => `${item.source}:${item.id}`;
const favoritePending = new Set();
let favoriteWrites = Promise.resolve();

function isFavorite(item) {
  return !!item && !!state.favorites?.some((t) => trackKey(t) === trackKey(item));
}

async function loadFavorites() {
  state.favoritesError = '';
  if (state.view.name === 'favorites') renderMain();
  try {
    state.favorites = await api('/api/favorites');
  } catch (err) {
    state.favoritesError = err.message;
    toast('Could not load favorites: ' + err.message, { error: true });
  }
  renderSidebar();
  syncFavoriteButtons();
  if (state.view.name === 'favorites') renderMain();
}

async function setFavorite(item, favorite) {
  if (!item || !state.favorites || favoritePending.has(trackKey(item))) return;
  const key = trackKey(item);
  favoritePending.add(key);
  syncFavoriteButtons();
  // Serialize changes so responses for different songs cannot overwrite newer state.
  const write = favoriteWrites.then(async () => {
    state.favorites = await api('/api/favorites', { method: 'PUT', body: { item: stripEntry(item), favorite } });
    toast(favorite ? `Added “${item.title}” to favorites` : `Removed “${item.title}” from favorites`);
  });
  favoriteWrites = write.catch(() => {});
  try {
    await write;
  } catch (err) {
    toast('Could not update favorites: ' + err.message, { error: true });
  } finally {
    favoritePending.delete(key);
    renderSidebar();
    syncFavoriteButtons();
    if (state.view.name === 'favorites') renderMain();
  }
}

function toggleFavorite(item) {
  return setFavorite(item, !isFavorite(item));
}

function paintFavoriteButton(btn, item) {
  const liked = isFavorite(item);
  const label = liked ? 'Remove from favorites' : 'Add to favorites';
  btn.disabled = !item || !state.favorites || favoritePending.has(trackKey(item));
  btn.title = state.favorites === null ? (state.favoritesError ? 'Favorites unavailable — open Favorites to retry' : 'Loading favorites…') : label;
  btn.setAttribute('aria-label', btn.title);
  btn.setAttribute('aria-pressed', String(liked));
  btn.classList.toggle('on', liked);
  btn.innerHTML = icon(liked ? 'heartFilled' : 'heart', btn.dataset.act ? 16 : 20);
}

function syncFavoriteButtons() {
  const item = current();
  for (const btn of $$('[data-favorite-current]')) paintFavoriteButton(btn, item);
  for (const btn of $$('[data-save-current]')) btn.disabled = !item;
  for (const btn of $$('#main [data-act="favorite"]')) paintFavoriteButton(btn, rowContext(btn.closest('.track')).item);
}

function saveTrackEntries(item, ctx) {
  const liked = isFavorite(item);
  return [
    {
      text: liked ? 'Remove from favorites' : 'Add to favorites',
      disabled: !state.favorites || favoritePending.has(trackKey(item)),
      run: () => toggleFavorite(item),
    },
    '-',
    { label: 'Add to playlist' },
    ...state.playlists
      .filter((p) => !(ctx === 'playlist' && p.id === state.view.id))
      .map((p) => ({ text: p.name, run: () => addToPlaylist(p, [item]) })),
    { text: '+ New playlist…', run: () => createPlaylist([item], item.title) },
  ];
}
