'use strict';
/* Plays Spotify, through the desktop app that SpotifyApp.cs drives. */

const sp = {
  pollTimer: null,
  endTimer: null,
  sawMatch: false,
  lastSync: 0,
};

function spotifyStop() {
  clearTimeout(sp.pollTimer);
  clearTimeout(sp.endTimer);
  sp.pollTimer = sp.endTimer = null;
}

function pauseSpotifyQuiet(onlyIfHidden = false) {
  api('/api/spotify/control', { method: 'POST', body: { action: 'pause', quiet: true, onlyIfHidden } }).catch(() => {});
}

async function spotifyControl(action, extra = {}) {
  const token = P.token;
  try {
    return await api('/api/spotify/control', { method: 'POST', body: { action, ...extra } });
  } catch (err) {
    // Resume and seek load the track again if Spotify dropped it, and find out then that it won't play.
    if (err.code === 'UNPLAYABLE') {
      if (token === P.token) skipTrack(current(), err.message);
    } else toast(err.message, { error: true });
    return null;
  }
}

// Spotify's volume is steep (measured: 0.75 is -12.5 dB, about v^5), while YouTube's and SoundCloud's are linear.
// This gives all three the same drop for the same slider position.
const spotifyVolume = () => (P.muted ? 0 : Math.pow(P.volume / 100, 1 / 5));

async function spotifyStart(item, token) {
  spotifyStop();
  sp.sawMatch = false;
  P.loading = true;
  setNote('Starting in your Spotify app…');
  renderPlayer();
  let res;
  for (let attempt = 0; ; attempt++) {
    try {
      res = await api('/api/spotify/play', { method: 'POST', body: { id: item.id, volume: spotifyVolume() } });
      break;
    } catch (err) {
      if (token !== P.token) return;
      if (err.code === 'NEEDS_RESTART' && attempt === 0 && (await restartSpotify())) continue;
      if (err.code === 'UNPLAYABLE') return skipTrack(item, err.message);
      P.loading = false;
      setNote(err.message);
      toast(err.message, { error: true, ms: 6000 });
      renderPlayer();
      return;
    }
  }
  if (token !== P.token) {
    // Maestro moved on while Spotify was still starting this track; stopEngine couldn't pause what
    // hadn't started yet. A newer Spotify track replaces it by itself; anything else needs a pause.
    if (P.engine !== 'spotify' || !P.loaded) pauseSpotifyQuiet();
    return;
  }
  if (res.cancelled) return;
  P.loading = false;
  setNote('');
  if (res.state) applySpotifyState(res.state, item);
  renderPlayer();
  spotifyPoll(token);
}

function applySpotifyState(s, item) {
  // Exact URI, or the same song under a regional ("relinked") URI.
  const matches = !!s.uri && (s.uri === 'spotify:track:' + item.id || titleMatches(s.title, item.title));
  if (matches) {
    sp.sawMatch = true;
    P.playing = !!s.playing;
    P.position = s.position;
    P.duration = s.duration || item.duration || 0;
    sp.lastSync = performance.now();
    setNote(P.playing ? '' : 'Paused');
  }
  return matches;
}

async function spotifyPoll(token) {
  const item = current();
  if (token !== P.token || P.engine !== 'spotify' || !item) return;
  let delay = 700;
  try {
    const s = await api('/api/spotify/state');
    if (token !== P.token) return;
    if (!s.connected) {
      P.playing = false;
      setNote('Spotify was closed. Press play to reopen it.');
      P.loaded = false; // next play restarts the track (and Spotify)
      renderPlayer();
      return;
    }
    const matches = applySpotifyState(s, item);
    if (!s.uri && sp.sawMatch && P.playing) {
      // Spotify dropped the track (another device took over, ...); pressing play loads it again.
      P.playing = false;
      setNote('Paused');
    }

    if (!matches && sp.sawMatch && s.uri) {
      // Spotify moved on by itself (track finished, or user hit next in Spotify / media keys).
      spotifyStop();
      return onTrackEnded();
    }
    // Hand over a moment before the song ends so Spotify's autoplay never kicks in.
    const remaining = P.duration - P.position;
    if (matches && P.playing && P.duration > 0) {
      if (remaining < 4000) delay = 250;
      if (remaining < 2500 && !sp.endTimer) {
        sp.endTimer = setTimeout(() => {
          if (token !== P.token) return;
          spotifyStop();
          onTrackEnded();
        }, Math.max(0, remaining - 350));
      }
    } else if (sp.endTimer) {
      clearTimeout(sp.endTimer); // paused near the end
      sp.endTimer = null;
    }
    renderPlayer();
  } catch {
    delay = 2500;
  }
  if (token === P.token && P.engine === 'spotify') sp.pollTimer = setTimeout(() => spotifyPoll(token), delay);
}
