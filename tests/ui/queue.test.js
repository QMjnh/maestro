'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { openApp, entry, song } = require('./harness');

const open = (t, ids, index = 0, player = {}) => openApp(t, { saved: { player: { queue: ids.map((id) => entry(id)), index, autoplay: 'off', ...player } } });
const currentId = (app) => app.get('current()?.id');

test('songs you add go after the queue, or right after the current song', async (t) => {
  const app = await open(t, ['a', 'b']);
  await app.get(`addToQueue([${JSON.stringify(song('last'))}])`);
  await app.get(`addToQueue([${JSON.stringify(song('next'))}], { playNext: true })`);
  assert.deepEqual(await app.queue(), ['a', 'next', 'b', 'last']);
});

test('songs you add go ahead of the ones autoplay picked', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: [entry('a'), entry('auto', { auto: true })], index: 0, autoplay: 'off' } } });
  await app.get(`addToQueue([${JSON.stringify(song('mine'))}])`);
  assert.deepEqual(await app.queue(), ['a', 'mine', 'auto']);
});

test('removing or moving other songs keeps the current one', async (t) => {
  const app = await open(t, ['a', 'b', 'c', 'd'], 2);
  await app.get('removeFromQueue(0)');
  assert.equal(await currentId(app), 'c');
  await app.get('moveInQueue(2, 0)');
  assert.deepEqual(await app.queue(), ['d', 'b', 'c']);
  assert.equal(await currentId(app), 'c');
});

test('turning shuffle off brings the order back, with what changed meanwhile', async (t) => {
  const ids = ['a', 'b', 'c', 'd', 'e', 'f'];
  const app = await open(t, ids);
  app.$('#btnShuffle').click();
  assert.deepEqual((await app.queue()).toSorted(), ids);
  assert.equal(await currentId(app), 'a');
  await app.get(`removeFromQueue(P.queue.findIndex((e) => e.id === 'd'))`);
  await app.get(`addToQueue([${JSON.stringify(song('g'))}])`);
  app.$('#btnShuffle').click();
  assert.deepEqual(await app.queue(), ['a', 'b', 'c', 'e', 'f', 'g']);
  assert.equal(await currentId(app), 'a');
});

test('clearing keeps the current song', async (t) => {
  const app = await open(t, ['a', 'b', 'c'], 1);
  app.$('[data-view="queue"]').click();
  app.$('#qClear').click();
  assert.deepEqual(await app.queue(), ['b']);
});

test('autoplay refills a short queue without repeating songs', async (t) => {
  const app = await openApp(t, {
    saved: { player: { queue: [entry('a')], index: 0, autoplay: 'same' } },
    routes: { 'GET /api/radio': { items: [song('a'), song('b'), song('c'), song('b')] } },
  });
  await app.get('topUpAutoplay()');
  assert.deepEqual(await app.queue(), ['a', 'b', 'c']);
  assert.deepEqual(await app.get('P.queue.map((e) => !!e.auto)'), [false, true, true]);
});

test('the queue is saved after a change', async (t) => {
  const app = await open(t, ['a', 'b']);
  await app.get('removeFromQueue(1)');
  await app.until(() => app.called('PUT /api/saved/player').length > 0, 'the queue to be saved');
  assert.deepEqual(app.called('PUT /api/saved/player').at(-1).body.queue.map((e) => e.id), ['a']);
});
