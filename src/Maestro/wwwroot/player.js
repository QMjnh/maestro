'use strict';
/* One player over the three engines (youtube.js, spotify.js, soundcloud.js): play, pause, seek, volume, next. */

// ===========================================================================
// Volume normalizer (normalizer.js, running inside the YouTube and SoundCloud frames)
// ===========================================================================

function syncNormalizer(extra = {}) {
  const msg = { maestroNormalizer: { enabled: P.normalize, volume: P.volume / 100, ...extra } };
  for (const frame of [yt?.getIframe?.(), $('#scPlayer')]) frame?.contentWindow?.postMessage(msg, '*');
  if (ytPage.active) ytPage.send(msg);
}

window.addEventListener('message', (e) => {
  // A frame that loads after the track started missed its newTrack message.
  if (e.data?.maestroNormalizer === 'ready') syncNormalizer({ newTrack: current()?.id });
});

// ===========================================================================
// Unified player
// ===========================================================================

function stopEngine(nextSource, { pauseSpotify = true } = {}) {
  if (nextSource !== 'spotify') {
    spotifyStop();
    // Pause Spotify whenever starting or switching to another engine (or stopping), even if Maestro
    // thought Spotify was already paused — it may have been playing in the background.
    if (pauseSpotify || P.engine === 'spotify') pauseSpotifyQuiet();
  }
  if (nextSource !== 'youtube') {
    yt?.stopVideo?.();
    ytPage.stop();
  }
  if (nextSource !== 'soundcloud' && sc) {
    sc.pause();
  }
}

async function playIndex(i, { autoplay = true } = {}) {
  const item = P.queue[i];
  if (!item) return;
  const token = ++P.token;
  stopEngine(item.source, { pauseSpotify: autoplay });
  P.index = i;
  P.engine = item.source;
  P.loaded = autoplay;
  P.playing = false;
  P.position = 0;
  P.duration = item.duration || 0;
  P.counted = false;
  setNote('');
  persist();
  renderAll();
  syncNormalizer({ newTrack: item.id });

  if (item.source === 'youtube') {
    await ytReady;
    if (token !== P.token) return;
    const fallback = ytFallback.get(item.id);
    if (fallback?.page) {
      yt?.stopVideo?.();
      if (autoplay) ytPage.load(item, token);
      else ytPage.stop();
    } else {
      ytPage.stop();
      P.loading = autoplay;
      if (fallback?.copy) setNote(COPY_NOTE);
      ytLoad(fallback?.copy || item.id, autoplay);
      renderPlayer();
    }
  } else if (item.source === 'soundcloud') {
    await soundCloudStart(item, token, autoplay);
    renderPlayer();
  } else if (autoplay) {
    await spotifyStart(item, token);
  }
  topUpAutoplay();
}

/** Says a song won't play, then moves on to the next one. */
function skipTrack(item, why = '') {
  spotifyStop();
  toast(`Can't play “${item.title || 'this track'}” on ${sourceLabel(item.source)}${why ? ` (${why})` : ''} — skipping.`, { error: true, ms: 5000 });
  P.loading = false;
  P.playing = false;
  setNote('');
  renderPlayer();
  const token = P.token;
  setTimeout(() => token === P.token && next({ auto: true }), 600);
}

function onTrackEnded() {
  if (P.repeat === 'one') return playIndex(P.index);
  next({ auto: true });
}

async function next({ auto = false } = {}) {
  if (!P.queue.length) return;
  if (P.index < P.queue.length - 1) return playIndex(P.index + 1);
  if (P.repeat === 'all') return playIndex(0);
  if (autoplayOn()) {
    const at = P.index;
    await topUpAutoplay();
    if (P.index === at && P.index < P.queue.length - 1) return playIndex(P.index + 1);
  }
  if (!auto) return playIndex(0);
  // End of queue.
  stopEngine(null);
  P.playing = false;
  P.loaded = false;
  renderPlayer();
}

function prev() {
  if (!P.queue.length) return;
  if (P.loaded && P.position > 3000) return seek(0);
  playIndex(Math.max(0, P.index - 1));
}

function pausePlayback() {
  const item = current();
  if (!item) return;
  if (P.loading) {
    P.token++;
    P.loading = false;
    P.playing = false;
    P.loaded = false;
    if (P.engine === 'spotify') {
      spotifyStop();
      setNote('Paused');
      pauseSpotifyQuiet();
    } else if (P.engine === 'youtube') {
      yt?.stopVideo?.();
      ytPage.stop();
    } else if (P.engine === 'soundcloud' && sc) {
      sc.pause();
    }
    renderPlayer();
    return;
  }
  if (!P.playing) return;
  // Pausing means silence: also stop a background Spotify that something else started.
  if (P.engine !== 'spotify') pauseSpotifyQuiet(true);
  if (P.engine === 'youtube') {
    ytp().pauseVideo();
  } else if (P.engine === 'spotify') {
    spotifyControl('pause', { id: item.id, value: P.position });
    P.playing = false;
    sp.lastSync = performance.now();
    setNote('Paused');
    renderPlayer();
  } else if (P.engine === 'soundcloud' && sc) {
    sc.pause();
  }
}

function togglePlay() {
  const item = current();
  if (!item) {
    if (P.queue.length) playIndex(0);
    return;
  }
  if (P.playing || P.loading) return pausePlayback();
  if (!P.loaded) return playIndex(P.index);
  if (P.engine === 'youtube') {
    stopEngine('youtube');
    ytp().playVideo();
  } else if (P.engine === 'spotify') {
    // Spotify never got as far as playing this track, so there's nothing to resume: start it again.
    if (!sp.sawMatch) return playIndex(P.index);
    stopEngine('spotify');
    spotifyControl('resume', { id: item.id, value: P.position });
    P.playing = true;
    sp.lastSync = performance.now();
    renderPlayer();
  } else if (P.engine === 'soundcloud' && sc) {
    stopEngine('soundcloud');
    sc.play();
  }
}

function seek(ms) {
  if (!P.loaded || !current()) return;
  ms = Math.max(0, Math.min(ms, P.duration || ms));
  P.position = ms;
  sp.lastSync = performance.now();
  if (P.engine === 'youtube') ytp().seekTo(ms / 1000, true);
  else if (P.engine === 'soundcloud' && sc) sc.seekTo(ms);
  else if (P.engine === 'spotify') {
    clearTimeout(sp.endTimer);
    sp.endTimer = null;
    spotifyControl('seek', { value: ms, id: current().id });
  }
  renderProgress();
}

let spotifyVolumeTimer = null;
function pushSpotifyVolume() {
  // Only while a Spotify track is active, so moving the slider never launches Spotify.
  if (P.engine !== 'spotify' || !P.loaded) return;
  clearTimeout(spotifyVolumeTimer);
  spotifyVolumeTimer = setTimeout(() => spotifyControl('volume', { value: spotifyVolume() }), 120);
}

function setVolume(v) {
  P.volume = Math.round(Math.max(0, Math.min(100, v)));
  P.muted = P.volume === 0 ? P.muted : false;
  if (yt?.setVolume) {
    yt.setVolume(P.volume);
    if (!P.muted) yt.unMute();
  }
  if (sc?.setVolume) sc.setVolume(P.muted ? 0 : P.volume);
  if (ytPage.active) ytPage.sendVolume();
  pushSpotifyVolume();
  syncNormalizer();
  persist();
  renderVolume();
}

function toggleMute() {
  P.muted = !P.muted;
  if (yt?.mute) P.muted ? yt.mute() : yt.unMute();
  if (sc?.setVolume) sc.setVolume(P.muted ? 0 : P.volume);
  if (ytPage.active) ytPage.sendVolume();
  pushSpotifyVolume();
  persist();
  renderVolume();
}
