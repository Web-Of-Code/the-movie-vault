// Vault Mobile (phase 107): the vaults on a phone or tablet, from the master's TV API (docs/tv-api.md).
// Plain JavaScript, no build step. Served by the master at /app/; installed from the browser ("Add to Home Screen").
'use strict';

(() => {
  const APP_VERSION = '__VAULT_MOBILE_VERSION__';
  const TICK_MS = 10000;
  const HLS_IDLE_RESTART_MS = 45000; // the master ends an HLS session nobody asked anything of for a minute
  const FILE_IDLE_RESTART_MS = 14 * 60000; // and deletes an MP4 nobody asked anything of for 15 minutes
  const FILE_POLL_MS = 1000;

  // --- small helpers -----------------------------------------------------------------------------

  const $ = (id) => document.getElementById(id);

  /** Builds an element: h('div', {class: 'x', onclick: f}, child, 'text', ...). Text is never parsed as HTML. */
  function h(tag, attrs, ...children) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v == null || v === false) continue;
      if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
      else if (k === 'class') el.className = v;
      else if (k === 'style') el.style.cssText = v;
      else el.setAttribute(k, v === true ? '' : v);
    }
    for (const c of children.flat()) {
      if (c == null || c === false) continue;
      el.append(c instanceof Node ? c : String(c));
    }
    return el;
  }

  function clock(seconds) {
    seconds = Math.max(0, Math.floor(seconds || 0));
    const hh = Math.floor(seconds / 3600), mm = Math.floor(seconds / 60) % 60, ss = seconds % 60;
    return (hh ? hh + ':' + String(mm).padStart(2, '0') : mm) + ':' + String(ss).padStart(2, '0');
  }

  const fold = (s) => (s || '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();

  // --- settings and the token --------------------------------------------------------------------

  const store = {
    get token() { return localStorage.getItem('vm.token') || ''; },
    set token(v) { v ? localStorage.setItem('vm.token', v) : localStorage.removeItem('vm.token'); },
    get server() { return localStorage.getItem('vm.server') || 'Vault PC'; },
    set server(v) { localStorage.setItem('vm.server', v); },
    get device() { return localStorage.getItem('vm.device') || ''; },
    set device(v) { localStorage.setItem('vm.device', v); },
    get quality() { return localStorage.getItem('vm.quality') || (isTablet() ? '1080' : '720'); },
    set quality(v) { localStorage.setItem('vm.quality', v); },
  };

  function isTablet() {
    return Math.min(screen.width, screen.height) >= 600;
  }

  function guessDeviceName() {
    const ua = navigator.userAgent;
    if (/iPhone/.test(ua)) return 'iPhone';
    if (/iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return 'iPad';
    if (/Android/.test(ua)) return isTablet() ? 'Android tablet' : 'Android phone';
    return 'Browser';
  }

  /** The cap for converted streams. Only through Tailscale (HTTPS): on the home network's plain address, none. */
  function maxKbps() {
    if (location.protocol !== 'https:') return 0;
    return store.quality === '1080' ? 8000 : 4000;
  }

  // --- the API -----------------------------------------------------------------------------------

  class ApiError extends Error {
    constructor(status, message) { super(message); this.status = status; }
  }

  async function api(path, options = {}) {
    const headers = Object.assign({}, options.headers);
    if (store.token) headers.Authorization = 'Bearer ' + store.token;
    let response;
    try {
      response = await fetch(path, Object.assign({}, options, { headers, cache: 'no-store' }));
    } catch {
      throw new ApiError(0, `Can't reach ${store.server}. Is it on, and is Tailscale connected?`);
    }
    let body = null;
    try { body = await response.json(); } catch { /* not JSON */ }
    if (response.status === 401 && path !== '/tv/v1/pair') {
      store.token = '';
      showPairing('This device is not paired (any more). Type the code from the hub’s Menu.');
      throw new ApiError(401, 'not paired');
    }
    if (!response.ok) throw new ApiError(response.status, (body && body.error) || `${response.status} ${response.statusText}`);
    return body;
  }

  /** A URL for an element that cannot send headers (img, video, track): the token goes in the query. */
  function withToken(url) {
    if (!url) return url;
    return url + (url.includes('?') ? '&' : '?') + 't=' + encodeURIComponent(store.token);
  }

  // Catalog data, kept for the session.
  const cache = { vaults: null, titles: new Map(), info: null };

  async function vaults(fresh) {
    if (!cache.vaults || fresh) cache.vaults = await api('/tv/v1/vaults');
    return cache.vaults;
  }

  async function titles(vaultId) {
    if (!cache.titles.has(vaultId)) {
      const p = api(`/tv/v1/vaults/${encodeURIComponent(vaultId)}/titles`);
      cache.titles.set(vaultId, p);
      p.catch(() => cache.titles.delete(vaultId));
    }
    return cache.titles.get(vaultId);
  }

  // --- what this browser plays -------------------------------------------------------------------

  let capsText = null;

  /** The caps for plans (docs/tv-api.md, "Browser playback"): the codecs and file types this browser plays, and hls. */
  function caps() {
    if (capsText) return capsText;
    const v = document.createElement('video');
    const ok = (type) => { try { return v.canPlayType(type) !== ''; } catch { return false; } };
    const list = ['mp4', 'hls', 'file'];
    if (ok('video/mp4; codecs="avc1.640028"')) list.push('avc');
    if (ok('video/mp4; codecs="hvc1.1.6.L120.90"')) list.push('hevc');
    if (ok('video/mp4; codecs="hvc1.2.4.L120.90"')) list.push('hevc10');
    if (ok('video/webm; codecs="vp9"') || ok('video/mp4; codecs="vp09.00.10.08"')) list.push('vp9');
    if (ok('video/webm; codecs="vp8"')) list.push('vp8');
    if (ok('video/mp4; codecs="av01.0.05M.08"')) list.push('av1');
    if (ok('audio/mp4; codecs="mp4a.40.2"')) list.push('aac');
    if (ok('audio/mpeg')) list.push('mp3');
    if (ok('audio/webm; codecs="opus"') || ok('audio/mp4; codecs="opus"')) list.push('opus');
    if (ok('audio/webm; codecs="vorbis"')) list.push('vorbis');
    if (ok('audio/flac') || ok('audio/mp4; codecs="flac"')) list.push('flac');
    if (ok('audio/mp4; codecs="ac-3"')) list.push('ac3');
    if (ok('audio/mp4; codecs="ec-3"')) list.push('eac3');
    if (ok('video/webm')) list.push('webm');
    if (ok('video/quicktime')) list.push('mov');
    if (!list.includes('avc')) list.push('avc'); // every browser that runs this app decodes H.264
    if (!list.includes('aac')) list.push('aac');
    capsText = list.join(',');
    return capsText;
  }

  // Safari and Chrome (141 and later, Android included) play HLS themselves; no hls.js is needed.
  const nativeHls = () => document.createElement('video').canPlayType('application/vnd.apple.mpegurl') !== '';

  // --- the shell: bar, banner, routes ------------------------------------------------------------

  const view = $('view');
  let renderId = 0;

  function setBar(title, back) {
    $('heading').textContent = title;
    $('back').hidden = !back;
    document.title = title === 'The Movie Vault' ? title : `${title} · The Movie Vault`;
  }

  function banner(text, onclick, kind) {
    const b = $('banner');
    if (!text) { b.hidden = true; b.onclick = null; return; }
    b.textContent = text;
    b.className = kind || '';
    b.onclick = onclick || null;
    b.hidden = false;
  }

  function fail(error) {
    if (error && error.status === 401) return;
    view.replaceChildren(h('div', { class: 'empty' }, error.message || String(error),
      h('div', {}, h('button', { class: 'button', style: 'margin-top:16px', onclick: () => route() }, 'Try again'))));
  }

  function route() {
    banner(null);
    const id = ++renderId;
    const current = () => id === renderId;
    if (!store.token) { showPairing(); return; }
    const parts = location.hash.replace(/^#\/?/, '').split('/').map(decodeURIComponent);
    window.scrollTo(0, 0);
    const done = (p) => p.catch((e) => current() && fail(e));
    switch (parts[0]) {
      case 'vault': return done(showVault(parts[1], current));
      case 'title': return done(showTitle(parts[1], parts[2], parts[3], current));
      case 'search': return done(showSearch(current));
      case 'settings': return done(showSettings(current));
      default: return done(showHome(current));
    }
  }

  function go(hash) {
    if (location.hash === hash) route();
    else location.hash = hash;
  }

  $('back').addEventListener('click', () => (history.length > 1 ? history.back() : go('#/')));
  $('search-button').addEventListener('click', () => go('#/search'));
  $('settings-button').addEventListener('click', () => go('#/settings'));
  window.addEventListener('hashchange', () => { if (!player.open) route(); });

  // --- pairing -----------------------------------------------------------------------------------

  function showPairing(message) {
    renderId++;
    setBar('The Movie Vault', false);
    $('search-button').hidden = $('settings-button').hidden = true;
    const code = h('input', { class: 'code', inputmode: 'numeric', autocomplete: 'one-time-code', maxlength: '7', placeholder: '000 000' });
    const name = h('input', { value: store.device || guessDeviceName(), maxlength: '40' });
    const error = h('div', { class: 'error' }, message && !message.startsWith('This device') ? message : '');
    const button = h('button', { class: 'button primary' }, 'Pair');
    const form = h('form', { class: 'panel', onsubmit: async (e) => {
      e.preventDefault();
      error.textContent = '';
      button.disabled = true;
      try {
        const body = new URLSearchParams({ code: code.value.replace(/\s/g, ''), device: name.value.trim() || guessDeviceName(), kind: 'browser' });
        const answer = await api('/tv/v1/pair', { method: 'POST', body, headers: { 'Content-Type': 'application/x-www-form-urlencoded' } });
        store.token = answer.token;
        store.server = answer.name || store.server;
        store.device = answer.device || name.value.trim();
        cache.vaults = null;
        cache.titles.clear();
        $('search-button').hidden = $('settings-button').hidden = false;
        go('#/');
      } catch (ex) {
        error.textContent = ex.status === 403 ? 'Wrong code: check the hub and try again.' : ex.message;
      } finally {
        button.disabled = false;
      }
    } },
      h('img', { class: 'logo', src: 'icons/icon-192.png', alt: '' }),
      h('h2', {}, 'Pair this device'),
      h('p', {}, message && message.startsWith('This device') ? message
        : 'On Vault PC, open Menu on the hub: it shows a 6-digit code. Type it here, once.'),
      h('label', {}, 'Code'), code,
      h('label', {}, 'This device’s name'), name,
      button, error);
    view.replaceChildren(form);
    api('/tv/v1/info').then((info) => { store.server = info.name || store.server; }).catch(() => {});
  }

  // --- cards -------------------------------------------------------------------------------------

  function art(url, alt) {
    const box = h('div', { class: 'art' }, h('span', { class: 'fallback' }, alt || ''));
    if (url) {
      const img = h('img', { src: withToken(url), alt: '', loading: 'lazy', decoding: 'async' });
      img.addEventListener('error', () => img.remove());
      box.append(img);
    }
    return box;
  }

  function progressBar(fraction) {
    if (!(fraction > 0)) return null;
    return h('div', { class: 'bar' }, h('i', { style: `width:${Math.min(100, Math.round(fraction * 100))}%` }));
  }

  function titleCard(vaultId, t, sub) {
    const card = h('button', { class: 'card' + (t.inVault === false ? ' missing' : ''),
      onclick: () => go(`#/title/${encodeURIComponent(vaultId)}/${encodeURIComponent(t.pack)}/${encodeURIComponent(t.entry)}`) },
      art(t.poster, t.title),
      h('div', { class: 'name' }, t.title),
      h('div', { class: 'sub' }, sub || (t.year ? String(t.year) : '')));
    return card;
  }

  // --- home --------------------------------------------------------------------------------------

  async function showHome(current) {
    setBar(store.server, false);
    view.replaceChildren(h('div', { class: 'loading' }, 'Loading…'));
    const [list, cont] = await Promise.all([vaults(true), api('/tv/v1/continue').catch(() => [])]);
    if (!current()) return;
    const rows = [];
    if (cont.length) {
      rows.push(h('section', { class: 'row' },
        h('div', { class: 'row-head' }, h('h2', {}, 'Continue Watching')),
        h('div', { class: 'strip' }, cont.map((c) => {
          const card = h('button', { class: 'card', onclick: () => {
            if (c.file) playFile({ vault: c.vault, pack: c.pack, entry: c.entry, file: c.file, title: c.title, subtitle: c.subtitle, positionMs: c.positionMs });
            else go(`#/title/${encodeURIComponent(c.vault)}/${encodeURIComponent(c.pack)}/${encodeURIComponent(c.entry)}`);
          } },
            art(c.poster, c.title),
            h('div', { class: 'name' }, c.title),
            h('div', { class: 'sub' }, c.file ? (c.subtitle || '') : 'Drive not plugged in'));
          card.querySelector('.art').append(progressBar(c.progress) || '');
          return card;
        }))));
    }
    rows.push(h('section', { class: 'row' },
      h('div', { class: 'row-head' }, h('h2', {}, 'Vaults'), h('span', { class: 'more' }, `${list.filter((v) => v.online).length} of ${list.length} online`)),
      h('div', { class: 'strip' }, list.map((v) => {
        const card = h('button', { class: 'card vault-card', onclick: () => go(`#/vault/${encodeURIComponent(v.id)}`) }, art(v.backdrop, ''));
        card.querySelector('.art').append(h('div', { class: 'label', style: `border-bottom:3px solid ${v.accent || 'var(--blue)'}` }, v.name));
        if (!v.online) card.append(h('div', { class: 'sub' }, 'Drive not plugged in'));
        return card;
      }))));
    // A row of titles per vault, loaded as it comes near the screen.
    const watcher = 'IntersectionObserver' in window ? new IntersectionObserver((entries) => {
      for (const e of entries) {
        if (!e.isIntersecting) continue;
        watcher.unobserve(e.target);
        e.target.dispatchEvent(new Event('load-row'));
      }
    }, { rootMargin: '600px 0px' }) : null;
    for (const v of list) {
      const strip = h('div', { class: 'strip' }, h('div', { class: 'loading', style: 'padding:30px 0' }, ''));
      const row = h('section', { class: 'row' },
        h('div', { class: 'row-head' },
          h('h2', { style: v.accent ? `color:${v.accent}` : null }, v.name),
          v.online ? null : h('span', { class: 'badge' }, 'offline'),
          h('button', { class: 'more', onclick: () => go(`#/vault/${encodeURIComponent(v.id)}`) }, `All ${v.titleCount || ''} ›`)),
        strip);
      row.addEventListener('load-row', async () => {
        try {
          const all = await titles(v.id);
          const shown = all.filter((t) => t.inVault !== false).slice(0, 30);
          strip.replaceChildren(...(shown.length ? shown.map((t) => titleCard(v.id, t)) : [h('div', { class: 'sub', style: 'padding:8px 0' }, 'No titles in this vault')]));
        } catch (e) {
          strip.replaceChildren(h('div', { class: 'sub' }, e.message));
        }
      }, { once: true });
      rows.push(row);
      if (watcher) watcher.observe(row); else row.dispatchEvent(new Event('load-row'));
    }
    view.replaceChildren(...rows);
  }

  // --- a vault -----------------------------------------------------------------------------------

  async function showVault(vaultId, current) {
    const list = await vaults();
    const v = list.find((x) => x.id === vaultId);
    setBar(v ? v.name : 'Vault', true);
    view.replaceChildren(h('div', { class: 'loading' }, 'Loading…'));
    const all = await titles(vaultId);
    if (!current()) return;
    const kinds = new Set(all.map((t) => t.kind));
    let filter = sessionStorage.getItem('vm.filter.' + vaultId) || 'all';
    let showMissing = false;
    const grid = h('div', { class: 'grid' });
    const chips = h('div', { class: 'chips' });
    function draw() {
      const chosen = all.filter((t) => (filter === 'all' || t.kind === filter) && (showMissing || t.inVault !== false));
      const missing = all.filter((t) => t.inVault === false).length;
      chips.replaceChildren(
        ...[['all', 'All'], ['film', 'Films'], ['series', 'Series']].filter(([k]) => k === 'all' || kinds.has(k)).map(([k, label]) =>
          h('button', { class: 'chip' + (filter === k ? ' on' : ''), onclick: () => { filter = k; sessionStorage.setItem('vm.filter.' + vaultId, k); draw(); } }, label)),
        missing ? h('button', { class: 'chip' + (showMissing ? ' on' : ''), onclick: () => { showMissing = !showMissing; draw(); } }, `Not in vault (${missing})`) : null);
      grid.replaceChildren(...(chosen.length ? chosen.map((t) => titleCard(vaultId, t)) : [h('div', { class: 'empty' }, 'Nothing here')]));
    }
    draw();
    view.replaceChildren(v && !v.online ? h('div', { class: 'empty', style: 'padding:12px' }, 'This vault’s drive is not plugged in: its titles show, but nothing plays.') : '', chips, grid);
  }

  // --- search ------------------------------------------------------------------------------------

  async function showSearch(current) {
    setBar('Search', true);
    const input = h('input', { type: 'search', placeholder: 'Titles in every vault', autocomplete: 'off', enterkeyhint: 'search' });
    const results = h('div', { class: 'grid' });
    const note = h('div', { class: 'empty' }, 'Loading the vaults…');
    view.replaceChildren(h('div', { class: 'search-box' }, input), note, results);
    input.focus();
    const list = await vaults();
    const everything = [];
    let next = 0;
    async function worker() {
      while (next < list.length) {
        const v = list[next++];
        try {
          for (const t of await titles(v.id)) everything.push({ v, t, key: fold(t.title) });
        } catch { /* skip a vault that fails */ }
      }
    }
    await Promise.all([worker(), worker(), worker(), worker()]);
    if (!current()) return;
    function draw() {
      const q = fold(input.value.trim());
      if (!q) { note.textContent = `${everything.length} titles in ${list.length} vaults`; note.hidden = false; results.replaceChildren(); return; }
      const words = q.split(/\s+/);
      const hits = everything.filter((x) => words.every((w) => x.key.includes(w)))
        .sort((a, b) => (a.key.startsWith(q) ? 0 : 1) - (b.key.startsWith(q) ? 0 : 1) || (a.t.inVault === false) - (b.t.inVault === false) || a.key.localeCompare(b.key))
        .slice(0, 120);
      note.hidden = hits.length > 0;
      note.textContent = 'Nothing found';
      results.replaceChildren(...hits.map((x) => titleCard(x.v.id, x.t, [x.t.year, x.v.name].filter(Boolean).join(' · '))));
    }
    input.addEventListener('input', draw);
    draw();
  }

  // --- a title -----------------------------------------------------------------------------------

  async function showTitle(vaultId, pack, entry, current) {
    setBar('', true);
    view.replaceChildren(h('div', { class: 'loading' }, 'Loading…'));
    let t;
    try {
      t = await api(`/tv/v1/vaults/${encodeURIComponent(vaultId)}/titles/${encodeURIComponent(pack)}/${encodeURIComponent(entry)}`);
    } catch (e) {
      if (e.status === 404) {
        const known = (await titles(vaultId).catch(() => [])).find((x) => x.pack === pack && x.entry === entry);
        setBar(known ? known.title : 'Title', true);
        view.replaceChildren(h('div', { class: 'empty' }, 'This vault’s drive is not plugged in, so this title can’t play now.'));
        return;
      }
      throw e;
    }
    if (!current()) return;
    setBar(t.title, true);
    const meta = [t.year, t.kind === 'series' ? 'Series' : null, (t.genres || []).slice(0, 3).join(', ')].filter(Boolean).join(' · ');
    const parts = [
      h('div', { class: 'hero' }, h('img', { class: 'backdrop', src: withToken(t.backdrop || t.poster), alt: '' })),
      h('div', { class: 'title-head' },
        h('img', { class: 'poster', src: withToken(t.poster), alt: '' }),
        h('div', {}, h('h2', {}, t.title), h('div', { class: 'meta' }, meta))),
    ];
    const base = { vault: vaultId, pack, entry, title: t.title, poster: t.poster };
    if (t.kind !== 'series' || !(t.seasons && t.seasons.length)) {
      const versions = (t.versions || []).filter((x) => x.file);
      if (!versions.length) parts.push(h('div', { class: 'actions' }, h('span', { class: 'meta' }, 'Not in the vault')));
      versions.forEach((ver, i) => {
        const p = ver.progress;
        const resume = p && !p.watched && p.positionMs > 30000 ? p.positionMs : 0;
        const label = versions.length > 1 ? ver.label || `Version ${i + 1}` : null;
        parts.push(h('div', { class: 'actions' },
          label ? h('div', { class: 'meta', style: 'width:100%' }, label) : null,
          h('button', { class: 'button primary', onclick: () => playFile(Object.assign({}, base, { file: ver.file, subtitle: label, positionMs: resume })) },
            '▶ ', resume ? `Resume from ${clock(resume / 1000)}` : 'Play'),
          resume ? h('button', { class: 'button', onclick: () => playFile(Object.assign({}, base, { file: ver.file, subtitle: label, positionMs: 0 })) }, 'Start over') : null,
          p && p.watched ? h('span', { class: 'meta', style: 'align-self:center' }, '✓ Watched') : null));
      });
      if (t.overview) parts.push(h('p', { class: 'overview' }, t.overview));
    } else {
      if (t.overview) parts.push(h('p', { class: 'overview' }, t.overview));
      const episodesOf = (s) => s.episodes || [];
      const all = t.seasons.flatMap((s) => episodesOf(s).map((e) => ({ s, e })));
      // The season to show first: the one with the next episode to watch.
      const nextUp = all.find(({ e }) => e.file && e.progress && !e.progress.watched && e.progress.positionMs > 0)
        || all.find(({ e }) => e.file && !(e.progress && e.progress.watched));
      let season = Number(sessionStorage.getItem(`vm.season.${vaultId}.${entry}`)) || (nextUp ? nextUp.s.number : t.seasons[0].number);
      if (!t.seasons.some((s) => s.number === season)) season = t.seasons[0].number;
      const chips = h('div', { class: 'chips' });
      const list = h('div', { class: 'episodes' });
      const playEpisode = (s, e, fromStart) => {
        const queue = all.filter((x) => x.e.file).map((x) => x.e);
        const at = queue.indexOf(e);
        const resume = !fromStart && e.progress && !e.progress.watched ? e.progress.positionMs : 0;
        playFile(Object.assign({}, base, { file: e.file, subtitle: `${e.code || ''} · ${e.title || ''}`, positionMs: resume,
          next: queue.slice(at + 1).map((n) => Object.assign({}, base, { file: n.file, subtitle: `${n.code || ''} · ${n.title || ''}`,
            positionMs: n.progress && !n.progress.watched ? n.progress.positionMs : 0 })) }));
      };
      function draw() {
        chips.replaceChildren(...t.seasons.map((s) => h('button', { class: 'chip' + (s.number === season ? ' on' : ''), onclick: () => {
          season = s.number; sessionStorage.setItem(`vm.season.${vaultId}.${entry}`, String(season)); draw();
        } }, s.name || `Season ${s.number}`)));
        const s = t.seasons.find((x) => x.number === season);
        list.replaceChildren(...episodesOf(s).map((e) => {
          const p = e.progress;
          const fraction = p && p.durationMs ? p.positionMs / p.durationMs : 0;
          return h('button', { class: 'episode' + (e.file ? '' : ' missing'), disabled: !e.file, onclick: () => playEpisode(s, e, false) },
            h('div', { class: 'num' }, e.number),
            h('div', { class: 'info' },
              h('div', { class: 't' }, e.title || e.code),
              h('div', { class: 'm' }, [e.code, e.runtimeMinutes ? `${e.runtimeMinutes} min` : null, e.file ? null : 'not in the vault'].filter(Boolean).join(' · ')),
              fraction > 0 && !(p && p.watched) ? h('div', { class: 'ebar' }, h('i', { style: `width:${Math.round(fraction * 100)}%` })) : null),
            h('div', { class: 'state' }, p && p.watched ? '✓' : e.file ? '▶' : ''));
        }));
      }
      draw();
      if (nextUp) {
        const p = nextUp.e.progress;
        const resume = p && !p.watched && p.positionMs > 0;
        parts.push(h('div', { class: 'actions' },
          h('button', { class: 'button primary', onclick: () => playEpisode(nextUp.s, nextUp.e, false) },
            '▶ ', `${resume ? 'Resume' : 'Play'} ${nextUp.e.code || ''}`)));
      }
      parts.push(chips, list);
    }
    view.replaceChildren(...parts);
  }

  // --- settings ----------------------------------------------------------------------------------

  async function showSettings(current) {
    setBar('Settings', true);
    const info = await api('/tv/v1/info').catch(() => null);
    if (!current()) return;
    const quality = h('select', { onchange: () => { store.quality = quality.value; } },
      h('option', { value: '720' }, '720p (saves data, 4 Mbit/s)'),
      h('option', { value: '1080' }, '1080p (8 Mbit/s)'));
    quality.value = store.quality;
    view.replaceChildren(h('div', { class: 'panel' },
      h('div', { class: 'setting' }, h('span', {}, 'Server'), h('span', {}, info ? `${info.name}${info.paired ? '' : ' (not paired)'}` : 'not reachable')),
      h('div', { class: 'setting' }, h('span', {}, 'This device'), h('span', {}, store.device || guessDeviceName())),
      h('div', { class: 'setting' }, h('span', {}, 'Connection'), h('span', {}, location.protocol === 'https:' ? 'Tailscale (away limits apply)' : 'Home network')),
      h('label', {}, 'Quality of converted films'), quality,
      h('p', {}, 'Away from home, a film above this is converted down to it. Never above 1080p.'),
      h('div', { class: 'setting' }, h('span', {}, 'Plays here'), h('span', {}, caps().replace(/,/g, ', '))),
      h('div', { class: 'setting' }, h('span', {}, 'App version'), h('span', {}, APP_VERSION)),
      h('button', { class: 'button', onclick: () => {
        if (!confirm('Forget the pairing on this device? You will need a new code from the hub. (Remove it on the hub too.)')) return;
        store.token = '';
        cache.vaults = null;
        cache.titles.clear();
        showPairing();
      } }, 'Forget this device')));
  }

  // --- the player --------------------------------------------------------------------------------

  const video = $('video');
  const player = {
    open: false,
    item: null,       // {vault, pack, entry, file, title, subtitle, positionMs, next}
    where: '',        // "{vault}/{pack}/{fileId}", escaped, from the file URL
    plan: null,
    audio: null,      // the chosen audio stream index
    offset: 0,        // seconds of the file before the stream's own 0 (converted streams)
    durationS: 0,
    forced: false,
    transcoded: false,
    subtitle: -1,     // the chosen subtitle stream index, -1 off
    tracks: new Map(),// subtitle index -> {track, cues: [{start, end, text}]}
    tick: 0,
    pausedAt: 0,
    seeking: false,
    hideTimer: 0,
    starting: 0,      // a counter: a newer start cancels an older one
    loading: false,   // between teardown and play: pause events then are not the viewer's
  };

  function filePosition() {
    return player.offset + (video.currentTime || 0);
  }

  function status(text, withButton) {
    const el = $('p-status');
    if (text === 'spinner') { el.className = 'spinner'; el.replaceChildren(); el.hidden = false; return; }
    if (!text) { el.hidden = true; return; }
    el.className = '';
    el.replaceChildren(h('div', {}, text), withButton || '');
    el.hidden = false;
  }

  /** A short note in the status line that goes away by itself (why a stream restarted, phase 128). */
  function note(text) {
    status(text);
    const el = $('p-status');
    const shown = el.firstChild;
    setTimeout(() => { if (el.firstChild === shown && !el.hidden && el.className !== 'spinner') status(null); }, 4000);
  }

  /** Played and seeked as a file (the file itself, or the master's MP4 of it): seeking sets currentTime. */
  const asFile = (plan) => !!plan && (plan.mode === 'direct' || plan.mode === 'file');

  async function playFile(item) {
    const prefix = '/tv/v1/stream/';
    if (!item.file || !item.file.startsWith(prefix)) return;
    Object.assign(player, { item, where: item.file.slice(prefix.length), audio: null, forced: false, transcoded: false, subtitle: -1, plan: null });
    for (const t of player.tracks.values()) t.track.mode = 'disabled';
    player.tracks.clear();
    if (!player.open) {
      player.open = true;
      history.pushState({ player: true }, '');
    }
    $('player').hidden = false;
    document.body.style.overflow = 'hidden';
    $('p-title').textContent = item.title || '';
    $('p-subtitle').textContent = item.subtitle || '';
    $('p-next') && $('p-next').remove();
    showControls();
    await start((item.positionMs || 0) / 1000, true);
  }

  async function planFor() {
    const query = new URLSearchParams({ caps: caps() });
    if (player.audio != null) query.set('a', player.audio);
    if (player.forced) query.set('force', '1');
    const kbps = maxKbps();
    if (kbps) query.set('maxKbps', kbps);
    return api(`/tv/v2/plan/${player.where}?${query}`);
  }

  function teardown() {
    video.pause();
    video.removeAttribute('src');
    video.load();
  }

  /** Asks the master for its MP4 of the file until it is ready (showing how far it is), then its URL. */
  async function preparedFile(url, stale) {
    for (;;) {
      const answer = await api(url);
      if (stale()) return null;
      if (answer.durationMs) player.durationS = answer.durationMs / 1000;
      if (answer.ready) return answer.url;
      status(`Getting ready… ${Math.floor((answer.progress || 0) * 100)}%`);
      await new Promise((r) => setTimeout(r, FILE_POLL_MS));
      if (stale()) return null;
    }
  }

  /**
   * (Re)starts playback at a file position: a new plan when needed, then the file, the master's MP4 of it or a new
   * HLS session. `why` (a restart that was not the viewer's choice) is shown once it plays again.
   */
  async function start(atSeconds, newPlan, why) {
    const run = ++player.starting;
    const stale = () => run !== player.starting || !player.open;
    status('spinner');
    player.loading = true;
    teardown();
    try {
      if (newPlan || !player.plan) {
        player.plan = await planFor();
        if (stale()) return;
        player.audio = player.plan.audioIndex;
        player.durationS = (player.plan.durationMs || 0) / 1000;
        updateMenus();
      }
      const plan = player.plan;
      let url = plan.url;
      if (player.transcoded && plan.hls) url = url.replace('v=copy', 'v=h264').replace('&ac=copy', '');
      if (plan.mode === 'direct') {
        player.offset = 0;
        video.src = withToken(url);
        await once(video, 'loadedmetadata');
        if (stale()) return;
        if (atSeconds > 1) video.currentTime = atSeconds;
      } else if (plan.mode === 'file') {
        const fileUrl = await preparedFile(url, stale);
        if (stale() || !fileUrl) return;
        status('spinner');
        player.offset = 0;
        video.src = fileUrl;
        await once(video, 'loadedmetadata');
        if (stale()) return;
        if (atSeconds > 1) video.currentTime = atSeconds;
      } else if (plan.hls) {
        const at = Math.max(0, Math.floor(atSeconds));
        const session = await api(url + '&start=' + at);
        if (stale()) return;
        player.offset = session.start || 0;
        if (session.durationMs) player.durationS = session.durationMs / 1000;
        if (!nativeHls()) throw new ApiError(0, 'This browser can’t play converted films (no HLS): update Chrome, or use Safari.');
        video.src = session.url;
        await once(video, 'loadedmetadata');
        if (stale()) return;
      } else {
        throw new ApiError(0, 'The master sent no browser stream for this file.');
      }
      applySubtitles();
      player.loading = false;
      await video.play().catch(() => { /* autoplay refused: the play button is there */ });
      if (why) note('Restarted: ' + why); else status(null);
      updateMediaSession();
      updateUi();
      scheduleHide();
    } catch (e) {
      if (stale()) return;
      player.loading = false;
      if (e.status === 401) { closePlayer(true); return; }
      status(e.message || 'Could not play this file.', h('button', { class: 'button', onclick: () => start(atSeconds, true) }, 'Try again'));
    }
  }

  function once(target, event, timeoutMs = 45000) {
    return new Promise((resolve, reject) => {
      const done = () => { clear(); resolve(); };
      const failed = () => { clear(); reject(new ApiError(0, 'The video could not be loaded.')); };
      const timer = setTimeout(() => { clear(); reject(new ApiError(0, 'The video took too long to start.')); }, timeoutMs);
      const clear = () => { clearTimeout(timer); target.removeEventListener(event, done); target.removeEventListener('error', failed); };
      target.addEventListener(event, done);
      target.addEventListener('error', failed);
    });
  }

  /** A file the browser could not play as it is: ask for it converted; a copied stream that fails: convert the video. */
  function onPlaybackError() {
    if (!player.open || !player.plan) return;
    const at = filePosition();
    const code = video.error ? ` (error ${video.error.code})` : '';
    if (asFile(player.plan) && !player.forced) {
      player.forced = true;
      start(at, true, `the ${player.plan.mode === 'file' ? 'MP4' : 'file'} did not play${code}, now converted`);
    } else if (player.plan.hls && !player.transcoded && player.plan.url.includes('v=copy')) {
      player.transcoded = true;
      start(at, false, `the copied video did not play${code}, now converted`);
    } else {
      status('This file can’t be played here.', h('button', { class: 'button', onclick: () => closePlayer() }, 'Close'));
    }
  }
  video.addEventListener('error', () => { if (video.getAttribute('src')) onPlaybackError(); });

  /** Seeks to a file position: within what a converted stream already has, or a new stream from there. */
  function seekTo(seconds) {
    seconds = Math.max(0, Math.min(seconds, Math.max(0, player.durationS - 2)));
    if (!player.plan) return;
    if (asFile(player.plan)) {
      video.currentTime = seconds;
    } else {
      const end = video.seekable.length ? video.seekable.end(video.seekable.length - 1) : 0;
      const rel = seconds - player.offset;
      if (rel >= 0 && rel <= end - 1) video.currentTime = rel;
      else start(seconds, false, 'seek past what is converted so far');
    }
    report('seek', seconds);
    updateUi();
  }

  // Progress: like the TV (docs/tv-api.md, "Progress").
  function report(event, positionS) {
    if (!player.item || !player.durationS) return;
    const pos = Math.round((positionS != null ? positionS : filePosition()) * 1000);
    const body = new URLSearchParams({ positionMs: String(Math.max(0, pos)), durationMs: String(Math.round(player.durationS * 1000)), event });
    fetch(`/tv/v1/progress/${player.where}`, {
      method: 'POST', body, keepalive: true,
      headers: { 'Content-Type': 'application/x-www-form-urlencoded', Authorization: 'Bearer ' + store.token },
    }).catch(() => { /* the next report tries again */ });
  }

  setInterval(() => {
    if (player.open && !video.paused && !player.seeking && !player.loading && video.readyState > 2) report('tick');
  }, TICK_MS);

  video.addEventListener('pause', () => {
    if (!player.open || video.ended || player.seeking || player.loading) return;
    player.pausedAt = Date.now();
    report('pause');
    showControls(true);
  });
  video.addEventListener('play', () => {
    // A converted stream (or the master's MP4) paused for long: the master has ended it, so start again here.
    const limit = !player.plan || player.plan.mode === 'direct' ? 0 : player.plan.mode === 'file' ? FILE_IDLE_RESTART_MS : HLS_IDLE_RESTART_MS;
    if (limit && player.pausedAt && Date.now() - player.pausedAt > limit) {
      const minutes = Math.round((Date.now() - player.pausedAt) / 60000);
      player.pausedAt = 0;
      start(filePosition(), false, `paused ${minutes ? minutes + ' min' : 'under a minute'}, the master had ended the stream`);
      return;
    }
    player.pausedAt = 0;
    scheduleHide();
  });
  video.addEventListener('waiting', () => { if (player.open && !video.paused) status('spinner'); });
  video.addEventListener('playing', () => status(null));
  video.addEventListener('timeupdate', updateUi);
  video.addEventListener('ended', () => {
    report('end', player.durationS);
    const next = player.item && player.item.next && player.item.next[0];
    if (!next) { showControls(true); return; }
    let left = 10;
    const button = h('button', { id: 'p-next', class: 'button primary', onclick: () => playFile(Object.assign({}, next, { next: player.item.next.slice(1) })) });
    const draw = () => { button.textContent = `Next: ${next.subtitle || next.title} (${left})`; };
    draw();
    $('player').append(button);
    const timer = setInterval(() => {
      left--;
      if (!button.isConnected) { clearInterval(timer); return; }
      if (left <= 0) { clearInterval(timer); button.click(); } else draw();
    }, 1000);
    showControls(true);
  });

  function updateUi() {
    if (!player.open) return;
    const pos = filePosition();
    const dur = player.durationS || (isFinite(video.duration) ? video.duration : 0);
    $('p-play').textContent = video.paused ? '\u25B6' : '\u23F8';
    $('p-play').setAttribute('aria-label', video.paused ? 'Play' : 'Pause');
    if (!player.seeking) {
      $('p-time').textContent = clock(pos);
      $('p-left').textContent = dur ? '-' + clock(dur - pos) : '';
      $('p-seek').value = dur ? String(Math.round((pos / dur) * 1000)) : '0';
    }
    if ('mediaSession' in navigator && navigator.mediaSession.setPositionState && dur) {
      try { navigator.mediaSession.setPositionState({ duration: dur, position: Math.min(pos, dur), playbackRate: video.playbackRate || 1 }); } catch { /* ignore */ }
    }
  }

  function updateMediaSession() {
    if (!('mediaSession' in navigator) || !player.item) return;
    try {
      navigator.mediaSession.metadata = new MediaMetadata({
        title: player.item.title || '', artist: player.item.subtitle || store.server,
        artwork: player.item.poster ? [{ src: withToken(player.item.poster), sizes: '420x630', type: 'image/jpeg' }] : [],
      });
      const handlers = {
        play: () => video.play(), pause: () => video.pause(),
        seekbackward: () => seekTo(filePosition() - 10), seekforward: () => seekTo(filePosition() + 30),
        seekto: (d) => seekTo(d.seekTime),
      };
      for (const [k, f] of Object.entries(handlers)) {
        try { navigator.mediaSession.setActionHandler(k, f); } catch { /* not supported */ }
      }
    } catch { /* ignore */ }
  }

  // Subtitles: fetched as WebVTT and added as cues on the stream's own clock (a converted stream starts at offset).
  async function chooseSubtitle(index) {
    player.subtitle = index;
    if (index >= 0 && !player.tracks.has(index)) {
      const sub = (player.plan.subtitles || []).find((s) => s.index === index);
      if (!sub) return;
      try {
        const response = await fetch(withToken(sub.url), { cache: 'no-store' });
        if (!response.ok) throw new Error();
        const track = video.addTextTrack('subtitles', sub.label, sub.language || '');
        player.tracks.set(index, { track, cues: parseVtt(await response.text()), offset: null });
      } catch {
        status('These subtitles could not be loaded.');
        setTimeout(() => status(null), 2500);
        return;
      }
    }
    applySubtitles();
    updateMenus();
  }

  function applySubtitles() {
    for (const [index, entry] of player.tracks) {
      const on = index === player.subtitle;
      if (on && entry.offset !== player.offset) {
        for (const c of Array.from(entry.track.cues || [])) entry.track.removeCue(c);
        for (const c of entry.cues) {
          const s = c.start - player.offset, e = c.end - player.offset;
          if (e > 0) {
            try { entry.track.addCue(new VTTCue(Math.max(0, s), e, c.text)); } catch { /* a bad cue */ }
          }
        }
        entry.offset = player.offset;
      }
      entry.track.mode = on ? 'showing' : 'disabled';
    }
  }

  function parseVtt(text) {
    const cues = [];
    const time = (t) => {
      const p = t.trim().split(':').map(Number);
      return p.length === 3 ? p[0] * 3600 + p[1] * 60 + p[2] : p[0] * 60 + p[1];
    };
    for (const block of text.replace(/\r/g, '').split(/\n\n+/)) {
      const lines = block.split('\n');
      const at = lines.findIndex((l) => l.includes('-->'));
      if (at < 0) continue;
      const [a, b] = lines[at].split('-->');
      const start = time(a), end = time(b.trim().split(/\s+/)[0]);
      const body = lines.slice(at + 1).join('\n').trim();
      if (isFinite(start) && isFinite(end) && body) cues.push({ start, end, text: body });
    }
    return cues;
  }

  // Menus: audio tracks, subtitles, quality.
  function updateMenus() {
    const plan = player.plan;
    $('p-audio').hidden = !(plan && plan.audio && plan.audio.length > 1);
    $('p-subs').hidden = !(plan && plan.subtitles && plan.subtitles.length);
    $('p-subs').textContent = player.subtitle >= 0 ? 'Subtitles on' : 'Subtitles';
    $('p-quality').hidden = !(maxKbps() && !isTablet());
    $('p-quality').textContent = store.quality === '1080' ? '1080p' : '720p';
  }

  function menu(items) {
    const el = $('p-menu');
    if (!items) { el.hidden = true; return; }
    el.replaceChildren(...items.map((it) => h('button', { class: it.on ? 'on' : '', onclick: () => { menu(null); it.pick(); } }, it.label)));
    el.hidden = false;
    showControls(true);
  }

  $('p-audio').addEventListener('click', (e) => {
    e.stopPropagation();
    menu(player.plan.audio.map((a) => ({ label: a.label, on: a.index === player.audio, pick: () => {
      if (a.index === player.audio) return;
      player.audio = a.index;
      player.forced = false;
      start(filePosition(), true);
    } })));
  });
  $('p-subs').addEventListener('click', (e) => {
    e.stopPropagation();
    menu([{ label: 'Off', on: player.subtitle < 0, pick: () => chooseSubtitle(-1) },
      ...player.plan.subtitles.map((s) => ({ label: s.label, on: s.index === player.subtitle, pick: () => chooseSubtitle(s.index) }))]);
  });
  $('p-quality').addEventListener('click', (e) => {
    e.stopPropagation();
    menu([['720', '720p (saves data)'], ['1080', '1080p']].map(([q, label]) => ({ label, on: store.quality === q, pick: () => {
      if (store.quality === q) return;
      store.quality = q;
      updateMenus();
      start(filePosition(), true);
    } })));
  });

  // Buttons and gestures.
  $('p-play').addEventListener('click', (e) => { e.stopPropagation(); video.paused ? video.play() : video.pause(); });
  $('p-rew').addEventListener('click', (e) => { e.stopPropagation(); seekTo(filePosition() - 10); scheduleHide(); });
  $('p-fwd').addEventListener('click', (e) => { e.stopPropagation(); seekTo(filePosition() + 30); scheduleHide(); });
  $('p-close').addEventListener('click', (e) => { e.stopPropagation(); history.back(); });
  const seek = $('p-seek');
  seek.addEventListener('input', () => {
    player.seeking = true;
    const t = (Number(seek.value) / 1000) * player.durationS;
    $('p-time').textContent = clock(t);
    $('p-left').textContent = '-' + clock(player.durationS - t);
    showControls(true);
  });
  seek.addEventListener('change', () => {
    player.seeking = false;
    seekTo((Number(seek.value) / 1000) * player.durationS);
    scheduleHide();
  });

  const pipButton = $('p-pip');
  pipButton.hidden = !(document.pictureInPictureEnabled || (video.webkitSupportsPresentationMode && video.webkitSupportsPresentationMode('picture-in-picture')));
  pipButton.addEventListener('click', (e) => {
    e.stopPropagation();
    if (document.pictureInPictureElement) document.exitPictureInPicture();
    else if (video.requestPictureInPicture) video.requestPictureInPicture().catch(() => {});
    else if (video.webkitSetPresentationMode) video.webkitSetPresentationMode('picture-in-picture');
  });

  $('p-full').addEventListener('click', (e) => {
    e.stopPropagation();
    const box = $('player');
    if (document.fullscreenElement || document.webkitFullscreenElement) {
      (document.exitFullscreen || document.webkitExitFullscreen).call(document);
    } else if (box.requestFullscreen) {
      box.requestFullscreen().then(() => screen.orientation && screen.orientation.lock && screen.orientation.lock('landscape').catch(() => {})).catch(() => {});
    } else if (box.webkitRequestFullscreen) {
      box.webkitRequestFullscreen();
    } else if (video.webkitEnterFullscreen) {
      video.webkitEnterFullscreen(); // iPhone: only the video itself goes full screen (with its own controls)
    }
  });

  function showControls(stay) {
    $('player').classList.remove('idle');
    clearTimeout(player.hideTimer);
    if (!stay) scheduleHide();
  }

  function scheduleHide() {
    clearTimeout(player.hideTimer);
    player.hideTimer = setTimeout(() => {
      if (!video.paused && $('p-menu').hidden && !player.seeking) $('player').classList.add('idle');
    }, 3500);
  }

  $('controls').addEventListener('click', (e) => {
    if (e.target !== $('controls') && !e.target.classList.contains('middle')) return;
    if (!$('p-menu').hidden) { menu(null); return; }
    if ($('player').classList.contains('idle')) showControls();
    else if (!video.paused) $('player').classList.add('idle');
  });
  $('player').addEventListener('click', (e) => {
    if (e.target === video && $('player').classList.contains('idle')) showControls();
  });

  function closePlayer(fromHistory) {
    if (!player.open) return;
    if (player.durationS && video.readyState > 0 && !player.loading) report(video.ended ? 'end' : 'stop', video.ended ? player.durationS : filePosition());
    player.open = false;
    player.starting++;
    teardown();
    // The master deletes its MP4 and ends the stream at once (phase 128: nothing watched is kept).
    fetch('/tv/v2/stop', { method: 'POST', keepalive: true, headers: { Authorization: 'Bearer ' + store.token } }).catch(() => { /* it goes idle anyway */ });
    menu(null);
    status(null);
    $('p-next') && $('p-next').remove();
    $('player').hidden = true;
    document.body.style.overflow = '';
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
    if (!fromHistory) history.back();
    route(); // the page under the player shows the new progress
  }

  window.addEventListener('popstate', () => { if (player.open) closePlayer(true); });
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden' && player.open && player.durationS) report('pause');
    if (document.visibilityState === 'visible' && registration) registration.update().catch(() => {});
  });

  // --- the service worker and updates ------------------------------------------------------------

  let registration = null;
  if ('serviceWorker' in navigator && window.isSecureContext) {
    navigator.serviceWorker.register('sw.js', { scope: './' }).then((reg) => {
      registration = reg;
      const offer = (worker) => {
        if (!worker || !navigator.serviceWorker.controller) return; // the first install needs no reload
        banner('Update ready, tap to reload', () => worker.postMessage('skip-waiting'), 'update');
      };
      if (reg.waiting) offer(reg.waiting);
      reg.addEventListener('updatefound', () => {
        const worker = reg.installing;
        worker && worker.addEventListener('statechange', () => { if (worker.state === 'installed') offer(worker); });
      });
    }).catch(() => { /* works without it, only slower to open */ });
    let reloading = false;
    navigator.serviceWorker.addEventListener('controllerchange', () => {
      if (reloading || player.open) return;
      reloading = true;
      location.reload();
    });
  }

  route();
})();
