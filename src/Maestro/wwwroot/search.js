'use strict';
/* The search view: all three services at once, or a pasted link. */

function renderSearchView() {
  const s = state.search;
  $('#main').innerHTML = `
    <div class="view-head">
      <form class="search-box${s.busy ? ' busy' : ''}" id="searchForm">
        ${icon('search', 18)}
        <input id="q" placeholder="Search songs — or paste a Spotify, YouTube, or SoundCloud link" value="${esc(s.q)}" autocomplete="off" spellcheck="false" />
        <div class="spin"></div>
      </form>
      <div class="seg" id="filter">
        ${['all', ...ALL_SOURCES].map((f) => `<button data-f="${f}" class="${s.filter === f ? 'on' : ''}">${{ all: 'All', ...SOURCE_LABEL }[f]}</button>`).join('')}
      </div>
    </div>
    <div class="view-body" id="searchBody"></div>`;
  renderSearchBody();
  const input = $('#q');
  if (!s.q) input.focus();
}

function renderSearchBody() {
  const s = state.search;
  const body = $('#searchBody');
  if (!body) return;
  $('#searchForm')?.classList.toggle('busy', s.busy);

  if (s.resolved) {
    const r = s.resolved;
    body.innerHTML = `
      <div class="col-title">${sourceBadge(r.items[0]?.source || 'youtube')} ${esc(r.title)} <span class="sub" style="color:var(--muted);font-weight:400">· ${r.items.length} track${r.items.length === 1 ? '' : 's'}${r.truncated ? ' (first 100)' : ''}</span></div>
      <div class="actions" style="margin: 0 8px 12px">
        <button class="btn primary" id="rPlay">${icon('play', 16)} Play all</button>
        <button class="btn ghost" id="rQueue">Add to queue</button>
        <button class="btn ghost" id="rSave">Save as playlist</button>
      </div>
      <ul class="tracks" data-list="resolved">${r.items.map((it, i) => trackRow(it, { ctx: 'results', index: i, numbered: r.items.length > 1 })).join('')}</ul>`;
    $('#rPlay').onclick = () => playList(r.items, 0);
    $('#rQueue').onclick = () => (addToQueue(r.items), toast(`Added ${r.items.length} tracks to queue`));
    $('#rSave').onclick = () => createPlaylist(r.items, r.title);
    return;
  }

  const has = ALL_SOURCES.some((src) => s.results[src]);
  if (!has && !s.busy) {
    body.innerHTML = `<div class="placeholder">
      <h2>Play Spotify, YouTube, and SoundCloud in one queue</h2>
      <div>Search all three at once, or paste any link.</div>
      <div class="tips">
        <div>${sourceBadge('spotify')} &nbsp;open.spotify.com/track/… · /album/… · /playlist/…</div>
        <div>${sourceBadge('youtube')} &nbsp;youtube.com/watch?v=… · youtu.be/… · playlist?list=…</div>
        <div>${sourceBadge('soundcloud')} &nbsp;soundcloud.com/…/… · /sets/… · on.soundcloud.com/…</div>
        <div style="color:var(--dim);margin-top:6px">Tip: drag tracks onto a playlist in the sidebar. Space = play/pause.</div>
      </div></div>`;
    return;
  }

  const col = (source) => {
    const r = s.results[source];
    let inner;
    if (r === null) inner = `<div class="col-msg">${s.busy ? 'Searching…' : ''}</div>`;
    else if (r.error) {
      const fix =
        r.code === 'NEEDS_RESTART'
          ? '<br><button class="btn ghost" data-restart-spotify>Restart Spotify</button>'
          : r.code === 'NO_SPOTIFY'
            ? '<br><button class="btn ghost" data-open-settings>Open settings</button>'
            : '';
      inner = `<div class="col-msg">${esc(r.error)}${fix}</div>`;
    } else if (!r.length) inner = '<div class="col-msg">No results.</div>';
    else inner = `<ul class="tracks" data-list="${source}">${r.map((it, i) => trackRow(it, { ctx: 'results', index: i, badge: false })).join('')}</ul>`;
    return `<section><div class="col-title">${icon(source, 18)} ${sourceLabel(source)}</div>${inner}</section>`;
  };
  const sources = s.filter === 'all' ? ALL_SOURCES : [s.filter];
  body.innerHTML = `<div class="cols ${sources.length === 1 ? 'single' : ''}">${sources.map(col).join('')}</div>`;
}

let searchSeq = 0;
async function runSearch(q) {
  const s = state.search;
  s.q = q.trim();
  const seq = ++searchSeq;
  if (!s.q) {
    s.results = { spotify: null, youtube: null, soundcloud: null };
    s.resolved = null;
    s.busy = false;
    return renderSearchBody();
  }

  if (looksLikeUrl(s.q)) {
    s.busy = true;
    renderSearchBody();
    try {
      const r = await api('/api/resolve', { method: 'POST', body: { url: s.q } });
      if (seq !== searchSeq) return;
      if (!r.items.length) throw new Error('No playable tracks found at that link.');
      s.resolved = r;
    } catch (err) {
      if (seq !== searchSeq) return;
      toast(err.message, { error: true, ms: 5000 });
    }
    s.busy = false;
    return renderSearchBody();
  }

  s.resolved = null;
  const sources = s.filter === 'all' ? ALL_SOURCES : [s.filter];
  s.results = { spotify: null, youtube: null, soundcloud: null };
  s.busy = true;
  renderSearchBody();
  await Promise.all(
    sources.map(async (source) => {
      let res;
      try {
        res = (await api(`/api/search?source=${source}&q=${encodeURIComponent(s.q)}`)).items;
      } catch (err) {
        res = { error: err.message, code: err.code };
      }
      if (seq !== searchSeq) return;
      s.results[source] = res;
      renderSearchBody();
    }),
  );
  if (seq !== searchSeq) return;
  s.busy = false;
  renderSearchBody();
}
