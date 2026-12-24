'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { openApp, song, entry } = require('./harness');

const HOSTILE = '<img src="x" onerror="alert(1)">';

test('every view opens from the sidebar', async (t) => {
  const app = await openApp(t, {
    saved: { player: { queue: [entry('a')], index: 0, autoplay: 'off' }, listens: [{ ...song('heard'), plays: 2 }] },
    routes: { 'GET /api/playlists': [{ id: 'p1', name: 'Road trip', items: [song('b')] }], 'GET /api/favorites': [song('c')] },
  });
  const main = app.$('#main');
  const show = (selector) => {
    app.$(selector).click();
    return main.textContent;
  };
  assert.match(show('[data-view="home"]'), /Recently played[\s\S]*Song heard[\s\S]*Road trip/);
  assert.match(show('[data-view="queue"]'), /Now playing[\s\S]*Song a/);
  assert.match(show('[data-view="favorites"]'), /Favorites[\s\S]*Song c/);
  assert.match(show('[data-pl="p1"]'), /Road trip[\s\S]*Song b/);
  assert.match(show('[data-view="search"]'), /Play Spotify, YouTube, and SoundCloud in one queue/);
});

test('song titles are shown as text, never as HTML', async (t) => {
  const bad = { title: HOSTILE, artist: HOSTILE };
  const app = await openApp(t, {
    saved: { player: { queue: [entry('a', bad), entry('b', bad)], index: 0, autoplay: 'off' }, listens: [{ ...song('h', bad), plays: 1 }] },
    routes: { 'GET /api/playlists': [{ id: 'p1', name: HOSTILE, items: [song('b', bad)] }], 'GET /api/favorites': [song('c', bad)] },
  });
  for (const view of ['[data-view="home"]', '[data-view="queue"]', '[data-view="favorites"]', '[data-pl="p1"]']) {
    app.$(view).click();
    assert.ok(app.$('#main').textContent.includes(HOSTILE), view);
    assert.equal(app.$('img[src="x"]'), null, view);
  }
});

test('search shows each service, and one failing does not hide the others', async (t) => {
  const app = await openApp(t, {
    routes: {
      'GET /api/search': (_, { source }) => {
        if (source === 'spotify') throw Object.assign(new Error('Spotify is running without Maestro support.'), { code: 'NEEDS_RESTART' });
        return { items: [song(`from-${source}`, { source })] };
      },
    },
  });
  app.$('[data-view="search"]').click();
  await app.get(`runSearch('daft punk')`);
  const text = app.$('#searchBody').textContent;
  assert.match(text, /Song from-youtube/);
  assert.match(text, /Song from-soundcloud/);
  assert.match(text, /without Maestro support/);
  assert.ok(app.$('[data-restart-spotify]'));
});

test('a pasted link is resolved instead of searched', async (t) => {
  const app = await openApp(t, { routes: { 'POST /api/resolve': { title: 'Discovery', items: [song('a'), song('b')] } } });
  app.$('[data-view="search"]').click();
  await app.get(`runSearch('https://open.spotify.com/album/x')`);
  assert.match(app.$('#searchBody').textContent, /Discovery[\s\S]*2 tracks/);
  assert.equal(app.called('GET /api/search').length, 0);
});

test('the heart adds a song to favorites', async (t) => {
  const app = await openApp(t, {
    saved: { player: { queue: [entry('a')], index: 0, autoplay: 'off' } },
    routes: { 'PUT /api/favorites': ({ item, favorite }) => (favorite ? [item] : []) },
  });
  const heart = app.$('.player [data-favorite-current]');
  heart.click();
  await app.until(() => heart.getAttribute('aria-pressed') === 'true', 'the heart to fill');
  assert.equal(app.$('#favoritesCount').textContent, '1');
});

test('settings open with the saved values and send back what changed', async (t) => {
  const app = await openApp(t, { routes: { 'PUT /api/settings': {} } });
  app.$('#openSettings').click();
  await app.until(() => app.$('#settingsDialog').open, 'settings to open');
  const hide = app.$('[name="hideSpotify"]');
  assert.equal(hide.checked, true);
  hide.checked = false;
  app.$('#settingsDialog').close('save');
  await app.until(() => app.called('PUT /api/settings').length === 1, 'settings to be saved');
  assert.equal(app.called('PUT /api/settings')[0].body.hideSpotify, false);
});
