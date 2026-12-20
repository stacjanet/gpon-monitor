/* GPON Monitor – service worker.
   Cel: instalacja jako aplikacja (PWA) i strona „brak połączenia” zamiast błędu przeglądarki.
   Dane z OLT (/api) nigdy nie są zapisywane w pamięci podręcznej – zawsze idą na żywo. */
"use strict";

const VERSION = "1.11.0";
const CACHE = "gponmonitor-" + VERSION;
const SHELL = [
  "./",
  "index.html",
  "app.js?v=" + VERSION,
  "style.css?v=" + VERSION,
  "offline.html",
  "manifest.webmanifest",
  "icons/icon-192.png",
  "icons/icon-512.png",
];

self.addEventListener("install", (event) => {
  event.waitUntil(
    caches.open(CACHE)
      // credentials: przy logowaniu w apache (Basic Auth) pliki też wymagają hasła
      .then((c) => Promise.all(SHELL.map((u) =>
        fetch(new Request(u, { credentials: "include", cache: "reload" }))
          .then((r) => (r.ok ? c.put(u, r) : null))
          .catch(() => null))))
      .then(() => self.skipWaiting())
  );
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k.startsWith("gponmonitor-") && k !== CACHE).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  if (url.pathname.includes("/api/")) return; // dane na żywo – bez service workera

  // Strony: zawsze z sieci, a bez sieci – strona „brak połączenia”.
  if (req.mode === "navigate") {
    event.respondWith(fetch(req).catch(() => caches.match("offline.html")));
    return;
  }

  // Pliki interfejsu: najpierw sieć (żeby po aktualizacji od razu była nowa wersja), bez sieci – kopia.
  event.respondWith(
    fetch(req)
      .then((res) => {
        if (res.ok && res.type === "basic") {
          const copy = res.clone();
          caches.open(CACHE).then((c) => c.put(req, copy));
        }
        return res;
      })
      .catch(() => caches.match(req))
  );
});
