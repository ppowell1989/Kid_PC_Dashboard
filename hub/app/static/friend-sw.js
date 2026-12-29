// Runs in a friend's browser even when their page is closed: shows "Adam is calling" and new messages (webpush.py sends them).
self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", (e) => e.waitUntil(self.clients.claim()));

self.addEventListener("push", (e) => {
  let d = {};
  try { d = e.data.json(); } catch { /* shown as a plain alert below */ }
  const call = !!d.call;
  e.waitUntil(self.registration.showNotification(d.title || "New message", {
    body: d.body || "", tag: d.tag || "chat", renotify: true, icon: "/join/icon-192.png", badge: "/join/icon-192.png", data: d,
    requireInteraction: call, vibrate: call ? [400, 200, 400, 200, 400, 200, 400] : [200],
    actions: call ? [{ action: "answer", title: "Answer" }, { action: "decline", title: "Not now" }] : [],
  }));
});

self.addEventListener("notificationclick", (e) => {
  e.notification.close();
  const d = e.notification.data || {};
  if (!d.url) return;
  if (e.action === "decline") {
    e.waitUntil(fetch(`/join/${d.link}/call/${d.call}/decline`, { method: "POST" }).catch(() => {}));
    return;
  }
  const url = e.action === "answer" ? d.url.replace("#call-", "#answer-") : d.url;
  e.waitUntil((async () => {
    const pages = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    const open = pages.find((p) => new URL(p.url).pathname === `/join/${d.link}`);
    if (!open) return self.clients.openWindow(url);
    await open.focus();
    open.postMessage({ open: url });
  })());
});
