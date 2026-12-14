// Vault Mobile's service worker (phase 107): the app's own files and the art it has shown, kept so the app opens at
// once. Streams, plans, catalogs and progress always go to the master; they are never kept here.
'use strict';

const VERSION = '__VAULT_MOBILE_VERSION__';
const SHELL = 'vm-shell-' + VERSION;
const ART = 'vm-art-1';
const ART_LIMIT = 800;
const FILES = ['./', 'index.html', 'app.css', 'app.js', 'manifest.webmanifest',
  'icons/icon-192.png', 'icons/icon-512.png', 'icons/maskable-512.png', 'icons/apple-touch-icon.png'];
const ART_PATHS = ['/tv/v1/art/', '/tv/v1/image/', '/tv/v2/img/'];

self.addEventListener('install', (event) => {
  event.waitUntil((async () => {
    const cache = await caches.open(SHELL);
    await cache.addAll(FILES.map((f) => new Request(f, { cache: 'no-cache' })));
  })());
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    for (const name of await caches.keys())
      if (name.startsWith('vm-shell-') && name !== SHELL) await caches.delete(name);
    await self.clients.claim();
  })());
});

self.addEventListener('message', (event) => {
  if (event.data === 'skip-waiting') self.skipWaiting();
});

/** An art URL without its token, so the same picture is kept once whatever the token. */
function artKey(url) {
  const u = new URL(url);
  u.searchParams.delete('t');
  return u.toString();
}

async function trimArt(cache) {
  const keys = await cache.keys();
  for (let i = 0; i < keys.length - ART_LIMIT; i++) await cache.delete(keys[i]);
}

self.addEventListener('fetch', (event) => {
  const request = event.request;
  if (request.method !== 'GET') return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;
  const scope = new URL(self.registration.scope);

  if (request.mode === 'navigate' && url.pathname.startsWith(scope.pathname)) {
    // The app's page: the kept copy at once (the app checks for updates itself).
    event.respondWith((async () => (await caches.match('index.html', { cacheName: SHELL })) || fetch(request))());
    return;
  }
  if (url.pathname.startsWith(scope.pathname)) {
    event.respondWith((async () => (await caches.match(request, { cacheName: SHELL, ignoreSearch: true })) || fetch(request))());
    return;
  }
  if (ART_PATHS.some((p) => url.pathname.startsWith(p))) {
    event.respondWith((async () => {
      const cache = await caches.open(ART);
      const key = artKey(request.url);
      const kept = await cache.match(key);
      if (kept) return kept;
      const response = await fetch(request);
      if (response.ok && response.status === 200) {
        await cache.put(key, response.clone());
        if (Math.random() < 0.05) trimArt(cache);
      }
      return response;
    })());
  }
  // Everything else (API, streams, HLS, subtitles): straight to the master.
});
