'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { openApp } = require('./harness');

const calls = (app, name, cases) =>
  Promise.all(cases.map(async ([args, want]) => assert.deepEqual(await app.get(`${name}(...${JSON.stringify(args)})`), want, `${name}(${JSON.stringify(args)})`)));

test('times, links, and titles', async (t) => {
  const app = await openApp(t);
  await calls(app, 'fmt', [
    [[0], '0:00'],
    [[65000], '1:05'],
    [[3725000], '1:02:05'],
    [[-1], '0:00'],
    [[null], '0:00'],
  ]);
  await calls(app, 'looksLikeUrl', [
    [['https://youtu.be/dQw4w9WgXcQ'], true],
    [['spotify:track:4uLU6hMCjMI75M1A2tKUQC'], true],
    [['music.youtube.com/watch?v=x'], true],
    [['on.soundcloud.com/abc'], true],
    [['daft punk one more time'], false],
  ]);
  await calls(app, 'titleMatches', [
    [['One More Time', 'One More Time - Remastered 2021'], true],
    [['Beyoncé (Live)', 'beyonce'], true],
    [['One More Time', 'Aerodynamic'], false],
    [['', ''], false],
  ]);
});

test('agent replies are formatted without letting HTML through', async (t) => {
  const app = await openApp(t);
  await calls(app, 'chatHtml', [
    [['**Playing** `a`'], '<b>Playing</b> <code>a</code>'],
    [['[Maestro](https://example.com)'], '<a href="https://example.com" target="_blank" rel="noreferrer">Maestro</a>'],
    [['[x](javascript:alert(1))'], '[x](javascript:alert(1))'],
    [['<script>'], '&lt;script&gt;'],
  ]);
});
