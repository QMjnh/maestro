'use strict';
/* Plays YouTube: the embedded player, and youtube.com itself for videos that block embedding. */

// ===========================================================================
// YouTube engine
// ===========================================================================

const YT_STATE = { ENDED: 0, PLAYING: 1, PAUSED: 2, BUFFERING: 3, CUED: 5 };
let yt = null;
let ytReady = null;

function loadYouTube() {
  ytReady = new Promise((resolve) => {
    window.onYouTubeIframeAPIReady = () => {
      yt = new YT.Player('ytPlayer', {
        width: '100%',
        height: '100%',
        playerVars: { playsinline: 1, rel: 0, modestbranding: 1, origin: location.origin },
        events: {
          onReady: () => {
            yt.setVolume(P.volume);
            if (P.muted) yt.mute();
            resolve(yt);
          },
          onStateChange: onYouTubeState,
          onError: onYouTubeError,
        },
      });
    };
    const s = document.createElement('script');
    s.src = 'https://www.youtube.com/iframe_api';
    s.onerror = () => toast('Could not load the YouTube player — are you offline?', { error: true, ms: 6000 });
    document.head.append(s);
  });
}

function onYouTubeState(e) {
  if (P.engine !== 'youtube' || ytPage.active || !P.loaded) {
    if (e.data === YT_STATE.PLAYING) yt?.stopVideo?.();
    return;
  }
  if (e.data === YT_STATE.PLAYING) {
    const wasPlaying = P.playing;
    P.playing = true;
    P.loading = false;
    P.duration = yt.getDuration() * 1000 || P.duration;
    const item = current();
    if (item && !item.duration && P.duration) item.duration = Math.round(P.duration);
    if (!wasPlaying) pauseSpotifyQuiet(); // e.g. started from the video's own play button
  } else if (e.data === YT_STATE.PAUSED) {
    P.playing = false;
  } else if (e.data === YT_STATE.ENDED) {
    P.playing = false;
    onTrackEnded();
  }
  renderPlayer();
}

// When a video won't play in the embedded player: another upload of the same recording that will, then (if the owner
// only blocks embedding) the video itself on youtube.com, then skip. What worked is remembered for the session.
const EMBED_BLOCKED = [101, 150, 153];
const COPY_NOTE = "Playing another upload of this song, because the original can't play inside other apps.";
const ytFallback = new Map(); // video id -> { copy: id } | { page: true }
let ytLoadedId = null; // what the embedded player was last given
let ytRecovery = null; // { token, code, copies } for the track being recovered

function ytLoad(id, autoplay) {
  ytLoadedId = id;
  if (autoplay) yt.loadVideoById(id);
  else yt.cueVideoById(id);
}

function onYouTubeError(e) {
  if (P.engine !== 'youtube' || ytPage.active) return;
  recoverYouTube(current(), e.data, P.token);
}

async function recoverYouTube(item, code, token) {
  if (!item) return;
  if (ytRecovery?.token !== token) ytRecovery = { token, code, copies: null };
  const rec = ytRecovery;
  const why = { 2: 'invalid video', 5: 'player error', 100: 'video not found', 101: 'embedding disabled', 150: 'embedding disabled', 153: 'embedding disabled' }[rec.code] || 'error ' + rec.code;
  if (rec.code === 5) return skipTrack(item, why);
  const autoplay = P.loaded;
  P.loading = autoplay;
  renderPlayer();

  if (!rec.copies) {
    const q = new URLSearchParams({ id: item.id, title: item.title, artist: item.artist, duration: item.duration || '' });
    rec.copies = await api('/api/youtube/copies?' + q)
      .then((r) => r.items.map((t) => t.id))
      .catch(() => []);
    if (token !== P.token) return;
  }
  rec.copies = rec.copies.filter((id) => id !== ytLoadedId);
  const copy = rec.copies.shift();
  if (copy) {
    ytFallback.set(item.id, { copy });
    setNote(COPY_NOTE);
    return ytLoad(copy, autoplay);
  }
  ytFallback.delete(item.id);
  if (EMBED_BLOCKED.includes(rec.code) && window.chrome?.webview) {
    ytFallback.set(item.id, { page: true });
    if (autoplay) ytPage.load(item, token);
    else P.loading = false;
    return renderPlayer();
  }
  skipTrack(item, why);
}

// ===========================================================================
// YouTube page engine: youtube.com in a hidden second browser (YouTubePage.cs, watch.js), for videos whose owner
// blocks embedding. It's still the 'youtube' engine; ytp() gives the unified player whichever one is playing.
// ===========================================================================

const PAGE_NOTE = "Playing from youtube.com, because this video can't play inside other apps.";

const ytPage = {
  active: false, // the current track is playing on the page, not in the embedded player
  id: null,
  started: false,
  ad: false,
  ended: false,
  time: 0,
  duration: 0,
  send(msg) {
    window.chrome?.webview?.postMessage({ ytPage: msg });
  },
  sendVolume() {
    this.send({ cmd: 'volume', volume: P.volume, muted: P.muted });
  },
  load(item, token) {
    yt?.stopVideo?.();
    Object.assign(this, { active: true, id: item.id, started: false, ad: false, ended: false, time: 0, duration: 0 });
    P.loading = true;
    setNote(PAGE_NOTE);
    this.send({ cmd: 'load', id: item.id });
    renderPlayer();
    setTimeout(() => {
      if (token === P.token && this.active && !this.started) skipTrack(item, 'youtube.com did not start it');
    }, 20000);
  },
  stop() {
    if (!this.active) return;
    this.active = false;
    this.send({ cmd: 'stop' });
  },
};

const ytPageControls = {
  playVideo: () => ytPage.send({ cmd: 'play' }),
  pauseVideo: () => ytPage.send({ cmd: 'pause' }),
  seekTo: (seconds) => {
    ytPage.time = seconds;
    ytPage.send({ cmd: 'seek', seconds });
  },
  stopVideo: () => ytPage.stop(),
  getCurrentTime: () => ytPage.time,
  getDuration: () => ytPage.duration,
};
const ytp = () => (ytPage.active ? ytPageControls : yt);

window.chrome?.webview?.addEventListener('message', (e) => {
  const m = e.data?.ytPage;
  if (!m) return;
  if (m.maestroNormalizer === 'ready') return syncNormalizer({ newTrack: current()?.id });
  if (m.hello) return ytPage.sendVolume();
  const item = current();
  if (!ytPage.active || P.engine !== 'youtube' || m.id !== ytPage.id || item?.id !== m.id) {
    if (m.state === 'playing' || m.state === 'ad') ytPage.send({ cmd: 'stop' });
    return; // a page left over from an earlier track
  }
  if (m.error) {
    ytPage.started = true; // no timeout toast as well
    ytPage.stop();
    return skipTrack(item, m.error);
  }
  ytPage.time = m.time || 0;
  if (m.duration) ytPage.duration = m.duration;
  const before = `${P.playing}${P.loading}`;
  const ad = m.state === 'ad';
  if (ad !== ytPage.ad) setNote(ad ? 'Skipping a youtube.com ad…' : PAGE_NOTE);
  ytPage.ad = ad;
  if (ad) {
    ytPage.started = true;
    P.loading = true;
    P.playing = false;
  } else if (m.state === 'playing') {
    ytPage.started = true;
    P.playing = true;
    P.loading = false;
    P.duration = ytPage.duration * 1000 || P.duration;
    if (!item.duration && P.duration) item.duration = Math.round(P.duration);
  } else if (m.state === 'paused') {
    P.playing = false;
  } else if (m.state === 'ended' && ytPage.started && !ytPage.ended) {
    ytPage.ended = true;
    P.playing = false;
    return onTrackEnded();
  }
  if (`${P.playing}${P.loading}` !== before) renderPlayer();
});
