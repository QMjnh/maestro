'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { openApp, entry, deferred } = require('./harness');

const loading = (app) => app.$('#btnPlay').classList.contains('loading');
const playing = (app, id) => app.until(() => app.get(`P.playing && current().id === '${id}'`), `${id} to play`);

/** Presses play on the first song, whose start then hangs until `start` settles. */
async function openWhileStarting(t, queue) {
  const start = deferred();
  const app = await openApp(t, {
    saved: { player: { queue, index: 0, autoplay: 'off' } },
    startSpotify: (id) => (id === queue[0].id ? start.promise : undefined),
  });
  app.$('#btnPlay').click();
  await app.until(() => app.called('POST /api/spotify/play').length === 1);
  assert.ok(loading(app));
  app.$('[data-view="queue"]').click();
  return { app, start };
}

test('removing a song that is still starting plays the next one', async (t) => {
  const { app, start } = await openWhileStarting(t, [entry('a'), entry('b')]);
  app.$('#main .track.current [data-act="remove"]').click();
  start.resolve({ ok: false, cancelled: true });
  await playing(app, 'b');
  assert.equal(loading(app), false);
  assert.deepEqual(await app.queue(), ['b']);
});

test('removing the only song while it is starting leaves the player stopped', async (t) => {
  const { app, start } = await openWhileStarting(t, [entry('a')]);
  app.$('#main .track.current [data-act="remove"]').click();
  assert.equal(loading(app), false);
  assert.equal(app.$('#npNote').textContent, '');

  // Spotify started it anyway: it's paused instead of playing with nothing in the queue.
  const pauses = app.called('POST /api/spotify/control').length;
  start.resolve();
  await app.until(() => app.called('POST /api/spotify/control').length > pauses, 'the late start to be paused');
  assert.equal(await app.get('P.playing || P.loading'), false);
});

test('removing the current song while paused does not start another', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: [entry('a'), entry('b')], index: 0, autoplay: 'off' } } });
  app.$('[data-view="queue"]').click();
  app.$('#main .track.current [data-act="remove"]').click();
  assert.deepEqual(await app.queue(), ['b']);
  assert.equal(app.called('POST /api/spotify/play').length, 0);
  assert.equal(loading(app), false);
});

test('a song Spotify can not play is skipped, and the message says why', async (t) => {
  const app = await openApp(t, {
    saved: { player: { queue: [entry('a'), entry('b')], index: 0, autoplay: 'off' } },
    startSpotify: (id) => {
      if (id === 'a') throw Object.assign(new Error('not available in your country'), { code: 'UNPLAYABLE' });
    },
  });
  app.$('#btnPlay').click();
  await playing(app, 'b');
  assert.ok(app.toasts().includes("Can't play “Song a” on Spotify (not available in your country) — skipping."));
});

test('a YouTube player error skips to the next song', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: [entry('a', { source: 'youtube' }), entry('b')], index: 0, autoplay: 'off' } } });
  app.$('#btnPlay').click();
  await app.until(() => app.youtube.calls.some(([name, id]) => name === 'loadVideoById' && id === 'a'), 'the video to load');
  app.youtube.error(5);
  await playing(app, 'b');
  assert.ok(app.toasts().includes("Can't play “Song a” on YouTube (player error) — skipping."));
});

test('switching from Spotify to YouTube pauses Spotify', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: [entry('a'), entry('b', { source: 'youtube' })], index: 0, autoplay: 'off' } } });
  app.$('#btnPlay').click();
  await playing(app, 'a');
  const before = app.called('POST /api/spotify/control').length;
  app.$('#btnNext').click();
  await app.until(() => app.youtube.calls.some(([name, id]) => name === 'loadVideoById' && id === 'b'), 'the video to load');
  app.youtube.state(1);
  await playing(app, 'b');
  assert.ok(app.called('POST /api/spotify/control').slice(before).some((c) => c.body.action === 'pause'));
});

test('repeat decides what follows the last song', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: [entry('a'), entry('b')], index: 1, autoplay: 'off' } } });
  app.$('#btnPlay').click();
  await playing(app, 'b');

  await app.get(`P.repeat = 'all'`);
  await app.get('onTrackEnded()');
  await playing(app, 'a');

  await app.get(`P.repeat = 'one'`);
  await app.get('onTrackEnded()');
  await playing(app, 'a');

  await app.get(`P.repeat = 'off'`);
  await app.get('playIndex(1)');
  await app.get('onTrackEnded()');
  await app.until(() => app.get('!P.playing && !P.loaded'), 'playback to stop');
});
