'use strict';
/* Opens the real UI (index.html and its scripts, in their order) in jsdom. The backend, the window's message channel,
   and YouTube's player are faked; Spotify needs no fake of its own, because the UI only reaches it through /api. */

const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { JSDOM } = require('jsdom');

const WWWROOT = path.join(__dirname, '../../src/Maestro/wwwroot');

const song = (id, extra = {}) => ({ source: 'spotify', id, title: `Song ${id}`, artist: `Artist ${id}`, art: '', duration: 200000, ...extra });
const entry = (id, extra = {}) => ({ qid: `q-${id}`, ...song(id, extra) });

/** What the backend answers unless a test says otherwise. Its Spotify app plays whatever it's told to. */
function defaultRoutes(startSpotify = () => {}) {
  const playlists = [];
  const spotify = { uri: null, playing: false, position: 0, duration: 200000 };
  return {
    'GET /api/status': { platform: 'win32', spotify: { supported: true, exe: 'Spotify.exe', connected: true, autostart: { exists: false, enabled: false } } },
    'GET /api/playlists': () => playlists,
    'POST /api/playlists': (body) => {
      const pl = { ...body, id: body.id || `pl-${playlists.length + 1}` };
      const i = playlists.findIndex((p) => p.id === pl.id);
      if (i >= 0) playlists[i] = pl;
      else playlists.push(pl);
      return pl;
    },
    'GET /api/favorites': [],
    'GET /api/settings': { youtubeApiKey: '', spotifyExePath: '', hideSpotify: true, closeSpotifyOnExit: true },
    'GET /api/update': { current: '0.0.0', latest: '0.0.0', available: false, phase: 'idle' },
    'GET /api/chat': { agents: [], access: { level: 'recommended', custom: [], recommended: [], capabilities: [] } },
    'GET /api/home/spotify': { connected: true, items: [] },
    'GET /api/home/radio': { lists: { spotify: [], youtube: [], soundcloud: [] } },
    'GET /api/radio': { items: [] },
    'GET /api/search': { items: [] },
    'GET /api/spotify/state': () => ({ connected: true, ...spotify }),
    'POST /api/spotify/play': async ({ id }) => {
      const instead = await startSpotify(id);
      if (instead) return instead;
      Object.assign(spotify, { uri: 'spotify:track:' + id, playing: true });
      return { ok: true, state: { ...spotify } };
    },
    'POST /api/spotify/control': ({ action }) => {
      if (action === 'pause') spotify.playing = false;
      if (action === 'resume') spotify.playing = true;
      return { ok: true };
    },
    'PUT /api/saved/player': { ok: true },
    'PUT /api/saved/listens': { ok: true },
  };
}

/**
 * @param saved what %APPDATA%\Maestro holds: { player: { queue, index, ... }, listens }
 * @param routes answers by "METHOD /path": a value, or a function of the request's body and query that returns or throws one
 * @param startSpotify runs when Spotify is told to play a song id: it can take its time, throw, or return another answer
 */
async function openApp(t, { saved = {}, routes = {}, startSpotify } = {}) {
  const dom = new JSDOM(fs.readFileSync(path.join(WWWROOT, 'index.html'), 'utf8'), {
    url: 'https://maestro.app/',
    runScripts: 'outside-only',
    pretendToBeVisual: true,
  });
  const { window } = dom;
  const { document } = window;
  const context = dom.getInternalVMContext();
  // Requests go unanswered once the test is over, so nothing runs on in a closed window.
  let over = false;
  t.after(async () => {
    over = true;
    await new Promise(setImmediate);
    window.close();
  });

  const calls = []; // every request the UI makes
  const answers = { ...defaultRoutes(startSpotify), ...routes };
  window.fetch = async (url, { method = 'GET', body } = {}) => {
    const { pathname, searchParams } = new URL(url, window.location.href);
    const request = { route: `${method} ${pathname}`, query: Object.fromEntries(searchParams), body: body && JSON.parse(body) };
    calls.push(request);
    const answer = answers[request.route];
    const reply = (status, data) =>
      over ? new Promise(() => {}) : { ok: status === 200, status, json: async () => vm.runInContext(`(${JSON.stringify(data ?? null)})`, context) };
    if (answer === undefined) return reply(404, { error: `No fake for ${request.route}` });
    try {
      return reply(200, typeof answer === 'function' ? await answer(request.body, request.query) : answer);
    } catch (err) {
      return reply(409, { error: err.message, code: err.code });
    }
  };

  const posted = []; // messages to the window
  const listeners = [];
  window.chrome = { webview: { postMessage: (m) => posted.push(m), addEventListener: (_, fn) => listeners.push(fn) } };
  const send = (data) => listeners.forEach((fn) => fn({ data }));

  // What jsdom doesn't have.
  Object.assign(window.HTMLDialogElement.prototype, {
    showModal() {
      this.open = true;
    },
    close(value) {
      if (value !== undefined) this.returnValue = value;
      this.open = false;
      this.dispatchEvent(new window.Event('close'));
    },
  });

  const youtube = { calls: [] };
  window.YT = {
    Player: class {
      constructor(_, { events }) {
        youtube.state = (data) => events.onStateChange({ data });
        youtube.error = (data) => events.onError({ data });
        for (const name of ['loadVideoById', 'cueVideoById', 'playVideo', 'pauseVideo', 'stopVideo', 'seekTo', 'setVolume', 'mute', 'unMute'])
          this[name] = (...args) => youtube.calls.push([name, ...args]);
        this.getCurrentTime = () => 0;
        this.getDuration = () => 200;
        setImmediate(() => events.onReady());
      }
    },
  };

  window.maestroSaved = structuredClone(saved);
  for (const script of document.querySelectorAll('script[src]')) {
    const name = script.getAttribute('src');
    if (name === 'saved.js') continue; // MainForm.cs writes that one: window.maestroSaved, above
    new vm.Script(fs.readFileSync(path.join(WWWROOT, name), 'utf8'), { filename: name }).runInContext(context);
  }
  window.onYouTubeIframeAPIReady();

  const app = {
    window,
    document,
    calls,
    posted,
    send,
    youtube,
    $: (sel) => document.querySelector(sel),
    /** Evaluates an expression among the UI's own functions and state, and returns a plain copy of the result. */
    async get(expression) {
      const value = await vm.runInContext(expression, context);
      return value === undefined ? undefined : JSON.parse(JSON.stringify(value));
    },
    queue: () => app.get('P.queue.map((e) => e.id)'),
    toasts: () => [...document.querySelectorAll('.toast')].map((el) => el.textContent),
    called: (route) => calls.filter((c) => c.route === route),
    /** Waits for something the UI does on its own. */
    async until(check, what = String(check)) {
      for (const end = Date.now() + 3000; Date.now() < end; ) {
        if (await check()) return;
        await new Promise((r) => setTimeout(r, 10));
      }
      throw new Error(`Timed out waiting for: ${what}`);
    },
  };
  await app.until(() => app.get('state.favorites !== null && !homeLoading'), 'the UI to load');
  return app;
}

/** A promise a test settles by hand. */
function deferred() {
  const d = {};
  d.promise = new Promise((resolve, reject) => Object.assign(d, { resolve, reject }));
  return d;
}

module.exports = { openApp, song, entry, deferred };
