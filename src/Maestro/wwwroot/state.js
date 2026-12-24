'use strict';
/* The UI's state: what's on screen (state), the player and its queue (P), and saving them between runs. */

/** A value kept in localStorage, or null if it's missing or unreadable. */
function fromStorage(key) {
  try {
    return JSON.parse(localStorage.getItem(key));
  } catch {
    return null;
  }
}

/** Saves to %APPDATA%\Maestro (Store.cs) shortly after the last change, one request at a time. */
function saver(key) {
  let timer = 0;
  let writing = false;
  let pending = null;
  let failed = false;
  const flush = async () => {
    if (writing) return;
    writing = true;
    while (pending) {
      const body = pending();
      pending = null;
      try {
        await api(`/api/saved/${key}`, { method: 'PUT', body });
        failed = false;
      } catch (err) {
        if (!failed) toast(`Couldn't save: ${err.message}`, { error: true });
        failed = true;
      }
    }
    writing = false;
  };
  // Takes a function so the value is read when it's sent, not when it changed.
  return (value) => {
    pending = value;
    clearTimeout(timer);
    timer = setTimeout(flush, 200);
  };
}

// The queue and listening history, from Store.cs (saved.js). Older versions kept them in localStorage ('duet.state'
// is from before the app was renamed); boot() copies them over.
const savedData = window.maestroSaved || {};
const legacy = {
  player: savedData.player == null ? (fromStorage('maestro.state') ?? fromStorage('duet.state')) : null,
  listens: savedData.listens == null ? fromStorage('maestro.listens') : null,
};
const saved = savedData.player ?? legacy.player ?? {};

const state = {
  view: { name: 'home' },
  playlists: [],
  favorites: null, // null until local favorites have loaded
  favoritesError: '',
  collection: null, // the playlist opened from a home page card
  home: {
    chart: null, // null = not loaded yet
    featured: null,
    mixes: null,
    recommended: null,
    ytPicks: null, // songs
    scPicks: null,
    ytLists: null, // playlists
    scLists: null,
    spotify: null, // your own Spotify home feed, as rows of cards
    at: 0,
    ...fromStorage('maestro.home'),
  },
  search: { q: '', filter: 'all', results: { spotify: null, youtube: null, soundcloud: null }, resolved: null, busy: false },
  status: null,
};

const P = {
  queue: Array.isArray(saved.queue) ? saved.queue : [],
  index: Number.isInteger(saved.index) ? saved.index : -1,
  shuffle: !!saved.shuffle,
  repeat: ['off', 'all', 'one'].includes(saved.repeat) ? saved.repeat : 'off',
  volume: Number.isFinite(saved.volume) ? saved.volume : 80,
  muted: !!saved.muted,
  normalize: saved.normalize !== false, // match YouTube and SoundCloud to Spotify's loudness
  unshuffled: Array.isArray(saved.unshuffled) ? saved.unshuffled : null,
  autoplay: ['off', 'same', 'both'].includes(saved.autoplay) ? saved.autoplay : 'same', // keep going with recommendations

  engine: null, // 'youtube' | 'spotify' | 'soundcloud' | null — what is currently loaded
  loaded: false, // has the current item actually been started this session?
  playing: false,
  loading: false,
  position: 0,
  duration: 0,
  token: 0, // bumps on every track change to cancel stale async work
  counted: false, // has the current play been added to the listening history?
};
if (P.index >= P.queue.length) P.index = P.queue.length - 1;

const playerState = () => ({
  queue: P.queue,
  index: P.index,
  shuffle: P.shuffle,
  repeat: P.repeat,
  volume: P.volume,
  muted: P.muted,
  normalize: P.normalize,
  unshuffled: P.unshuffled,
  autoplay: P.autoplay,
});
const savePlayer = saver('player');
function persist() {
  savePlayer(playerState);
}

const current = () => P.queue[P.index] || null;
const toEntry = (item, auto = false) => ({
  qid: uid(),
  source: item.source,
  id: item.id,
  title: item.title,
  artist: item.artist,
  art: item.art,
  duration: item.duration ?? null,
  ...(item.url ? { url: item.url } : {}),
  ...(auto ? { auto: true } : {}), // added by autoplay, not by you
});
