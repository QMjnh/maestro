'use strict';
/* Changing the queue, and autoplay's recommendations when it runs low. */

// ---- queue operations -------------------------------------------------------

function addToQueue(items, { playNext = false } = {}) {
  const entries = items.map((i) => toEntry(i));
  // Your songs go ahead of autoplay's, like in Spotify.
  const firstAuto = P.queue.findIndex((e, i) => i > P.index && e.auto);
  const at = playNext && P.index >= 0 ? P.index + 1 : firstAuto >= 0 ? firstAuto : P.queue.length;
  P.queue.splice(at, 0, ...entries);
  if (P.unshuffled) P.unshuffled.push(...entries);
  if (P.index < 0) P.index = 0;
  persist();
  renderAll();
  return at;
}

function playNow(items) {
  dropUpcomingAutoplay(); // they were picked for what was playing before; refill from the new song
  const at = addToQueue(items, { playNext: true });
  playIndex(P.index < 0 ? 0 : at);
}

/** Replace the queue with a list (e.g. a playlist) and start at `start`. */
function playList(items, start = 0, { shuffle = false } = {}) {
  if (!items.length) return;
  let entries = items.map((i) => toEntry(i));
  P.unshuffled = null;
  radio.gen++;
  if (shuffle) {
    P.shuffle = true;
    P.unshuffled = entries.slice();
    entries = shuffled(entries);
    start = 0;
  } else if (P.shuffle) {
    P.unshuffled = entries.slice();
    const first = entries.splice(start, 1);
    entries = [...first, ...shuffled(entries)];
    start = 0;
  }
  P.queue = entries;
  playIndex(start);
}

function removeFromQueue(i) {
  const [removed] = P.queue.splice(i, 1);
  if (P.unshuffled) P.unshuffled = P.unshuffled.filter((e) => e.qid !== removed.qid);
  if (i < P.index) P.index--;
  else if (i === P.index) {
    if (P.queue.length) {
      const wasPlaying = P.playing || P.loading;
      P.index = Math.min(P.index, P.queue.length - 1);
      if (wasPlaying) playIndex(P.index);
      else {
        stopEngine(null);
        P.loaded = false;
        P.engine = null;
      }
    } else {
      P.token++; // it may still be starting
      stopEngine(null);
      setNote('');
      Object.assign(P, { index: -1, engine: null, loaded: false, playing: false, loading: false, position: 0, duration: 0 });
    }
  }
  persist();
  renderAll();
}

function moveInQueue(from, to) {
  if (from === to) return;
  const cur = current();
  const [e] = P.queue.splice(from, 1);
  delete e.auto; // placed by you now
  P.queue.splice(to, 0, e);
  P.index = P.queue.indexOf(cur);
  persist();
  renderAll();
}

function clearQueue() {
  const cur = current();
  P.queue = cur ? [cur] : [];
  P.index = cur ? 0 : -1;
  P.unshuffled = P.shuffle ? P.queue.slice() : null;
  radio.gen++;
  persist();
  renderAll();
  topUpAutoplay();
}

function shuffled(arr) {
  const a = arr.slice();
  for (let i = a.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [a[i], a[j]] = [a[j], a[i]];
  }
  return a;
}

function toggleShuffle() {
  P.shuffle = !P.shuffle;
  const cur = current();
  if (P.shuffle) {
    P.unshuffled = P.queue.slice();
    const before = P.queue.slice(0, P.index + 1);
    P.queue = [...before, ...shuffled(P.queue.slice(P.index + 1))];
  } else if (P.unshuffled) {
    const live = new Set(P.queue.map((e) => e.qid));
    const restored = P.unshuffled.filter((e) => live.has(e.qid));
    const seen = new Set(restored.map((e) => e.qid));
    P.queue = [...restored, ...P.queue.filter((e) => !seen.has(e.qid))];
    P.unshuffled = null;
  }
  P.index = cur ? P.queue.indexOf(cur) : -1;
  persist();
  renderAll();
}

function cycleRepeat() {
  P.repeat = { off: 'all', all: 'one', one: 'off' }[P.repeat];
  persist();
  renderPlayer();
  topUpAutoplay();
}

// ---- autoplay -----------------------------------------------------------------
// When the queue runs low, add recommendations (Spotify radio / YouTube Mix / SoundCloud related) seeded from
// the newest track in the queue, so the music keeps drifting on like Spotify's autoplay.

const AUTOPLAY_AHEAD = 3; // refill when fewer than this many tracks are left
const AUTOPLAY_BATCH = 10;
// failed: seeds that gave nothing, so we don't retry them in a loop.
// gen: bumps whenever upcoming picks are thrown away, so an in-flight fetch doesn't add stale ones.
const radio = { busy: null, failed: new Set(), gen: 0 };

const autoplayOn = () => P.autoplay !== 'off' && P.repeat !== 'all';

/** First credited artist. */
function primaryArtist(item) {
  return String(item.artist || '').split(/,|&|\s(?:feat|ft|x)\.?\s/i)[0];
}

/** Loose "same song by the same artist" key, so a song isn't recommended again (or once per service). */
function songKey(item) {
  const norm = (s) => s.toLowerCase().normalize('NFKD').replace(/[^\p{L}\p{N}]+/gu, '');
  let t = String(item.title || '');
  if (item.source === 'youtube' || item.source === 'soundcloud') {
    const parts = t.split(/\s+[-–|]\s+/); // "Artist - Title (Official Video)"
    if (parts.length > 1) t = parts[1];
  } else {
    t = t.replace(/\s+[-–]\s+.*$/, ''); // "Title - Remastered 2011"
  }
  t = norm(t.replace(/\s*[([].*?[)\]]/g, '').replace(/\s(feat|ft)\.?\s.*$/i, ''));
  // First credited artist; YouTube channels look like "DaftPunkVEVO" / "Daft Punk - Topic".
  const artist = norm(primaryArtist(item)).replace(/(vevo|official|topic)$/, '');
  return t && t + '|' + artist;
}

function topUpAutoplay() {
  if (!autoplayOn() || P.index < 0 || P.queue.length - 1 - P.index >= AUTOPLAY_AHEAD) return Promise.resolve();
  const gen = radio.gen;
  radio.busy ??= fetchRecommendations().finally(() => {
    radio.busy = null;
    renderAll();
    if (gen !== radio.gen) topUpAutoplay();
  });
  renderAll();
  return radio.busy;
}

async function fetchRecommendations() {
  const gen = radio.gen;
  const seeds = [P.queue[P.queue.length - 1], current()].filter((s, i, a) => s && a.indexOf(s) === i && !radio.failed.has(s.source + s.id));
  for (const seed of seeds) {
    let items;
    try {
      const q = new URLSearchParams({ source: seed.source, id: seed.id, title: seed.title, artist: seed.artist, mix: P.autoplay });
      ({ items } = await api('/api/radio?' + q));
    } catch (err) {
      radio.failed.add(seed.source + seed.id);
      toast('Autoplay: ' + err.message, { error: true });
      continue;
    }
    if (gen !== radio.gen) return;
    const seen = new Set(P.queue.map((e) => e.source + e.id));
    const keys = new Set(P.queue.map(songKey));
    const fresh = [];
    for (const item of items) {
      const key = songKey(item);
      if (seen.has(item.source + item.id) || (key && keys.has(key))) continue;
      seen.add(item.source + item.id);
      keys.add(key);
      fresh.push(toEntry(item, true));
      if (fresh.length >= AUTOPLAY_BATCH) break;
    }
    if (!fresh.length) {
      radio.failed.add(seed.source + seed.id);
      continue;
    }
    P.queue.push(...fresh);
    if (P.unshuffled) P.unshuffled.push(...fresh);
    persist();
    return;
  }
}

function setAutoplay(mode) {
  P.autoplay = mode;
  radio.failed.clear();
  dropUpcomingAutoplay(); // re-pick with the new mode (or stop)
  persist();
  renderAll();
  topUpAutoplay();
}

function dropUpcomingAutoplay() {
  radio.gen++;
  const keep = (e, i) => i <= P.index || !e.auto;
  const before = P.queue.length;
  const live = P.queue.filter(keep);
  if (live.length === before) return;
  const gone = new Set(P.queue.filter((e, i) => !keep(e, i)).map((e) => e.qid));
  P.queue = live;
  if (P.unshuffled) P.unshuffled = P.unshuffled.filter((e) => !gone.has(e.qid));
}
