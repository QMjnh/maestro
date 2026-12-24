'use strict';
/* Plays SoundCloud, in its official widget (an audio-only iframe). */

let sc = null;
let scApi = null;
let scReady = null;
let scBound = false;

function loadSoundCloud() {
  scApi = new Promise((resolve, reject) => {
    const s = document.createElement('script');
    s.src = 'https://w.soundcloud.com/player/api.js';
    s.onload = () => resolve();
    s.onerror = () => {
      toast('Could not load the SoundCloud player — are you offline?', { error: true, ms: 6000 });
      reject(new Error('SoundCloud player failed to load'));
    };
    document.head.append(s);
  });
}

function widgetUrl(id, autoplay) {
  const u = new URL('https://w.soundcloud.com/player/');
  u.searchParams.set('url', 'https://api.soundcloud.com/tracks/' + id);
  u.searchParams.set('auto_play', autoplay ? 'true' : 'false');
  u.searchParams.set('hide_related', 'true');
  u.searchParams.set('show_comments', 'false');
  u.searchParams.set('visual', 'false');
  u.searchParams.set('single_active', 'false');
  return u.href;
}

function bindSoundCloudEvents() {
  if (scBound) return;
  scBound = true;
  sc.bind(SC.Widget.Events.PLAY, () => {
    if (P.engine !== 'soundcloud' || !P.loaded) {
      sc.pause();
      return;
    }
    P.playing = true;
    P.loading = false;
    sc.getDuration((d) => {
      if (P.engine !== 'soundcloud') return;
      P.duration = d || P.duration;
      const item = current();
      if (item && !item.duration && P.duration) item.duration = Math.round(P.duration);
      renderPlayer();
    });
    renderPlayer();
  });
  sc.bind(SC.Widget.Events.PAUSE, () => {
    if (P.engine !== 'soundcloud') return;
    P.playing = false;
    renderPlayer();
  });
  sc.bind(SC.Widget.Events.FINISH, () => {
    if (P.engine !== 'soundcloud') return;
    P.playing = false;
    onTrackEnded();
  });
  sc.bind(SC.Widget.Events.PLAY_PROGRESS, (e) => {
    if (P.engine !== 'soundcloud') return;
    P.position = e.currentPosition || 0;
  });
  if (SC.Widget.Events.ERROR) {
    sc.bind(SC.Widget.Events.ERROR, () => {
      if (P.engine === 'soundcloud') skipTrack(current());
    });
  }
}

async function soundCloudStart(item, token, autoplay) {
  try {
    await scApi;
  } catch {
    P.loading = false;
    P.loaded = false;
    renderPlayer();
    return;
  }
  if (token !== P.token) return;
  const url = 'https://api.soundcloud.com/tracks/' + item.id;
  P.loading = autoplay;
  renderPlayer();
  if (!sc) {
    const iframe = $('#scPlayer');
    iframe.src = widgetUrl(item.id, autoplay);
    sc = SC.Widget(iframe);
    bindSoundCloudEvents();
    scReady = new Promise((resolve) => sc.bind(SC.Widget.Events.READY, resolve));
    await scReady;
    if (token !== P.token) {
      if (P.engine !== 'soundcloud' || !P.loaded) sc.pause();
      return;
    }
    sc.setVolume(P.muted ? 0 : P.volume);
  } else {
    await scReady;
    if (token !== P.token) {
      if (P.engine !== 'soundcloud' || !P.loaded) sc.pause();
      return;
    }
    sc.load(url, {
      auto_play: autoplay,
      callback() {
        if (token !== P.token) {
          if (P.engine !== 'soundcloud' || !P.loaded) sc.pause();
          return;
        }
        sc.setVolume(P.muted ? 0 : P.volume);
      },
    });
  }
  if (autoplay) {
    setTimeout(() => {
      if (token === P.token && P.engine === 'soundcloud' && P.loading) skipTrack(item);
    }, 12000);
  }
}
