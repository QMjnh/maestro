'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { openApp, entry, song } = require('./harness');

/** Runs a tool the way Agent.cs does: a message in, a message back. */
let nextId = 0;
async function call(app, tool, args = {}) {
  const id = ++nextId;
  app.send({ agent: { id, tool, args } });
  const reply = () => app.posted.find((m) => m.agentReply?.id === id)?.agentReply;
  await app.until(reply, `${tool} to answer`);
  return reply();
}

test('agents see and change the same queue as the window', async (t) => {
  const app = await openApp(t, { saved: { player: { queue: ['a', 'b', 'c'].map((id) => entry(id)), index: 0, autoplay: 'off' } } });
  const queue = await call(app, 'get_queue');
  assert.deepEqual(queue.result.tracks.map((x) => x.id), ['a', 'b', 'c']);
  const removed = await call(app, 'remove_from_queue', { positions: [1, 2] });
  assert.deepEqual({ ...removed.result }, { removed: 2, queueLength: 1, queuePosition: 0 });
  assert.deepEqual(await app.queue(), ['a']);
});

test('an agent can add a song it only knows by source and id from search', async (t) => {
  const app = await openApp(t, { routes: { 'GET /api/search': (_, { source }) => ({ items: source === 'spotify' ? [song('found')] : [] }) } });
  await call(app, 'search', { query: 'something' });
  const added = await call(app, 'add_to_queue', { tracks: [{ source: 'spotify', id: 'found' }] });
  assert.equal(added.ok, true);
  assert.equal(await app.get('P.queue[0].title'), 'Song found');
});

test('bad calls get an explanation', async (t) => {
  const app = await openApp(t);
  assert.match((await call(app, 'no_such_tool')).error, /Unknown tool/);
  assert.match((await call(app, 'constructor')).error, /Unknown tool/);
  assert.match((await call(app, 'set_player_options', { volume: 101 })).error, /volume must be a whole number from 0 to 100/);
  assert.match((await call(app, 'get_playlist', { playlist: 'Nope' })).error, /No playlist called “Nope”/);
});

test('an agent that fails to start can be retried', async (t) => {
  let tries = 0;
  const app = await openApp(t, {
    routes: {
      'POST /api/chat/connect': () => {
        if (++tries === 1) throw new Error("Couldn't start Claude");
        return { agent: 'claude-acp', sessionId: 's1', connected: true, configOptions: [] };
      },
    },
  });
  app.$('#btnAgent').click();
  await app.until(() => app.$('.agent-card.error'), 'the error card');
  assert.match(app.$('.agent-card.error').textContent, /Couldn't start Claude/);
  app.$('[data-chat-retry]').click();
  await app.until(() => app.get(`chat.status === 'ready'`), 'the agent to start');
  assert.equal(app.$('.agent-card'), null);
});

test('an agent that needs Node.js offers a link to it', async (t) => {
  const app = await openApp(t, {
    routes: { 'POST /api/chat/connect': { agent: 'claude-acp', needsInstall: { message: "Claude isn't installed yet.", detail: '', needsNode: true } } },
  });
  app.$('#btnAgent').click();
  await app.until(() => app.$('[data-open-node]'), 'the Node.js button');
});
