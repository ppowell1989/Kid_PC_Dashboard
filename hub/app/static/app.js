// Parent dashboard. Plain JS, no build step.
const $ = (s, el = document) => el.querySelector(s);
const andList = (names) => names.length < 2 ? names.join("") : `${names.slice(0, -1).join(", ")} and ${names[names.length - 1]}`;
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
let state = { kids: [] };

async function api(path, opts = {}) {
  const r = await fetch(path, {
    credentials: "same-origin",
    headers: { "content-type": "application/json" },
    ...opts,
    body: opts.body ? JSON.stringify(opts.body) : undefined,
  });
  if (r.status === 401) { showLogin(); throw new Error("login"); }
  if (!r.ok) throw new Error((await r.json().catch(() => ({}))).detail || r.statusText);
  return r.status === 204 ? null : r.json();
}

// One sheet for every question (instead of the browser's prompt/confirm/alert, which look broken on a phone).
// Resolves to null on cancel; otherwise true, or the typed text when `input` is given.
function sheet({ title, text = "", input = null, ok = "OK", cancel = "Cancel", kind = "" }) {
  return new Promise((resolve) => {
    const d = $("#sheet"), box = $("#sheetInput");
    $("#sheetTitle").textContent = title;
    $("#sheetText").textContent = text;
    const inp = typeof input === "object" && input ? input : { placeholder: input || "", value: "" };
    box.hidden = input === null; box.type = inp.type || "text"; box.value = inp.value || ""; box.placeholder = inp.placeholder || "";
    $("#sheetOk").textContent = ok; $("#sheetOk").className = kind;
    $("#sheetCancel").hidden = !cancel; $("#sheetCancel").textContent = cancel || "";
    d.returnValue = "cancel";
    d.onclose = () => { const v = box.type === "password" ? box.value : box.value.trim(); if (box.type === "password") box.value = ""; resolve(d.returnValue === "ok" ? (input === null ? true : v) : null); };
    d.showModal();
    if (input !== null) box.focus();
  });
}
const oops = (err) => sheet({ title: "That didn't work", text: err.message || String(err), cancel: "" });

// Says what a tap just did, for a few seconds; `undo` adds a button that takes it back.
function toast(text, undo = null) {
  const t = $("#toast"), b = $("#toast button");
  $("#toast span").textContent = text; b.hidden = !undo; t.hidden = false;
  clearTimeout(toast.timer); toast.timer = setTimeout(() => (t.hidden = true), undo ? 7000 : 3500);
  b.onclick = async () => { t.hidden = true; try { await undo(); } catch (err) { oops(err); } };
  try { window.webkit.messageHandlers.kidspc.postMessage("tap"); } catch {}   // the iPhone app answers with a small tap
}
// A short list of actions. Resolves to the picked id, or "" when closed.
function menu(title, items) {
  return new Promise((resolve) => {
    const d = $("#menuSheet");
    $("#menuTitle").textContent = title;
    $("#menuItems").innerHTML = items.map((i) => `<button value="${esc(i.id)}" class="${i.kind || ""}">${esc(i.label)}</button>`).join("");
    d.returnValue = ""; d.onclose = () => resolve(d.returnValue); d.showModal();
  });
}
// A switch that looks like one. The data attributes say what it changes; `label` is read out by screen readers.
const switchBtn = (on, label, attrs) => `<button type="button" class="toggle" role="switch" aria-checked="${!!on}" aria-label="${esc(label)}" ${attrs}></button>`;

function showLogin() { $("#login").hidden = false; $("#app").hidden = true; }
function showApp() { $("#login").hidden = true; $("#app").hidden = false; }

$("#loginForm").onsubmit = async (e) => {
  e.preventDefault();
  const f = new FormData(e.target);
  try {
    await api("/api/parent/login", { method: "POST", body: { name: f.get("name"), password: f.get("password") } });
    showApp(); refresh().then(show).catch(() => {});
  } catch (err) { $("#loginErr").textContent = err.message; }
};

// Pages. Every page has an address after the #, so Back (and swiping back in the iPhone app) works and a reload stays put:
//   home · activity · kid/<id>/<activity|time|web|pc> · games[/add|/ideas] · messages[/<chat>] · settings[/<page>]
const KID_TABS = { activity: "Activity", time: "Screen time", web: "Web", pc: "PC" };
const KID_PANEL = { activity: "activity", time: "screentime", web: "web", pc: "family" };
// Addresses from before the redesign: alerts already on a phone still open the right page.
const OLD = { requests: "home", screentime: "kid//time", web: "kid//web", family: "kid//pc", connections: "settings/away" };
const route = { page: "home", kid: "", tab: "activity", sub: "" };
const wide = window.matchMedia("(min-width: 900px)");
const panel = (name) => $(`[data-panel="${name}"]`);

function go(to) {
  if (location.hash === `#${to}`) show(); else location.hash = to;
}
function show() {
  if ($("#app").hidden) return;
  let h = decodeURIComponent(location.hash.slice(1));
  h = OLD[h] || h;
  const [page, a = "", b = ""] = h.split("/"), was = JSON.stringify(route);
  route.page = ["home", "activity", "kid", "games", "messages", "settings"].includes(page) ? page : "home";
  route.sub = "";
  if (route.page === "kid") {
    route.kid = state.kids.some((k) => k.id === a) ? a : route.kid || (state.kids[0] || {}).id || "";
    if (b in KID_TABS) route.tab = b;
  } else route.sub = h.slice(page.length + 1);   // a chat's id can have a slash of its own
  const on = new Set({
    home: ["home"], activity: ["activity"], games: ["games"], kid: ["kid", KID_PANEL[route.tab]],
    messages: wide.matches ? ["messages", "chat"] : [route.sub ? "chat" : "messages"],
    settings: wide.matches ? ["settings", "setting"] : [route.sub ? "setting" : "settings"],
  }[route.page]);
  document.querySelectorAll("[data-panel]").forEach((p) => (p.hidden = !on.has(p.dataset.panel)));
  document.body.dataset.page = route.page;
  document.body.classList.toggle("in-chat", route.page === "messages" && !!route.sub);
  const tab = route.page === "activity" ? "home" : route.page;
  document.querySelectorAll("nav button[data-tab]").forEach((x) => x.classList.toggle("on", x.dataset.tab === tab));
  drawKidNav();
  if (was !== JSON.stringify(route)) window.scrollTo(0, 0);
  drawChatHead(); loadPage();
}
// What the page on screen needs from the hub. Pulling down in the iPhone app runs this too.
const LOADERS = {
  home: () => { refresh().catch(() => {}); loadRequests().catch(oops); loadLatest().catch(() => {}); },
  activity: () => { feedState.kid = ""; loadFeed().catch(oops); },
  kid: () => {
    drawKidPage(); refresh().catch(() => {});
    if (!route.kid) return;
    if (route.tab === "activity") { feedState.kid = route.kid; loadFeed().catch(oops); }
    else if (route.tab === "time") { pt.kid = route.kid; loadScreenTime().catch(oops); }
    else if (route.tab === "web") loadWeb().catch(oops);
    else loadPcs();
  },
  games: () => {
    const sub = route.sub || "library";
    document.querySelectorAll("[data-games]").forEach((x) => (x.hidden = x.dataset.games !== sub));
    markTabs("#gameTabs", "route", route.sub ? `games/${route.sub}` : "games");
    if (sub === "ideas") loadIdeas().catch(oops); else loadGames().catch(oops);
  },
  messages: () => {
    markTabs("#msgTabs", "msgtab", msgState.tab);
    document.querySelectorAll("[data-msg]").forEach((x) => (x.hidden = x.dataset.msg !== msgState.tab));
    loadInvites().catch(oops);
    const open = route.sub || (wide.matches ? chat.conv : "");
    if (open) openConv(open);
    loadConvs().catch(() => {});
  },
  settings: () => { loadSettingsMenu(); const s = route.sub || (wide.matches ? "alerts" : ""); if (s) openSetting(s); },
};
function loadPage() { LOADERS[route.page](); }
function markTabs(root, key, value) {
  $(root).querySelectorAll("button").forEach((b) => { const on = b.dataset[key] === value; b.classList.toggle("on", on); b.setAttribute("aria-selected", on); });
}
document.addEventListener("click", (e) => {
  const r = e.target.closest("[data-route]"), back = e.target.closest("[data-back]");
  if (r) go(r.dataset.route); else if (back) go(back.dataset.back);
});
document.querySelectorAll("nav button[data-tab]").forEach((b) => (b.onclick = () => go(b.dataset.tab)));
window.addEventListener("hashchange", show);
wide.addEventListener("change", () => show());   // a window dragged from phone width to laptop width, or a phone turned

// Each kid keeps one colour everywhere.
const kidColour = (id) => `c${Math.max(0, state.kids.findIndex((k) => k.id === id)) % 4}`;
const avatar = (k, cls = "") => `<span class="avatar ${kidColour(k.id)} ${cls}">${esc(k.name.slice(0, 1))}</span>`;
function drawKidNav() {
  const html = state.kids.map((k) => `<button type="button" class="${route.page === "kid" && route.kid === k.id ? "on" : ""}" data-route="kid/${esc(k.id)}/${route.tab}">${avatar(k, k.online ? "" : "off")}<span>${esc(k.name)}</span></button>`).join("");
  if (drawKidNav.last !== html) $("#sideKids").innerHTML = drawKidNav.last = html;
}
// The top of a kid's page: who, the same card as on Home, and the four tabs.
function drawKidPage() {
  const k = state.kids.find((x) => x.id === route.kid);
  $("#kidSwitch").hidden = state.kids.length < 2;
  $("#kidSwitch").innerHTML = state.kids.map((x) => `<button type="button" role="tab" aria-selected="${x.id === route.kid}" class="${x.id === route.kid ? "on" : ""}" data-route="kid/${esc(x.id)}/${route.tab}">${avatar(x, "mini")}${esc(x.name)}</button>`).join("");
  $("#kidTitle").textContent = k ? k.name : "Kids";
  $("#kidTabs").innerHTML = k ? Object.entries(KID_TABS).map(([t, w]) => `<button type="button" role="tab" aria-selected="${t === route.tab}" class="${t === route.tab ? "on" : ""}" data-route="kid/${esc(k.id)}/${t}">${w}</button>`).join("") : "";
  const html = k ? kidCard(k, false) : `<div class="card"><p class="muted">No kids yet. <button class="text" data-route="settings/kids">Add one</button></p></div>`;
  if (drawKidPage.last === html) return;
  drawKidPage.last = html;
  $("#kidCard").innerHTML = html; wireKidCards($("#kidCard"));
}

// What each kid is doing right now, from the hub's "now" (his PC's last check-in): the line under his name,
// and a strip with the game's art, how long he's been at it, the page he's on and who he's talking to.
function nowLine(k) {
  const n = k.now || { kind: k.online ? (k.running ? "game" : "home") : "offline", text: k.running ? `Playing ${k.running}` : k.online ? "On the home screen" : "Offline" };
  // The full name is in the strip below the name (it doesn't fit on a phone beside the time left).
  if (n.kind === "game") return k.now ? "<b>Playing now</b>" : `Playing <b>${esc(k.running)}</b>`;
  if (n.kind === "web") return "<b>On the web</b>";
  if (n.kind === "offline") return `Offline${n.detail ? ` · ${esc(n.detail)}` : ""}`;
  return esc(n.text);
}
function nowCard(k) {
  const n = k.now;
  if (!n || !["game", "web"].includes(n.kind) && !n.voice) return "";
  const art = n.kind === "game" && n.image_url ? `<img class="nowart" src="${esc(n.image_url)}" alt="" loading="lazy">`
    : `<div class="nowart icon">${n.kind === "web" ? "🌐" : n.kind === "game" ? "🎮" : "🎧"}</div>`;
  const main = n.kind === "game" ? esc(n.text.replace(/^Playing /, "")) : n.kind === "web" ? esc(n.text) : esc(n.voice);
  const bits = [n.minutes ? `${n.kind === "game" ? "Playing" : "Browsing"} for ${fmtMin(n.minutes)}` : "",
    n.kind === "web" && n.detail ? `“${esc(n.detail)}”` : ""].filter(Boolean);
  const voice = n.voice && ["game", "web"].includes(n.kind) ? `<div class="nowvoice">🎧 ${esc(n.voice)}</div>` : "";
  return `<div class="nowcard ${n.kind}">${art}<div class="nowtext"><b>${main}</b>${bits.length ? `<span class="muted">${bits.join(" · ")}</span>` : ""}${voice}</div></div>`;
}

function fmtMin(m) { return m >= 60 ? `${Math.floor(m / 60)}h${m % 60 ? ` ${m % 60}m` : ""}` : `${m}m`; }

// One kid's card: what they are doing, the time left, and the controls used every day. Tapping the top opens their page.
function kidCard(k, link = true) {
  const t = k.time, total = t.allowance + t.granted, left = total ? Math.max(0, Math.min(100, (t.minutes_left / total) * 100)) : 0;
  const reason = { time: "Out of time", bedtime: "Bedtime", paused: "Paused by you", outside_hours: "Not play time" }[t.lock_reason] || t.lock_reason;
  const lock = t.locked ? `<span class="tagline bad">${esc((k.now || {}).finishing ? "Finishing a game" : reason)}</span> ` : "";
  const facts = [`Played ${fmtMin(t.used)} of ${fmtMin(total)}`, t.next_play ? `next play time ${esc(nextPlay(t.next_play))}` : ""].filter(Boolean).join(" · ");
  const head = `${avatar(k, k.online ? "" : "off")}
      <span class="kidname">${link ? `<b>${esc(k.name)}</b><span class="status">${lock || nowLine(k)}</span>` : `<span class="status">${lock}<b>${esc((k.now || {}).text || (k.online ? "On the home screen" : "Offline"))}</b></span><span class="muted">${facts}</span>`}</span>
      <span class="timeleft"><b class="big">${fmtMin(t.minutes_left)}</b><span class="muted">left today</span></span>`;
  return `<div class="card kid ${k.online ? "online" : ""}">
      ${link ? `<button type="button" class="kidhead" data-route="kid/${esc(k.id)}/activity" aria-label="Open ${esc(k.name)}'s page">${head}<span class="chev"></span></button>` : `<div class="kidhead">${head}</div>`}
      ${link ? nowCard(k) : ""}
      <div class="fuel ${t.locked || left <= 12 ? "empty" : left <= 34 ? "low" : ""}"><div style="width:${left}%"></div></div>
      ${link ? `<div class="muted">${facts}</div>` : ""}
      ${link && (k.consoles || []).length ? `<div class="muted">Includes ${k.consoles.map((c) => `${fmtMin(c.minutes)} on ${esc(c.device)}${c.games.length ? ` (${c.games.slice(0, 3).map((g) => esc(g.name)).join(", ")})` : ""}`).join(" and ")}.</div>` : ""}
      ${k.flagged_today ? `<button type="button" class="alert" data-route="kid/${esc(k.id)}/web"><span>${k.flagged_today} flagged search${k.flagged_today > 1 ? "es" : ""} today</span><span class="chev"></span></button>` : ""}
      <div class="controls">
        <div class="join" role="group" aria-label="Add time for ${esc(k.name)}">${[15, 30, 60].map((m) => `<button data-grant="${k.id}" data-min="${m}" aria-label="Add ${m} minutes">+${m === 60 ? "1h" : `${m}m`}</button>`).join("")}</div>
        ${t.lock_reason === "paused" ? `<button class="good" data-resume="${k.id}">Resume</button>` : `<button class="ghost" data-pause="${k.id}">Pause</button>`}
        <button class="ghost" data-msg="${k.id}">Message</button>
      </div>
    </div>`;
}
function wireKidCards(root) {
  root.querySelectorAll("[data-grant]").forEach((b) => (b.onclick = async () => {
    const id = b.dataset.grant, path = `/api/parent/kids/${id}/grant`;
    b.disabled = true;
    try {
      const r = await api(path, { method: "POST", body: { minutes: +b.dataset.min } });
      toast(`${kidName(id)} got ${fmtMin(+b.dataset.min)} more`, async () => { await api(`${path}/${r.grant_id}`, { method: "DELETE" }); refresh(); });
    } catch (err) { oops(err); }
    b.disabled = false; refresh().catch(() => {});
  }));
  const pause = async (id, on) => {
    try { await api(`/api/parent/kids/${id}/pause`, on ? { method: "POST", body: { minutes: 0 } } : { method: "DELETE" }); } catch (err) { return oops(err); }
    toast(on ? `${kidName(id)}'s PC is paused until you press Resume, or midnight. Open games stay open.` : `${kidName(id)} can play again`, on ? () => pause(id, false) : null);
    refresh().catch(() => {});
  };
  root.querySelectorAll("[data-pause]").forEach((b) => (b.onclick = () => pause(b.dataset.pause, true)));
  root.querySelectorAll("[data-resume]").forEach((b) => (b.onclick = () => pause(b.dataset.resume, false)));
  root.querySelectorAll("[data-msg]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.msg);
    const text = await sheet({ title: `Message for ${name}`, text: "It pops up on the screen, even over a game.", input: "Dinner in 5!", ok: "Send" });
    if (!text) return;
    try { await api(`/api/parent/kids/${b.dataset.msg}/commands`, { method: "POST", body: { kind: "message", arg: text } }); toast(`Sent to ${name}'s screen`); } catch (err) { oops(err); }
  }));
}

async function refresh() {
  const o = await api("/api/parent/overview");
  showApp();
  state.kids = o.kids; state.overview = o;
  const pending = o.kids.reduce((n, k) => n + k.pending, 0), stuck = o.kids.reduce((x, k) => x + ((k.installs || {}).needs || 0), 0);
  const waiting = pending + stuck + (o.held_pictures || 0) + (o.group_asks || 0);
  $("#reqCount").textContent = waiting || "";
  $("#needsTitle").hidden = !waiting;
  fillKidSelects(); drawKidNav();
  if (route.page === "kid") drawKidPage();
  if (route.page !== "home") return;
  loadFamily().catch(() => {});
  loadCodes().catch(() => {});
  // This runs every 10 seconds: leave the cards alone when nothing changed, so nothing jumps or closes.
  const html = o.kids.map((k) => kidCard(k)).join("") || `<div class="card"><h2>No kids yet</h2><button data-route="settings/kids">Add a kid</button></div>`;
  if (html === refresh.last) return;
  refresh.last = html;
  $("#kids").innerHTML = html;
  wireKidCards($("#kids"));
}

// Home: what the kids are doing together. The switches for it are in Settings.
async function loadFamily() {
  const f = await api("/api/parent/family");
  if (f.kids.length < 2 && !f.calls.length) { $("#family").innerHTML = loadFamily.last = ""; return; }
  const on = f.kids.filter((k) => k.online);
  const names = (ks) => ks.map((k) => esc(k.name)).join(" and ");
  const voice = f.kids.filter((k) => k.in_family_voice);
  // Only when there is something to say: each kid's own card already has what they are doing alone.
  const lines = [f.playing_together ? `${names(on.filter((k) => k.running))} are playing <b>${esc(on.find((k) => k.running).running)}</b> together.` : "",
    voice.length && !f.calls.length ? `In family voice: <b>${names(voice)}</b>` : ""].filter(Boolean).map((x) => `<div>${x}</div>`)
    .concat(f.calls.map((c) => `<div class="split"><span>In a call: <b>${c.names.map(esc).join(", ")}</b></span><button class="good" data-joincall="${esc(c.kid)}">Join the call</button></div>`));
  const html = lines.length ? `<div class="card family">${lines.join("")}</div>` : "";
  if (html === loadFamily.last) return;
  loadFamily.last = html;
  $("#family").innerHTML = html;
  document.querySelectorAll("[data-joincall]").forEach((b) => (b.onclick = () => joinCall(b.dataset.joincall)));
}
// The call opens on the friends' outside address: a browser only gives the microphone to an https page. The tab is opened
// inside the tap (a phone blocks one that opens later); the iPhone app has no tabs and hands the link to Safari.
async function joinCall(kid) {
  const tab = inApp ? null : window.open("", "_blank");
  try {
    const { link } = await api("/api/parent/call", { method: "POST", body: { kid } });
    if (tab) { tab.opener = null; tab.location.replace(link); } else location.href = link;
  } catch (err) { if (tab) tab.close(); oops(err); loadFamily().catch(() => {}); }
}
async function loadFamilySwitches() {
  const f = await api("/api/parent/family");
  const sw = (key, label, hint) => `<label class="switch"><input type="checkbox" data-family="${key}" ${f.settings[key] ? "checked" : ""}>
      <span><b>${label}</b><small class="muted">${hint}</small></span></label>`;
  $("#familySwitches").innerHTML = `<div class="card family">
    <h2>Playing together</h2>
    ${sw("see", "See each other", "Each PC shows what the others are playing.")}
    ${sw("join", "Join each other's games", "One tap starts the same game, only if it's approved for both.")}
    ${sw("voice", "Calls between the kids", "Adds a Talk button for each other, to talk over their headsets while they play. Turning it off ends a call.")}
  </div>`;
  document.querySelectorAll("[data-family]").forEach((c) => (c.onchange = async () => {
    try { await api("/api/parent/family", { method: "PUT", body: { [c.dataset.family]: c.checked } }); } catch (err) { c.checked = !c.checked; oops(err); }
  }));
}
// Settings: a short list, each line with how it stands in a word or two, and a page behind it.
const inApp = /KidsPCParent/.test(navigator.userAgent);
const onOff = (x) => (x ? "On" : "Off");
const SETTINGS = [
  ["Phone and access", [
    ["alerts", "Phone alerts", async () => { const d = await api("/api/parent/push"); return !d.configured ? "Not set up" : d.devices.length ? `${d.devices.length} phone${d.devices.length > 1 ? "s" : ""}` : "No phones"; }],
    ["away", "Away from home", async () => onOff(["parents", "public"].includes((await api("/api/parent/remote")).mode))]]],
  ["Rules for every kid", [
    ["sites", "Allowed websites", async () => { const d = await api("/api/parent/sites"); return d.mode === "allowlist" ? `Only these ${d.sites.length}` : "Filtered web"; }],
    ["chat", "Chat rules", async () => { const c = (await api("/api/parent/chats")).settings; return c.friends ? "Friends allowed" : c.kids ? "Kids at home only" : "Family chat only"; }],
    ["together", "Playing together", async () => { const c = (await api("/api/parent/family")).settings; return `${["see", "join", "voice"].filter((x) => c[x]).length} of 3 on`; }]]],
  ["Linked accounts", [
    ["consoles", "Nintendo and Xbox", async () => { const c = await api("/api/parent/consoles"); return [c.nintendo && "Nintendo", c.xbox && "Xbox"].filter(Boolean).join(", ") || "Not linked"; }],
    ["steam", "Steam accounts", async () => ((await api("/api/parent/steam")).has_key ? "Linked" : "No key")],
    ["skylight", "Skylight points", async () => ((await api("/api/parent/skylight")).linked ? "Linked" : "Not linked")],
    ["codes", "Sign-in codes from email", async () => { const d = await api("/api/parent/mail"), n = Object.keys(d.gmail.kids).length; return n ? `${n} Gmail${n > 1 ? "s" : ""}` : d.linked ? "Linked" : "Not linked"; }]]],
  ["Family and hub", [
    ["kids", "Add a kid", async () => ""],
    ["history", "History and clean-up", async () => ""],
    ["hub", "The hub", async () => { const h = (await api("/api/parent/installs")).hub; return h && ["rolled_back", "build_failed", "down"].includes(h.result) ? "Update failed" : h && h.self_update ? "Updates itself" : ""; }]]],
];
const SETTING_LOAD = {
  alerts: () => loadPush(), away: () => loadRemote(), consoles: () => loadConsoles(), steam: () => loadSteamLink(), skylight: () => loadSkylight(), codes: () => loadMail(),
  sites: () => loadSites(), chat: () => loadChatSettings(), together: () => loadFamilySwitches(), kids: async () => {}, history: () => loadRetention(),
  hub: async () => { $("#hubCard").innerHTML = hubCard((await api("/api/parent/installs")).hub) || `<div class="card"><p class="muted">Nothing to show yet.</p></div>`; },
};
const settingWords = {};
function loadSettingsMenu() {
  const cur = route.sub || (wide.matches ? "alerts" : "");
  $("#settingsMenu").innerHTML = SETTINGS.map(([head, rows]) => `<h2 class="sub">${head}</h2><ul class="list links">${rows.map(([key, name]) =>
    `<li><button type="button" class="${key === cur ? "on" : ""}" data-route="settings/${key}"><span>${name}</span><span class="val" data-word="${key}">${esc(settingWords[key] || "")}</span></button></li>`).join("")}</ul>`).join("")
    + (window.webkit?.messageHandlers?.kidspc ? `<h2 class="sub">This iPhone</h2><ul class="list links"><li><button type="button" id="appSetup"><span>Hub address in the app</span></button></li></ul>` : "");
  if ($("#appSetup")) $("#appSetup").onclick = () => window.webkit.messageHandlers.kidspc.postMessage("setup");
  // Some of these ask the linked service (Skylight, the mailbox): fill each in when it answers, at most once a minute.
  if (Date.now() - (loadSettingsMenu.at || 0) < 60000) return;
  loadSettingsMenu.at = Date.now();
  SETTINGS.flatMap(([, rows]) => rows).forEach(async ([key, , word]) => {
    try { settingWords[key] = await word(); } catch { settingWords[key] = ""; }
    const el = $(`[data-word="${key}"]`); if (el) el.textContent = settingWords[key];
  });
}
function openSetting(key) {
  if (!SETTING_LOAD[key]) key = "alerts";
  document.querySelectorAll("[data-setting]").forEach((x) => (x.hidden = x.dataset.setting !== key));
  loadSettingsMenu.at = 0;   // something may change here: read the words again on the way back
  Promise.resolve(SETTING_LOAD[key]()).catch(oops);
}

// Phone alerts: the GameBoundaries app on a parent's iPhone signs up here by itself; this card holds the push key and
// lets each phone pick what it hears about (push.py).
async function loadPush() {
  const d = await api("/api/parent/push"), box = $("#pushBox");
  const keyPart = d.configured
    ? `<p class="muted">Push key ${esc(d.key_id)} (team ${esc(d.team_id)}) <button class="ghost small" data-pushkeyoff="1">Remove</button></p>
       ${d.error ? `<div class="alert"><span>${esc(d.error)}</span></div>` : ""}`
    : `<details ${d.devices.length ? "open" : ""}><summary><b>Add the push key</b> <span class="muted">once, from the Apple developer account</span></summary>
       <p class="muted">developer.apple.com, Certificates, IDs &amp; Profiles, Keys, +: name it "GameBoundaries push", tick Apple Push Notifications service, Continue, Register, Download. Pick that AuthKey_….p8 file here.</p>
       <form id="pushKey"><label>Key file <input type="file" name="file" accept=".p8"></label>
         <label>Or paste it <textarea name="p8" rows="3" placeholder="-----BEGIN PRIVATE KEY-----…"></textarea></label>
         <div class="inrow"><label>Key ID <input name="key_id" maxlength="10" required placeholder="10 letters"></label>
         <label>Team ID <input name="team_id" maxlength="10" required placeholder="top right on developer.apple.com"></label></div>
         <button class="wide">Save key</button></form></details>`;
  const phone = (p) => `<li><div class="split"><span><b>${esc(p.name)}</b> <span class="muted">${p.last_error ? `last try failed: ${esc(p.last_error)}` : p.last_ok ? `last alert ${esc(localTime(p.last_ok))}` : "no alerts yet"}${p.env === "sandbox" ? " · Xcode build" : ""}</span></span>
      <button class="ghost small" data-pushoff="${p.id}">Remove</button></div>
      <div class="pushcats">${d.cats.map((c) => `<label class="pick"><input type="checkbox" data-pushdev="${p.id}" value="${c.key}" ${p.cats.includes(c.key) ? "checked" : ""}><span>${esc(c.label)}</span></label>`).join("")}</div></li>`;
  box.innerHTML = `<div class="card push"><h2>Phone alerts</h2>
    <p class="muted">The GameBoundaries app on your iPhone gets an alert the moment a kid asks for something, a picture is held, a game is blocked or a PC crashes. Alerts go from this hub straight to Apple, and tapping one opens this dashboard.</p>
    ${keyPart}
    <ul class="list">${d.devices.map(phone).join("") || `<li class="muted">${inApp ? "This phone will show here in a few seconds. If it doesn't, allow notifications for GameBoundaries in the iPhone's Settings." : "No phones yet. Install the GameBoundaries app on your iPhone and sign in there; it shows here by itself."}</li>`}</ul>
    ${d.configured && d.devices.length ? `<button class="ghost wide" id="pushTest">Send a test alert</button>` : ""}</div>`;
  const kf = $("#pushKey");
  if (kf) {
    kf.file.onchange = async () => {
      const f = kf.file.files[0]; if (!f) return;
      kf.p8.value = await f.text();
      const m = f.name.match(/AuthKey_([A-Z0-9]{10})/); if (m) kf.key_id.value = m[1];
    };
    kf.onsubmit = async (e) => {
      e.preventDefault();
      try { await api("/api/parent/push/key", { method: "PUT", body: { p8: kf.p8.value, key_id: kf.key_id.value.trim().toUpperCase(), team_id: kf.team_id.value.trim().toUpperCase() } }); loadPush().catch(oops); }
      catch (err) { oops(err); }
    };
  }
  box.querySelectorAll("[data-pushkeyoff]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: "Remove the push key?", text: "Phones stop getting alerts until a key is added again.", ok: "Remove", kind: "bad" })) return;
    try { await api("/api/parent/push/key", { method: "DELETE" }); } catch (err) { oops(err); } loadPush().catch(oops);
  }));
  box.querySelectorAll("[data-pushoff]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/push/devices/${b.dataset.pushoff}`, { method: "DELETE" }); } catch (err) { oops(err); } loadPush().catch(oops);
  }));
  box.querySelectorAll("[data-pushdev]").forEach((c) => (c.onchange = async () => {
    const id = c.dataset.pushdev, cats = [...box.querySelectorAll(`[data-pushdev="${id}"]:checked`)].map((x) => x.value);
    try { await api(`/api/parent/push/devices/${id}`, { method: "PUT", body: { cats } }); } catch (err) { c.checked = !c.checked; oops(err); }
  }));
  if ($("#pushTest")) $("#pushTest").onclick = async () => {
    try { const r = await api("/api/parent/push/test", { method: "POST" });
      sheet({ title: r.results.every((x) => x.ok) ? "Sent" : "Some didn't send", cancel: "",
        text: r.results.map((x) => `${x.name}: ${x.ok ? "sent" : x.error}`).join("\n") }); loadPush().catch(oops); }
    catch (err) { oops(err); }
  };
}

// Away from home (remote.py): the switch that lets the dashboard answer at its outside address, that address (the
// iPhone app reads it to fill in its own "Away from home" field), and the last sign-ins from outside.
async function loadRemote() {
  const d = await api("/api/parent/remote"), box = $("#remoteBox");
  const on = d.mode === "parents" || d.mode === "public";
  const recent = d.recent.map((e) => `<li><span class="muted">${esc(when(e.at))}</span> ${e.kind === "outside_signin" ? esc(e.detail) + " signed in" : "Outside sign-in paused: " + esc(e.detail)}</li>`).join("");
  box.innerHTML = `<div class="card remote"><h2>Away from home</h2>
    <p class="muted">Lets you and the other parent open this dashboard, and answer alerts, when you're not on the home Wi-Fi. It's behind your password; the kids' PCs and their setup page stay home-only.</p>
    ${d.switchable ? `<label class="switch"><input type="checkbox" id="remoteOn" ${on ? "checked" : ""}>
      <span><b>Open the dashboard from outside</b><small class="muted">Off: only on the home Wi-Fi.</small></span></label>
    <form id="remoteForm" class="inrow"><label>Outside address <input name="address" value="${esc(d.address)}" placeholder="kids.example.com" maxlength="200"></label>
      <button class="ghost">Save</button></form>` : `<p class="muted">Set in the hub's config file: ${esc(d.mode)}.</p>`}
    ${d.paused_minutes ? `<div class="alert"><span>Signing in from outside is paused for ${d.paused_minutes} more minutes after many wrong passwords.</span></div>` : ""}
    ${on && d.address ? `<p class="muted">In the GameBoundaries app on your iPhone: Setup, Away from home: <b>${esc(d.address.replace("https://", ""))}</b></p>` : ""}
    ${recent ? `<details><summary>Sign-ins from outside</summary><ul class="list">${recent}</ul></details>` : ""}
    <p class="muted">You're ${d.here === "home" ? "on the home network" : "away from home"} right now.</p></div>`;
  const save = async (mode) => {
    try { await api("/api/parent/remote", { method: "PUT", body: { mode, address: $("#remoteForm").address.value } }); }
    catch (err) { oops(err); }
    loadRemote().catch(oops);
  };
  if ($("#remoteOn")) $("#remoteOn").onchange = async (e) => {
    if (!e.target.checked && d.here === "outside" &&
        !await sheet({ title: "Turn off outside access?", text: "You're away from home, so this page stops answering until you're back on the home Wi-Fi.", ok: "Turn off", kind: "bad" })) {
      e.target.checked = true; return;
    }
    save(e.target.checked ? "parents" : "lan_only");
  };
  if ($("#remoteForm")) $("#remoteForm").onsubmit = (e) => { e.preventDefault(); save($("#remoteOn").checked ? "parents" : "lan_only"); };
}

function fillKidSelects() {
  if ($("#inviteKids").querySelectorAll("input").length !== state.kids.length)
    $("#inviteKids").innerHTML = state.kids.map((k) => `<label class="pick"><input type="checkbox" name="kid_ids" value="${esc(k.id)}" checked><span>${esc(k.name)}</span></label>`).join(" ");
  if ($("#gameKids").querySelectorAll("input").length !== state.kids.length) {
    $("#gameKids").querySelectorAll("label").forEach((l) => l.remove());
    $("#gameKids").insertAdjacentHTML("beforeend", state.kids.map((k) => `<label><input type="checkbox" name="kid" value="${k.id}" checked>${esc(k.name)}</label>`).join(""));
  }
}

const kidName = (id) => (state.kids.find((k) => k.id === id) || {}).name || id;

// Visit times arrive as ISO text from the PC; show them like every other time on the dashboard.
const when = (at) => { const d = new Date(at); return isNaN(d) ? at : d.toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }); };
const localTime = (utc) => new Date(utc.replace(" ", "T") + (utc.endsWith("Z") || utc.includes("+") ? "" : "Z"))
  .toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" });

async function loadStuck() {
  const d = await api("/api/parent/installs");
  // One card however many there are; open by itself only when nothing else is waiting.
  const rows = d.pcs.flatMap((p) => p.games.filter((g) => ["needs", "bad"].includes(g.plain.tone)).map((g) => installRow(g, p, true)));
  const was = $("#stuck details"), open = was ? was.open : rows.length < 3;
  $("#stuck").innerHTML = rows.length ? `<details class="card fold" ${open ? "open" : ""}><summary><b>${rows.length} game${rows.length > 1 ? "s" : ""} can't install yet</b></summary><ul class="list">${rows.join("")}</ul></details>` : "";
  wireInstalls($("#stuck"), () => { loadStuck(); refresh().catch(() => {}); });
}
// Pictures and videos the picture check held (screening.py): look, then let through or remove.
async function loadHeld() {
  const d = await api("/api/parent/chat-held");
  state.held = d.held.length;
  $("#heldBox").innerHTML = d.held.length ? `<h2 class="sub">Held pictures</h2>
    <p class="hint">The picture check on your server thought these might show nudity, so the kids haven't seen them. Look, then let through or remove.</p>
    <div class="heldgrid">${d.held.map((m) => `<div class="card held"><div class="who">${esc(m.sender)}${m.friend ? " (friend)" : ""} in ${esc(convTitle(m.conv))}</div>
      <details><summary>Show it</summary>${m.video ? clipHtml(m, picUrl(m.id), vidUrl(m.id)) : `<img src="${picUrl(m.id)}" alt="Held picture" loading="lazy">`}</details>
      ${m.text ? `<div>${esc(m.text)}</div>` : ""}<div class="muted">${esc(new Date(m.at).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }))}</div>
      <div class="actions even"><button class="good" data-release="${m.id}">Let it through</button><button class="bad" data-remove="${m.id}">Remove</button></div></div>`).join("")}</div>` : "";
  $("#heldBox").querySelectorAll("[data-release]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/chat/${b.dataset.release}/release`, { method: "POST" }); } catch (err) { return oops(err); }
    loadHeld(); refresh().catch(() => {});
  }));
  wireRemove($("#heldBox"), () => { loadHeld(); refresh().catch(() => {}); });
}
// A kid asked for a group chat: who he picked, then Start it (optionally without some of them) or Decline.
async function loadGroupAsks() {
  const asks = await api("/api/parent/group-asks");
  $("#groupAsks").innerHTML = asks.map((a) => `<div class="card req" data-ask="${a.id}"><div class="who">${esc(a.kid_name)} asks for a group chat</div>
    <div class="what">${esc(a.name || "A new group")}</div>${a.note ? `<div class="note">"${esc(a.note)}"</div>` : ""}
    <div class="muted">Tap someone to leave them out.</div>
    <div class="addpick">${a.members.map((m, i) => `<label class="pick"><input type="checkbox" value="${i}" checked ${m.kind === "kid" && m.who === a.kid_id ? "disabled" : ""}><span>${esc(m.name)}${m.kind === "friend" ? " (friend)" : m.kind === "relative" ? " (family)" : ""}</span></label>`).join("")}</div>
    <div class="muted">${esc(localTime(a.created_at))}</div>
    <div class="actions even"><button class="good" data-askok="${a.id}">Start the group</button><button class="bad" data-askno="${a.id}">Decline</button></div></div>`).join("");
  $("#groupAsks").querySelectorAll("[data-askok]").forEach((b) => (b.onclick = async () => {
    const a = asks.find((x) => x.id === +b.dataset.askok), card = b.closest("[data-ask]");
    const members = [...card.querySelectorAll("input:checked")].map((i) => a.members[+i.value]).map(({ kind, who }) => ({ kind, who }));
    try { await api(`/api/parent/group-asks/${a.id}/approve`, { method: "POST", body: { members } }); } catch (err) { return oops(err); }
    loadGroupAsks(); refresh().catch(() => {}); loadConvs().catch(() => {});
  }));
  $("#groupAsks").querySelectorAll("[data-askno]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/group-asks/${b.dataset.askno}/decline`, { method: "POST" }); } catch (err) { return oops(err); }
    loadGroupAsks(); refresh().catch(() => {});
  }));
}
const convTitle = (id) => id === "family" ? "the family chat" : id === "kids" ? "Kids at home" : ((chat.convs.find((c) => c.id === id) || {}).title || "a friend's chat");
async function loadRequests() {
  loadStuck().catch(() => { $("#stuck").innerHTML = ""; });
  loadBuying().catch(() => { $("#buyingBox").innerHTML = ""; });
  loadHeld().catch(() => { $("#heldBox").innerHTML = ""; });
  loadGroupAsks().catch(() => { $("#groupAsks").innerHTML = ""; });
  const [reqs, games] = await Promise.all([api("/api/parent/requests"), api("/api/parent/games")]);
  state.shownSig = "";   // the next check takes the page as it is now
  $("#requests").innerHTML = reqs.length ? reqs.map((r) => {
    const what = r.kind === "time" ? `${fmtMin(+r.detail) || esc(r.detail)} more time` : r.kind === "game" ? `Game: ${esc(r.detail)}` : r.kind === "admin" ? `Run ${esc(r.detail)} as administrator` : r.kind === "gift" ? "Accept a Steam gift" : `Website: ${esc(r.detail)}`;
    const gamePick = r.kind === "game"
      ? `<select data-gamefor="${r.id}"><option value="">Choose the game…</option>
           <optgroup label="Already in the catalogue">${games.map((g) => `<option value="${g.id}">${esc(g.title)}</option>`).join("")}</optgroup>
           <optgroup label="Searching Steam…" data-steamfor="${r.id}"></optgroup></select>
         <img class="art" data-artfor="${r.id}" hidden alt=""><div class="muted" data-infofor="${r.id}"></div>` : "";
    // He offered Skylight chore points for this game: Buy takes them, Approve or Decline leaves them with him.
    const pts = r.kind === "game" && r.points;
    const paid = pts ? `<div class="pointsoffer"><b>Paying with ${r.points} Skylight points</b>${r.price ? ` <span class="muted">for ${esc(r.price)}</span>` : ""}
      <div class="muted">Buy takes the points; they go back if you cancel the purchase. Approve without buying, or Decline, leaves him his points.</div></div>` : "";
    // A program on his PC wants administrator rights. The PC runs just that one; his account doesn't change.
    const a = r.kind === "admin" && r.admin;
    const admin = a ? `<div class="muted">${a.publisher ? `Made by <b>${esc(a.publisher)}</b>` : `<b class="bad">Unknown maker.</b> Say yes only if you know what this is.`}${a.game ? ` · while playing ${esc(a.game)}` : ""}</div>${a.own_game ? `<div class="muted">This game needs it at every start. A yes counts every time, until the game updates this program.</div>` : ""}
      <details><summary class="muted">Details</summary><div class="muted" style="overflow-wrap:anywhere">${esc(a.path)}${a.args ? `<br>Options: ${esc(a.args)}` : ""}${a.computer ? `<br>On ${esc(a.computer)}` : ""}</div></details>` : "";
    const actions = a && a.own_game
      ? `<button class="good" data-decide="${r.id}" data-ok="1">Allow</button>`
      : a
      ? `<button class="good" data-decide="${r.id}" data-ok="1">Allow once</button><button class="good" data-decide="${r.id}" data-ok="1" data-always="1">Allow every time</button>`
      : pts
      ? `<button class="hot" data-buyreq="${r.id}" data-kid="${esc(r.kid_id)}">Buy with ${r.points} points</button><button class="good" data-decide="${r.id}" data-ok="1">Approve, no points</button>`
      : `<button class="good" data-decide="${r.id}" data-ok="1">${r.kind === "time" ? `Give ${fmtMin(+r.detail)}` : "Approve"}</button>${r.kind === "game" ? `<button class="hot" data-buyreq="${r.id}" data-kid="${esc(r.kid_id)}">Approve &amp; buy</button>` : ""}`;
    const asked = +r.detail, give = r.kind === "time" ? `<div class="join" role="group" aria-label="How much time to give">${[...new Set([15, 30, 60, asked])].sort((x, y) => x - y).map((m) => `<button type="button" data-give="${r.id}" data-min="${m}" class="${m === asked ? "on" : ""}">${m === 60 ? "1h" : fmtMin(m)}</button>`).join("")}</div>` : "";
    return `<div class="card req"><div class="who">${r.asked_by ? `${esc(r.asked_by)} asks for` : `${esc(kidName(r.kid_id))}${a ? "'s PC asks to" : " asks for"}`}<span class="muted">${esc(localTime(r.created_at))}</span></div><div class="what">${what}</div>
      ${paid}${admin}${r.note ? `<div class="note">"${esc(r.note)}"</div>` : ""}
      ${r.kind === "site" ? `<div class="muted">${r.asked_by ? `To fix something on ${esc(kidName(r.kid_id))}'s PC. ` : ""}Yes opens it for every kid. <a href="https://${esc(r.detail)}" target="_blank" rel="noopener noreferrer">Look at it first</a></div>` : ""}
      ${r.kind === "gift" ? `<div class="muted">A gift is waiting in Steam. Yes opens the Steam store on ${esc(kidName(r.kid_id))}'s PC for 30 minutes so it can be accepted, then closes it again. Look in Steam for who sent it.</div>` : ""}
      ${gamePick}${give}
      <div class="actions even"><button class="ghost no" data-decide="${r.id}" data-ok="0">Decline</button>${actions}</div></div>`;
  }).join("") : "";
  // Fill each game request with matches from every store and preselect the best one.
  reqs.filter((r) => r.kind === "game").forEach(async (r) => {
    const group = $(`[data-steamfor="${r.id}"]`), sel = $(`[data-gamefor="${r.id}"]`), img = $(`[data-artfor="${r.id}"]`);
    const inCat = games.find((g) => g.title.toLowerCase() === r.detail.toLowerCase());
    if (inCat) sel.value = inCat.id;
    let hits = [];
    const picked = r.ref || "";   // the exact game and store he picked on his screen, e.g. "battlenet:WoWC"
    try {
      if (picked.startsWith("steam:")) {   // a Steam pick goes first even if his words match other games better
        const a = await api(`/api/parent/steam/app/${picked.slice(6)}`);
        if (a.appid) hits.push(...(await api(`/api/parent/games/search?q=${encodeURIComponent(a.name)}`)).results
          .filter((h) => h.platforms.some((p) => `steam:${p.launch_ref}` === picked)).slice(0, 1));
      }
      const more = (await api(`/api/parent/games/search?q=${encodeURIComponent(r.detail)}`)).results;
      hits = hits.concat(more.filter((h) => !hits.some((x) => x.title === h.title)));
    } catch {}
    // The platform to add: the one he picked when this game has it, otherwise the game's default store.
    const platOf = (h) => h.platforms.find((p) => p.addable && `${p.launcher}:${p.launch_ref}` === picked) || h.platforms[h.default];
    hits = hits.filter((h) => h.default !== null);
    const refOf = (h) => { const p = platOf(h); return `${p.launcher}:${p.launch_ref}`; };
    hits.sort((a, b) => (refOf(b) === picked) - (refOf(a) === picked));   // his pick first
    const byRef = Object.fromEntries(hits.map((h) => [refOf(h), h]));
    const info = $(`[data-infofor="${r.id}"]`);
    group.label = hits.length ? "Add from the stores" : "No store matches";
    group.innerHTML = hits.map((h) => `<option value="${esc(refOf(h))}" data-img="${esc(h.image_url)}">${esc(h.title)} · ${esc(platOf(h).label)}${h.esrb ? ` (${esc(h.esrb)})` : ""}${refOf(h) === picked ? " ← the one he picked" : ""}</option>`).join("");
    const showArt = () => {
      const o = sel.selectedOptions[0]; const src = o?.dataset.img || games.find((g) => String(g.id) === sel.value)?.image_url;
      img.hidden = !src; if (src) { img.onerror = () => { img.hidden = true; }; img.src = src; }
      const h = byRef[sel.value];
      info.innerHTML = h ? gameFacts(h, platOf(h)) : "";
    };
    if (picked && byRef[picked]) sel.value = picked;
    else if (!sel.value && hits.length) sel.value = refOf(hits[0]);
    sel.onchange = showArt; showArt();
  });
  document.querySelectorAll("[data-give]").forEach((b) => (b.onclick = () => {
    const card = b.closest(".req"), ok = card.querySelector('[data-decide][data-ok="1"]');
    card.querySelectorAll("[data-give]").forEach((x) => x.classList.toggle("on", x === b));
    ok.dataset.minutes = b.dataset.min; ok.textContent = `Give ${fmtMin(+b.dataset.min)}`;
  }));
  document.querySelectorAll("[data-decide]").forEach((b) => (b.onclick = async () => {
    const pick = $(`[data-gamefor="${b.dataset.decide}"]`);
    const body = { approve: b.dataset.ok === "1" };
    if (b.dataset.always) body.always = true;
    if (body.approve && b.dataset.minutes) body.minutes = +b.dataset.minutes;
    if (!body.approve) {
      const reason = await sheet({ title: `Tell ${kidName(reqs.find((r) => String(r.id) === b.dataset.decide)?.kid_id)} why?`, text: "Optional. It shows on his screen.", input: "Maybe when you're older", ok: "Decline", kind: "bad" });
      if (reason === null) return;
      body.reason = reason;
    }
    if (pick && body.approve) {
      if (!pick.value) return sheet({ title: "Choose the game first", cancel: "" });
      if (pick.value.includes(":")) body.ref = pick.value; else body.game_id = +pick.value;
    }
    try { await api(`/api/parent/requests/${b.dataset.decide}`, { method: "POST", body }); } catch (err) { return oops(err); }
    toast(body.approve ? `Approved for ${kidName(reqs.find((r) => String(r.id) === b.dataset.decide)?.kid_id)}` : "Declined");
    loadRequests(); refresh();
  }));
  document.querySelectorAll("[data-buyreq]").forEach((b) => (b.onclick = async () => {
    const pick = $(`[data-gamefor="${b.dataset.buyreq}"]`);
    if (!pick || !pick.value) return sheet({ title: "Choose the game first", cancel: "" });
    const body = { kid_id: b.dataset.kid, request_id: +b.dataset.buyreq };
    if (pick.value.includes(":")) body.ref = pick.value; else body.game_id = +pick.value;
    await buy(body, b, async (err) => {
      // His points ran short since he asked (spent in Skylight): offer to buy it anyway, without his points.
      if (!/points now/.test(err.message)) return false;
      if (!await sheet({ title: "Not enough points now", text: `${err.message}`, ok: "Buy without points" })) return true;
      await buy({ ...body, use_points: false }, b);
      return true;
    });
    loadRequests(); refresh();
  }));
}

// Buying a game. No store lets the hub pay, so Buy approves the game, opens the store's own page with the steps to get
// it onto the right kid's account, and the hub watches for it to arrive (purchases.py). No payment details pass through here.
async function buy(body, btn, onError = null) {
  const label = btn ? btn.textContent : "";
  if (btn) { btn.disabled = true; btn.textContent = "Opening…"; }
  let d;
  try { d = await api("/api/parent/purchases", { method: "POST", body }); }
  catch (err) {
    if (btn) { btn.disabled = false; btn.textContent = label; }
    if (onError && await onError(err)) return;
    return oops(err);
  }
  await buySheet(d.guide, d.purchase);
}
async function buyGuide(kid, gid) {
  let d;
  try { d = await api(`/api/parent/buy/${encodeURIComponent(kid)}/${gid}`); } catch (err) { return oops(err); }
  return buySheet(d.guide, d.purchase);
}
function buySheet(g, p) {
  return new Promise((resolve) => {
    const d = $("#buySheet");
    $("#buyTitle").textContent = g.title;
    $("#buyPrice").textContent = g.price || "";
    $("#buySteps").innerHTML = g.steps.map((x) => `<li>${esc(x)}</li>`).join("");
    $("#buyDetects").textContent = p ? g.detects : "";
    const go = $("#buyGo");
    go.hidden = !g.url; go.href = g.url || "#";
    go.textContent = g.kind === "included" ? "Open Xbox" : g.kind === "free" || g.kind === "owned" ? `Open ${g.store}` : `Open ${g.store}`;
    $("#buyDone").hidden = $("#buyCancel").hidden = !p;
    d.returnValue = "cancel";
    d.onclose = async () => {
      const v = d.returnValue;
      try {
        if (p && v === "bought") await api(`/api/parent/purchases/${p.id}/bought`, { method: "POST" });
        if (p && v === "cancelbuy") await api(`/api/parent/purchases/${p.id}/cancel`, { method: "POST" });
      } catch (err) { oops(err); }
      if (v !== "cancel") reloadBuyViews();
      resolve(v);
    };
    d.showModal();
  });
}
function reloadBuyViews() {
  if (!panel("home").hidden) loadRequests().catch(() => {});
  if (!$('[data-panel="games"]').hidden) loadGames();
  if (!$('[data-panel="family"]').hidden) loadPcs();
}
function boughtRow(p) {
  const art = p.image_url ? `<img src="${esc(p.image_url)}" alt="" loading="lazy" onerror="this.replaceWith(Object.assign(document.createElement('span'), { className: 'noart' }))">` : `<span class="noart" aria-hidden="true"></span>`;
  const when = p.state === "bought" ? (p.bought_at || p.started_at) : p.started_at;
  const btns = p.state === "started"
    ? `${p.url ? `<a class="button small" href="${esc(p.url)}" target="_blank" rel="noopener noreferrer">Store</a>` : ""}<button class="ghost small" data-bought="${p.id}">I bought it</button>` : "";
  return `<li>${art}<div class="what"><b>${esc(p.title)}</b> for ${esc(p.kid_name)}${p.price ? ` · ${esc(p.price)}` : ""}
      <div class="muted">${esc(p.words)} ${esc(p.started_by)} pressed Buy ${esc(ago(p.started_at))}${p.state === "bought" && when !== p.started_at ? `, arrived ${esc(ago(when))}` : ""}.</div></div>
    <div class="do">${btns}</div></li>`;
}
function wireBought(root) {
  root.querySelectorAll("[data-bought]").forEach((b) => (b.onclick = async () => {
    b.disabled = true;
    try { await api(`/api/parent/purchases/${b.dataset.bought}/bought`, { method: "POST" }); } catch (err) { oops(err); }
    reloadBuyViews();
  }));
}
async function loadBuying() {
  const d = await api("/api/parent/purchases");
  $("#buyingBox").innerHTML = d.open.length ? `<h2 class="sub">Being bought</h2><ul class="list bought">${d.open.map(boughtRow).join("")}</ul>` : "";
  wireBought($("#buyingBox"));
}
async function loadBought() {
  const d = await api("/api/parent/purchases"), all = [...d.open, ...d.done.filter((p) => p.state === "bought")];
  $("#boughtCard").hidden = !all.length;
  $("#bought").innerHTML = all.map(boughtRow).join("");
  wireBought($("#bought"));
}

// Activity: one feed of what the kids did, in plain words (portal.py builds the lines) --------------
const feedState = { kid: "", group: "", days: 7 };
const GROUP_WORDS = { "": "Everything", played: "Played", blocked: "Blocked", installs: "Installs", chats: "Chats and calls", requests: "Requests", time: "Time", parents: "Parents" };
async function loadFeed() {
  const q = new URLSearchParams({ kid: feedState.kid, days: feedState.days, group: feedState.group });
  const [f, all] = await Promise.all([api(`/api/parent/feed?${q}`), feedState.group ? api(`/api/parent/feed?${new URLSearchParams({ kid: feedState.kid, days: feedState.days })}`) : null]);
  const counts = (all || f).counts, total = Object.values(counts).reduce((a, b) => a + b, 0);
  $("#feedTitle").hidden = !!feedState.kid;
  $("#feedGroup").innerHTML = Object.entries(GROUP_WORDS).filter(([g]) => !g || counts[g] || g === feedState.group)
    .map(([g, w]) => `<option value="${g}" ${g === feedState.group ? "selected" : ""}>${w} (${g ? counts[g] || 0 : total})</option>`).join("");
  const byDay = [];
  for (const i of f.items) {
    const d = new Date(i.at), key = d.toDateString();
    let day = byDay.find((x) => x.key === key);
    if (!day) byDay.push(day = { key, label: ago(i.at).replace(/^./, (c) => c.toUpperCase()) + (ago(i.at).match(/ago$|day$/) ? "" : `, ${d.toLocaleDateString([], { month: "short", day: "numeric" })}`), items: [] });
    day.items.push(i);
  }
  const t = (iso) => new Date(iso).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  $("#feed").innerHTML = byDay.map((d) => `<h3 class="feedday">${esc(d.label)}</h3><ul class="list feed">${d.items.map((i) => feedRow(i, t)).join("")}</ul>`).join("")
    || `<div class="card"><p class="muted">Nothing ${feedState.days == 1 ? "today" : `in the last ${feedState.days} days`}${feedState.group ? " of this kind" : ""} yet.</p></div>`;
  document.querySelectorAll("[data-allowapp]").forEach((b) => (b.onclick = () => allowProgram(b.dataset.kid, b.dataset.allowapp).then((ok) => ok && loadFeed()).catch(oops)));
}

// One line of the feed: what happened, when, and (for a stopped program) the button that lets it run.
function feedRow(i, t) {
  return `<li class="g-${i.group}"><span class="gdot" aria-hidden="true"></span>
      <div><div>${esc(i.text)}${i.minutes ? ` <span class="pill">${fmtMin(i.minutes)}</span>` : ""}</div>
      <div class="muted">${esc(t(i.at))}${i.until && i.minutes > 1 ? ` to ${esc(t(i.until))}` : ""}${!feedState.kid && state.kids.length > 1 && !i.text.includes(kidName(i.kid_id)) ? ` · ${esc(kidName(i.kid_id))}` : ""}</div>
      ${i.path ? `<div class="muted small">${esc(i.path)}</div>${i.allowed ? "" : `<button class="ghost small" data-allowapp="${esc(i.path)}" data-kid="${esc(i.kid_id)}">Allow this program</button>`}` : ""}</div></li>`;
}
// Home: the last few things that happened, for every kid.
async function loadLatest() {
  const f = await api("/api/parent/feed?days=2");
  const t = (at) => `${ago(at).replace(/^./, (c) => c.toUpperCase())} ${new Date(at).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" })}`;
  const html = f.items.length ? `<h2 class="sub split">Lately <button class="text" data-route="activity">See all</button></h2>
    <ul class="list feed">${f.items.slice(0, 5).map((i) => feedRow({ ...i, path: "", until: "" }, t)).join("")}</ul>` : "";
  if (loadLatest.last !== html) $("#latest").innerHTML = loadLatest.last = html;
}

// A program the PC stopped because it isn't in a folder an administrator installed to (the app allow-list).
async function allowProgram(kid, path) {
  const name = path.split("\\").pop().replace(/\.(exe|com|bat|cmd|msi|scr)$/i, "");
  if (!await sheet({ title: `Let ${name} run on ${kidName(kid)}'s PC?`, ok: "Allow it",
    text: `Only allow programs you know. It sits in ${path.slice(0, path.length - path.split("\\").pop().length) || path}, which isn't a folder programs get installed to, so anyone could have put it there. It can start after the PC's next restart or sign-in (Windows reads its rules then). You can take it back under PC on the kid's page.` })) return false;
  await api(`/api/parent/kids/${kid}/allowed-apps`, { method: "POST", body: { path } });
  return true;
}
$("#feedGroup").onchange = (e) => { feedState.group = e.target.value; loadFeed().catch(oops); };
$("#feedDays").onchange = (e) => { feedState.days = +e.target.value; loadFeed().catch(oops); };

// Web: one kid's searches and pages, a few at first and the rest on "Show all".
const webAll = { searches: false, visits: false };
async function loadWeb() {
  const kid = route.kid, src = $("#webSource").value, days = $("#webDays").value;
  const [visits, sites, searches] = await Promise.all([
    api(`/api/parent/visits/${kid}?limit=200&days=${days}${src ? `&source=${src}` : ""}`), api("/api/parent/sites"), api(`/api/parent/searches/${kid}?limit=100&days=${days}`),
  ]);
  if (kid !== route.kid) return;   // switched while this was on its way
  const none = { 1: "today", 7: "in the last 7 days", 0: "kept" }[days], allow = sites.mode === "allowlist";
  const some = (key, rows, empty) => {
    const cut = !webAll[key] && rows.length > 8;
    $(`#${key}`).innerHTML = (cut ? rows.slice(0, 7) : rows).join("") + (cut ? `<li class="moreline"><button class="text" data-weball="${key}">Show all ${rows.length}</button></li>` : "") || `<li class="muted">${empty}</li>`;
  };
  some("searches", searches.map((q) => `<li>${q.flagged ? '<span class="tagline bad">Flagged</span> ' : ""}${esc(q.term)}<div class="muted">${esc(when(q.at))}</div></li>`), `No searches ${none}.`);
  some("visits", visits.map((v) => `<li class="split"><span>${v.blocked ? '<span class="tagline bad">Blocked</span> ' : ""}<b>${esc(v.title || v.domain)}</b>
    <span class="muted line url">${esc((v.url || v.domain).replace(/^https?:\/\/(www\.)?/, ""))}</span><span class="muted line">${esc(when(v.at))} · ${v.source === "chrome" ? "Chrome" : "network"}</span></span>
    ${v.blocked && allow && !sites.sites.includes(v.domain) ? `<button class="soft small" data-allowsite="${esc(v.domain)}">Allow</button>` : ""}</li>`), `No pages ${none}.`);
  $("#webMode").textContent = allow ? `Only these ${sites.sites.length}` : "Filtered web";
  document.querySelectorAll("[data-weball]").forEach((b) => (b.onclick = () => { webAll[b.dataset.weball] = true; loadWeb().catch(oops); }));
  document.querySelectorAll("[data-allowsite]").forEach((b) => (b.onclick = async () => {
    const d = b.dataset.allowsite;
    if (!await sheet({ title: `Allow ${d}?`, text: "It opens for every kid, from their next page load.", ok: "Allow" })) return;
    try { await api("/api/parent/sites", { method: "POST", body: { domain: d } }); toast(`${d} is allowed`); } catch (err) { oops(err); }
    loadWeb().catch(oops);
  }));
}
// Settings: the websites every kid may open.
async function loadSites() {
  const d = await api("/api/parent/sites");
  $("#sitesMode").textContent = d.mode === "allowlist" ? "The kids can open these websites and nothing else." : "The web is open to the kids, with a filter. These are sites you picked out; they don't limit anything in this mode.";
  $("#sites").innerHTML = d.sites.map((x) => `<li class="split"><span>${esc(x)}</span><button class="ghost small" data-delsite="${esc(x)}">Remove</button></li>`).join("") || `<li class="muted">None yet.</li>`;
  document.querySelectorAll("[data-delsite]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/sites/${encodeURIComponent(b.dataset.delsite)}`, { method: "DELETE" }); toast(`${b.dataset.delsite} removed`, async () => { await api("/api/parent/sites", { method: "POST", body: { domain: b.dataset.delsite } }); loadSites(); }); } catch (err) { oops(err); }
    loadSites().catch(oops);
  }));
}
$("#webSource").onchange = $("#webDays").onchange = () => { webAll.searches = webAll.visits = false; loadWeb().catch(oops); };
document.querySelectorAll("[data-clearweb]").forEach((b) => (b.onclick = async () => {
  const kid = route.kid, what = b.dataset.clearweb === "searches" ? "searches" : "pages and sites";
  if (!await sheet({ title: `Clear ${kidName(kid)}'s ${what}?`, text: "This deletes all of them from the hub, not just the ones showing.", ok: "Clear", kind: "bad" })) return;
  try { await api(`/api/parent/history/${b.dataset.clearweb}?kid_id=${encodeURIComponent(kid)}`, { method: "DELETE" }); } catch (err) { return oops(err); }
  loadWeb();
}));
$("#siteForm").onsubmit = async (e) => {
  e.preventDefault();
  try { await api("/api/parent/sites", { method: "POST", body: { domain: new FormData(e.target).get("domain") } }); e.target.reset(); } catch (err) { oops(err); }
  loadSites().catch(oops);
};

// The label on the kid's tile for how the brothers can play a game together.
const TOGETHER = [["", "One player"], ["online", "Play together online"], ["same_screen", "Same screen"]];

// What a parent needs to decide on a game: rating, where it's on, and how to get it.
function gameFacts(h, p) {
  const d = h.details || {};
  const others = h.platforms.filter((x) => x !== p).map((x) => x.label);
  const how = p.platform === "steam"
    ? (d.free ? "Free on Steam" : `${esc(d.price || "Paid")} · Approve &amp; buy takes you to Steam's checkout (<a href="https://store.steampowered.com/app/${esc(p.launch_ref)}" target="_blank" rel="noopener">store page</a>)`)
    : p.platform === "battlenet" ? "Through Battle.net: he signs in to Blizzard's app on his PC, and the game downloads there"
    : p.platform === "epic" ? `Through the Epic Games app on his PC${p.note ? ` (${esc(p.note.toLowerCase())})` : ""}. Free Epic games still need adding to his Epic account, and an under-13 Epic account needs your OK in Epic's parental controls first`
    : p.platform === "minecraft" ? "Through the Minecraft Launcher on his PC, signed in with his Microsoft account. One purchase (Minecraft: Java &amp; Bedrock Edition for PC) has both editions, and PC Game Pass includes it too"
    : "Included with PC Game Pass, through the Xbox app";
  return [h.esrb ? `<b>Rated ${esc(h.esrb)}</b>${d.esrb_descriptors ? `: ${esc(d.esrb_descriptors)}` : ""}` : "No ESRB rating listed",
    h.adult ? `<span class="tagline bad">Adult content</span>` : "", d.content_notes ? esc(d.content_notes) : "", esc(d.description || ""),
    how, others.length ? `Also on ${esc(others.join(", "))}` : "",
  ].filter(Boolean).join("<br>");
}

let gameHits = [];
// ESRB order for the "Rated up to" menu. RP (rating pending) and unrated games count as unknown: shown, marked.
const ESRB_RANK = { EC: 0, E: 1, "E10+": 2, T: 3, M: 4, AO: 5 };
const overCap = (h) => { const max = $("#gameMax").value; return !!max && (h.adult || (h.esrb in ESRB_RANK && ESRB_RANK[h.esrb] > ESRB_RANK[max])); };
function gameNote() {
  const note = $("#gameSearchNote"), hidden = gameHits.filter(overCap).length, shown = gameHits.length - hidden;
  if (!gameHits.length) return;
  note.textContent = (shown ? "Tap a store to choose where he gets it." : "Every match is rated above your limit.")
    + (hidden ? ` ${hidden} game${hidden > 1 ? "s" : ""} rated above ${$("#gameMax").selectedOptions[0].textContent.replace(/^Up to |^Rated | only$/g, "")} hidden.` : "");
}
const SEARCH_NOTE = "Searches Steam, Battle.net, Epic Games and PC Game Pass together.";
function renderGameHits() {
  $("#gameResults").innerHTML = gameHits.map((h, i) => {
    if (overCap(h)) return "";
    const p = h.platforms[h.pick ?? h.default ?? 0];
    const kids = state.kids.map((k) => `<label><input type="checkbox" data-hitkid="${i}" value="${k.id}" checked> ${esc(k.name)}</label>`).join("");
    return `<li>${h.image_url ? `<img class="art" src="${esc(h.image_url)}" alt="" loading="lazy" onerror="this.remove()">` : ""}
      <b>${esc(h.title)}</b> ${h.esrb ? `<span class="tagline rating">${esc(h.esrb)}</span>` : ""} ${h.adult ? `<span class="tagline bad">Adult</span>` : ""}
      <div class="chips">${h.platforms.map((x, j) => `<button type="button" class="chip${x === p && x.addable ? " on" : ""}" data-hit="${i}" data-plat="${j}" ${x.addable ? "" : "disabled"}>${esc(x.label)}</button>`).join("")}</div>
      <div class="muted">${p.addable ? gameFacts(h, p) : esc(p.note)}</div>
      ${p.addable ? `<div class="actions">${kids}<button class="small" data-addhit="${i}">${p.game_id ? "Approve" : "Add"}</button></div>` : ""}</li>`;
  }).join("");
  document.querySelectorAll("[data-plat]").forEach((b) => (b.onclick = () => { gameHits[b.dataset.hit].pick = +b.dataset.plat; renderGameHits(); }));
  document.querySelectorAll("[data-addhit]").forEach((b) => (b.onclick = async () => {
    const h = gameHits[b.dataset.addhit], p = h.platforms[h.pick ?? h.default];
    const kids = [...document.querySelectorAll(`[data-hitkid="${b.dataset.addhit}"]:checked`)].map((c) => c.value);
    try { await api("/api/parent/games/from-search", { method: "POST", body: { ref: `${p.launcher}:${p.launch_ref}`, approved_for: kids } }); } catch (err) { return oops(err); }
    b.textContent = "Added"; b.disabled = true; toast(`${h.title} is approved and installs by itself`);
  }));
}
$("#gameSearch").onsubmit = async (e) => {
  e.preventDefault();
  const q = new FormData(e.target).get("q").trim(), note = $("#gameSearchNote");
  note.textContent = "Searching…"; gameHits = []; renderGameHits();
  try {
    const r = await api(`/api/parent/games/search?q=${encodeURIComponent(q)}`);
    gameHits = r.results;
    if (!gameHits.length) note.textContent = "No games found. Try a shorter name.";
    else { gameNote(); if (r.xbox === "unavailable") note.textContent += " Couldn't reach the Xbox catalogue just now, so Game Pass isn't shown."; }
  } catch (err) { note.textContent = err.message; }
  renderGameHits();
};
// Clearing the box (the x, or deleting the words) clears the results too, ready for a new search.
$("#gameSearch").q.oninput = (e) => { if (!e.target.value.trim()) { gameHits = []; renderGameHits(); $("#gameSearchNote").textContent = SEARCH_NOTE; } };
// The rating menu filters what is already showing; no new search needed.
$("#gameMax").onchange = () => { renderGameHits(); gameNote(); };

// PC: like an IT office's view of its computers, in plain words. Every approved game on every PC, how far
// along it is, and the one thing to do when it's stuck. The hub writes the words (installs.py).
// Store apps a parent can open the sign-in of from the PC page, and which account to use there.
const SIGNIN_STORES = { steam: "his Steam account (a Steam Family child account is best)", battlenet: "a Blizzard account", epic: "his own Epic account", minecraft: "his Microsoft account (the one that has Minecraft)" };
const APP_NAME = { steam: "Steam", battlenet: "Battle.net", epic: "Epic Games", minecraft: "Minecraft Launcher", gamingservices: "Xbox Gaming Services", xbox: "Xbox app", curseforge: "CurseForge", chrome: "Chrome" };
let pcTimer = 0;
// The hub itself: which version it runs and whether it keeps itself up to date (deploy/hub-autoupdate.sh).
function hubCard(h) {
  if (!h) return "";
  const when = (t) => t ? new Date(t).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }) : "";
  const v = h.version === "dev" ? "" : ` ${h.version.slice(0, 7)}`;
  let line, tone = "";
  if (!h.self_update) line = `On version${v}. It doesn't update itself yet: run the setup line on the TrueNAS once to turn that on.`;
  else if (h.result === "rolled_back" || h.result === "build_failed" || h.result === "down") {
    tone = "attn";
    line = `${h.failed_title ? `"${esc(h.failed_title)}" didn't go in. ` : ""}${esc(h.message || "")}`;
  } else {
    line = `Updates itself within about 2 minutes of a merge. On${v}${h.title ? `: ${esc(h.title)}` : ""}${h.updated_at ? `, since ${esc(when(h.updated_at))}` : ""}.`;
    if (h.result === "fetch_failed") { tone = "attn"; line += ` ${esc(h.message)}`; }
  }
  const behind = h.behind && !tone ? `<div class="muted">On its way to the hub: ${esc(h.behind.title || h.behind.version.slice(0, 7))}.</div>` : "";
  return `<div class="card hub ${tone}"><h2>The hub</h2><p class="muted status">${line}</p>${behind}</div>`;
}
function gb(n) { return n == null ? "" : n >= 100 ? `${Math.round(n)} GB free` : `${n.toFixed(1)} GB free`; }
// One approved game on one PC: where it stands, and the one thing to do when it's stuck (installs.py writes the words).
function installRow(g, p, who = false) {
  const t = g.plain, pct = t.percent ?? null;
  const btn = t.fix === "buy" ? `<button class="small hot" data-pcbuy="${g.game_id}" data-kid="${p.id}">Buy</button><button class="ghost small" data-pcretry="${g.game_id}" data-kid="${p.id}">Try again</button>`
    : t.fix === "bought" ? `<button class="small" data-bought="${t.purchase_id}">I bought it</button><button class="ghost small" data-pcsteps="${g.game_id}" data-kid="${p.id}">Steps</button>`
    : t.fix === "retry" ? `<button class="small" data-pcretry="${g.game_id}" data-kid="${p.id}">Try again</button>`
    : t.fix === "install" ? `<button class="small" data-pcinstall="${g.game_id}" data-kid="${p.id}">Install</button>`
    : t.fix === "signin" ? `<button class="small" data-pchow="${esc(g.launcher)}" data-kid="${p.id}">How</button><button class="ghost small" data-pcretry="${g.game_id}" data-kid="${p.id}">Try again</button>`
    : t.fix === "remove" || t.can_remove ? `<button class="ghost small" data-pcremove="${g.game_id}" data-kid="${p.id}" data-title="${esc(g.title)}">${t.tone === "ok" ? "Remove" : "Remove from PC"}</button>` : "";
  return `<li class="inst t-${t.tone}">
    ${g.image_url ? `<img src="${esc(g.image_url)}" alt="" loading="lazy" onerror="this.replaceWith(Object.assign(document.createElement('span'), { className: 'noart' }))">` : `<span class="noart" aria-hidden="true"></span>`}
    <div class="what"><b>${esc(g.title)}</b>${who ? ` <span class="muted">on ${esc(p.name)}'s PC</span>` : ""} <span class="pill t-${t.tone}">${esc(t.label)}</span>
      ${pct !== null ? `<div class="bar"><div style="width:${pct}%"></div></div>` : t.tone === "busy" ? `<div class="bar busy"><div></div></div>` : ""}
      <div class="muted">${esc(t.text.slice(0, 1).toUpperCase() + t.text.slice(1))}</div>${t.since ? `<div class="since">${esc(t.since)}</div>` : ""}
      ${g.store_log && t.tone !== "ok" ? `<details class="storelog"><summary>What ${esc(APP_NAME[g.launcher] || "the store")} said</summary><code>${esc(g.store_log)}</code></details>` : ""}</div>
    <div class="do">${btn}</div></li>`;
}
function wireInstalls(root, reload) {
  root.querySelectorAll("[data-pcbuy]").forEach((b) => (b.onclick = () => buy({ kid_id: b.dataset.kid, game_id: +b.dataset.pcbuy }, b).then(reload)));
  root.querySelectorAll("[data-pcsteps]").forEach((b) => (b.onclick = () => buyGuide(b.dataset.kid, +b.dataset.pcsteps)));
  wireBought(root);
  root.querySelectorAll("[data-pcretry]").forEach((b) => (b.onclick = async () => {
    b.disabled = true; b.textContent = "Starting…";
    try { await api(`/api/parent/installs/${b.dataset.kid}/${b.dataset.pcretry}/retry`, { method: "POST" }); } catch (err) { oops(err); }
    reload();
  }));
  root.querySelectorAll("[data-pcinstall]").forEach((b) => (b.onclick = async () => {
    b.disabled = true; b.textContent = "Sending…";
    try { await api(`/api/parent/installs/${b.dataset.kid}/${b.dataset.pcinstall}`, { method: "PUT", body: { install: true } }); } catch (err) { oops(err); }
    reload();
  }));
  root.querySelectorAll("[data-pcremove]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.kid);
    if (!await sheet({ title: `Take ${b.dataset.title} off ${name}'s PC?`, ok: "Remove", kind: "bad",
      text: `It comes off within a few minutes (after his game, if he's playing), and his saved progress stays with the store. It stays approved, so Install puts it back. To stop him playing it, unapprove it in Games too.` })) return;
    b.disabled = true; b.textContent = "Removing…";
    try { await api(`/api/parent/installs/${b.dataset.kid}/${b.dataset.pcremove}/remove`, { method: "POST" }); } catch (err) { oops(err); }
    reload();
  }));
  root.querySelectorAll("[data-pchow]").forEach((b) => (b.onclick = () => {
    const store = APP_NAME[b.dataset.pchow] || "the store", name = kidName(b.dataset.kid);
    const text = b.dataset.pchow === "epic"
      ? `This is the one step that needs someone at ${name}'s PC, once. On ${name}'s screen, the Epic Games app asks for a sign-in: use ${name}'s own Epic account and tick "Remember me". Then press Try again here. Each new Epic game then opens Epic's Install box on his screen, and pressing Install there once starts it. Because he's under 13, set up Epic's parental controls first (epicgames.com, Account, Parental Controls): give consent, set a PIN, cap the store at his rating, and require the PIN for purchases.`
      : b.dataset.pchow === "minecraft"
      ? `This is the one step that needs someone at ${name}'s PC, once. On ${name}'s screen, the Minecraft Launcher asks for a sign-in: use ${name}'s own Microsoft account, the one Minecraft was bought on (a sign-in code may come to his email, and shows on Home here). Then press Try again here. The PC then opens the launcher for each Minecraft edition you approve: pressing Play (Java) or Install (Bedrock) there once downloads it. Because he's under 13, online play is set in the Xbox Family Settings app.`
      : b.dataset.pchow === "battlenet"
      ? `This is the one step that needs someone at ${name}'s PC, once. Sign in to the parent account on the PC, open Battle.net, sign in with a Blizzard account and tick "Keep me logged in". Then come back here and press Try again. Every game after that installs by itself.`
      : `This is the one step that needs someone at ${name}'s PC, once. On ${name}'s screen, Steam asks for a sign-in: use ${name}'s Steam account (a Steam Family child account is best) and tick "Remember me". Then press Try again here. Every game after that installs by itself.`;
    sheet({ title: `Sign in to ${store} once`, text, cancel: "" });
  }));
}

// One line on a PC's card: what it is, how it stands in a few words, and its buttons. title and text arrive escaped.
function pcRow(tone, title, text, btns = "", extra = "") {
  return `<li class="pcrow t-${tone}"><div class="what"><b>${title}</b>${text ? `<div class="muted">${text}</div>` : ""}${extra}</div>${btns ? `<div class="do">${btns}</div>` : ""}</li>`;
}
// A folded section of a PC's card: its name, and how it stands in a word or two, so it only needs opening to change something.
function pcSec(key, open, title, tone, status, body) {
  return `<details class="sec" data-k="${key}" ${open.includes(key) ? "open" : ""}><summary><b>${title}</b><span class="secstat t-${tone}">${status}</span></summary>${body}</details>`;
}
const listWords = (a) => (a.length < 2 ? a.join("") : `${a.slice(0, -1).join(", ")} and ${a[a.length - 1]}`);
// One program the hub keeps on the PC (a store app, Chrome, or GameBoundaries itself). attn: a parent has something to do;
// now: worth showing at the top although it sorts itself out (an update that is waiting).
function appRow(a, k, p, waiting = []) {
  const sys = { kidspc: "GameBoundaries", webfilter: "Web filter" }[a.app], si = (k.signins || {})[a.app];
  const cap = (s) => (s ? s[0].toUpperCase() + s.slice(1) : "");
  let tone = "ok", text = "Ready", btn = "", now = false;
  if (a.app === "kidspc") {
    now = / ready/.test(a.detail);
    tone = a.state === "failed" ? "bad" : "ok";
    text = now ? `An update is ready. It ${esc(a.detail.split("; ")[1] || "installs at the next restart or sign-in")}.` : esc(cap(a.detail));
    if (now && k.online) btn = `<button class="small" data-update="${p.id}">Install now</button>`;
  } else if (sys) {
    tone = a.state === "failed" ? "bad" : "ok";
    text = esc(cap(a.detail)) || (a.state === "installed" ? "Working" : "Setting up");
  } else if (a.state === "failed") {
    tone = "bad"; text = `Didn't install.${a.detail ? ` ${esc(a.detail)}` : ""}`;
    btn = `<button class="small" data-installapp="${esc(a.app)}" data-kid="${p.id}">Retry</button>`;
  } else if (a.state === "installed") {
    // Store apps: signed in or not, and a button that opens the store's sign-in on his screen.
    if (a.app in SIGNIN_STORES) {
      if (si === false) { tone = "needs"; text = `Not signed in${waiting.length ? `, so ${esc(listWords(waiting))} can't install yet` : ""}`; } else if (si === true) text = "Ready, signed in";
      if (k.online) btn = `<button class="${si === false ? "" : "ghost "}small" data-opensignin="${esc(a.app)}" data-kid="${p.id}">${si === false ? "Sign in" : "Open sign-in"}</button>`;
    }
  } else if (a.state === "manual") { tone = "needs"; text = `Has to be installed at the PC.${a.detail ? ` ${esc(a.detail)}` : ""}`; }
  else text = `Installing${a.detail ? `: ${esc(a.detail)}` : "…"}`;
  const title = a.app === "kidspc" && now ? "GameBoundaries update" : esc(sys || APP_NAME[a.app] || a.app);
  return { app: a.app, sys: !!sys, tone, now, signedOut: si === false && a.state === "installed" && a.app in SIGNIN_STORES, attn: tone !== "ok", html: pcRow(tone, title, text, btn) };
}

// Troubleshooting access (fix.py on the hub, Troubleshooter.cs on the PC): the switch, the key that also works when nobody
// is home, and everything that was run.
const FIX_WHO = { admin: "As administrator", kid: "In his account", screen: "Picture of his screen" };
const FIX_STATE = { pending: "Waiting for the PC", running: "Running now", done: "Done", failed: "Didn't work", cancelled: "Cancelled" };
function fixSwitch(p, f) {
  return pcRow(f.on ? "needs" : "ok", "Troubleshooting access", f.on ? `On since ${esc(when(f.since))}, turned on by ${esc(f.by)}` : "Off. Nobody can run commands on this PC",
    switchBtn(f.on, "Troubleshooting access", `data-fix="${p.id}" data-on="${f.on ? 1 : 0}"`));
}
function fixBody(p, f, key) {
  const jobs = (f.jobs || []).map((j) => pcRow(j.state === "failed" ? "bad" : "ok", esc(j.why), `${FIX_WHO[j.who] || ""} · ${esc(j.by)} · ${esc(localTime(j.created_at))} · ${FIX_STATE[j.state] || ""}`, "",
    j.script || j.output || j.has_picture ? `<details class="storelog" data-k="fixjob-${j.id}"><summary>What it did</summary>${j.script ? `<code>${esc(j.script)}</code>` : ""}${j.output ? `<code>${esc(j.output.slice(0, 4000))}</code>` : ""}${j.has_picture ? `<a href="/api/parent/fix/jobs/${j.id}/picture" target="_blank" rel="noopener">Open the picture</a>` : ""}</details>` : "")).join("");
  const keyRow = pcRow("ok", "Troubleshooting key", key.exists ? `Made ${esc(when(key.at))} by ${esc(key.by)}. ${key.used_at ? `Last used ${esc(when(key.used_at))}` : "Not used yet"}` : "None. Needed only for fixing things when nobody is home. One key covers every PC that has access on",
    key.exists ? `<button class="ghost small" data-fixkey="new">Replace</button><button class="ghost small" data-fixkey="delete">Delete</button>` : `<button class="ghost small" data-fixkey="new">Make a key</button>`);
  return `<p class="hint">For Claude, or whoever you ask, to fix this PC without sitting at it: run commands with full rights and look at the screen. Everything run is listed here.</p>
    <ul class="list">${fixSwitch(p, f)}${keyRow}</ul>${jobs ? `<h3>What was run</h3><ul class="list">${jobs}</ul>` : ""}`;
}
function wireFix(root) {
  root.querySelectorAll("[data-fix]").forEach((b) => (b.onclick = async () => {
    const on = b.dataset.on !== "1", name = kidName(b.dataset.fix);
    let password = "";
    if (on) {
      password = await sheet({ title: `Turn on troubleshooting access to ${name}'s PC?`, ok: "Turn on", input: { type: "password", placeholder: "Your dashboard password" },
        text: `Claude can then run commands on ${name}'s PC with full rights and see the screen, until you turn it off. It works from the home network, and from outside only with the troubleshooting key.` });
      if (password == null) return;
    }
    try { await api(`/api/parent/kids/${b.dataset.fix}/fix`, { method: "PUT", body: { on, password } }); } catch (err) { return oops(err); }
    loadPcs();
  }));
  root.querySelectorAll("[data-fixkey]").forEach((b) => (b.onclick = async () => {
    if (b.dataset.fixkey === "delete") {
      if (!await sheet({ title: "Delete the troubleshooting key?", text: "It stops working at once. Fixing from the home network still works.", ok: "Delete", kind: "bad" })) return;
      try { await api("/api/parent/fix-key", { method: "DELETE" }); } catch (err) { return oops(err); }
      return loadPcs();
    }
    const password = await sheet({ title: "Make a troubleshooting key?", ok: "Make it", input: { type: "password", placeholder: "Your dashboard password" },
      text: "Whoever has the key can control every PC that has troubleshooting access on, from anywhere. Any earlier key stops working." });
    if (password == null) return;
    let k;
    try { k = await api("/api/parent/fix-key", { method: "POST", body: { password } }); } catch (err) { return oops(err); }
    const copy = await sheet({ title: "Your troubleshooting key", cancel: "Close", ok: "Copy the key", input: { value: k.key },
      text: "This is the only time it's shown. Save it in your Claude project's settings, not in a chat message." });
    if (copy != null) await copyText(k.key);
    loadPcs();
  }));
}

// PC: one kid's devices and their software, the games installing, and the parents' remote controls.
// Like an IT office's view of its computers, in plain words.
async function loadPcs() {
  clearTimeout(pcTimer);
  if (panel("family").hidden) return;
  const kid = route.kid;
  let d, o, devs;
  let hw = {}, fx = {}, fixKey = { exists: false };
  try {
    [d, o, devs] = await Promise.all([api("/api/parent/installs"), api("/api/parent/overview"), api("/api/parent/devices")]);
    d.pcs = d.pcs.filter((p) => p.id === kid);
    const got = await Promise.all(d.pcs.map((p) => api(`/api/parent/kids/${p.id}/hwtest?samples=false`).catch(() => null)));
    d.pcs.forEach((p, i) => (hw[p.id] = got[i]));
    const fixes = await Promise.all(d.pcs.map((p) => api(`/api/parent/kids/${p.id}/fix`)));
    d.pcs.forEach((p, i) => (fx[p.id] = fixes[i]));
    fixKey = await api("/api/parent/fix-key");
  }
  catch (err) { if (err.message !== "login") $("#pcs").innerHTML = `<p class="muted">${esc(err.message)}</p>`; return; }
  if (panel("family").hidden || kid !== route.kid) return;   // moved on while this was on its way
  const open = [...document.querySelectorAll("#pcs details[open]")].map((x) => x.dataset.k);
  $("#pcs").innerHTML = d.pcs.map((p) => {
    const k = o.kids.find((x) => x.id === p.id) || { apps: [] }, dv = (devs[p.id] || {}).devices || [];
    const seen = p.online ? "On now" : p.seen_at ? `Off. Last on ${new Date(p.seen_at).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" })}` : "No device set up yet";
    // Games that only wait for a store's sign-in are named on that store's line, once, instead of one long row each.
    const signedOut = (k.apps || []).filter((a) => a.state === "installed" && (k.signins || {})[a.app] === false).map((a) => a.app);
    const folded = p.games.filter((g) => g.plain.fix === "signin" && signedOut.includes(g.launcher));
    const rows = (k.apps || []).map((a) => appRow(a, k, p, folded.filter((g) => g.launcher === a.app).map((g) => g.title)));
    const sysRows = rows.filter((r) => r.sys), storeRows = rows.filter((r) => !r.sys);
    const hasPc = sysRows.some((r) => r.app === "kidspc");
    // Lockdown: which programs may start, and the Steam store (lockdown.py on the hub, AppControl/SteamLock on the PC).
    const L = k.lockdown || { app_control: true, steam_store: false, steam_community: true, allowed: [] };
    const lockApps = pcRow(L.app_control ? "ok" : "bad", "Only installed programs can run", L.app_control ? "Anything else is stopped" : "Off: anything can run",
      switchBtn(L.app_control, "Only installed programs can run", `data-lockapps="${p.id}" data-on="${L.app_control ? 1 : 0}"`));
    const giftUntil = L.steam_store_until ? new Date(L.steam_store_until).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }) : "";
    const lockStore = pcRow("ok", "Steam store", L.steam_store ? "Open" : giftUntil ? `Open until ${giftUntil}, for a gift` : "Closed",
      switchBtn(L.steam_store || !!giftUntil, "Steam store", `data-lockstore="${p.id}" data-open="${L.steam_store || giftUntil ? 1 : 0}"`));
    const lockCommunity = pcRow("ok", "Steam friends and community", L.steam_community ? "Open" : "Closed",
      switchBtn(L.steam_community, "Steam friends and community", `data-lockcommunity="${p.id}" data-open="${L.steam_community ? 1 : 0}"`));
    const allowed = (L.allowed || []).map((a) => pcRow("ok", esc(a.split("\\").pop()), `Allowed by you: ${esc(a)}`,
      `<button class="ghost small" data-unallow="${esc(a)}" data-kid="${p.id}">Remove</button>`)).join("");
    const pc = (k.apps || []).find((a) => a.app === "kidspc"), B = o.builds || {}, b = B.building;
    let newer = "";
    if (pc && b) newer = `${b.waiting_minutes >= 15 ? "A newer build should have arrived by now" : "A newer build is being made"}${b.title ? `: ${esc(b.title)}` : ""}.`;
    else if (pc && k.online && B.published && !pc.detail.includes(B.published.slice(0, 8))) newer = `A newer build${B.published_title ? ` (${esc(B.published_title)})` : ""} is on its way.`;
    const updates = pcRow("ok", "Install updates right away", k.auto_update ? "They sign the PC out for a minute" : "Off: they wait for the next restart",
      switchBtn(k.auto_update, "Install updates right away", `data-autoupdate="${p.id}" data-on="${k.auto_update ? 1 : 0}"`));
    const done = p.games.filter((g) => g.plain.tone === "ok"), moving = p.games.filter((g) => g.plain.tone === "busy"),
      stuck = p.games.filter((g) => ["needs", "bad"].includes(g.plain.tone) && !folded.includes(g)),
      later = p.games.filter((g) => !["ok", "busy", "needs", "bad"].includes(g.plain.tone));   // approved, and fine to leave off the PC
    const devices = dv.map((x) => pcRow("ok", esc(x.name || x.computer),
        `${x.name ? `${esc(x.computer)} · ` : ""}${x.last_seen ? `last on ${esc(ago(x.last_seen))}` : `set up ${esc(ago(x.set_up_at))}`}`,
        `<button class="ghost small" data-namedev="${esc(x.computer)}" data-kid="${p.id}" data-name="${esc(x.name)}">${x.name ? "Rename" : "Name it"}</button>`)).join("")
      || (p.seen_at ? `<li class="muted">${esc(p.name)}'s PC will show here, with its name, next time it checks in.</li>` : "");
    // Right now: what needs a parent first, then what is moving by itself. Everything else is folded into the sections below.
    const first = [...stuck.map((g) => installRow(g, p)), ...rows.filter((r) => r.attn).map((r) => r.html), L.app_control || !hasPc ? "" : lockApps,
      fx[p.id].on ? fixSwitch(p, fx[p.id]) : "",
      ...rows.filter((r) => r.now && !r.attn).map((r) => r.html), ...moving.map((g) => installRow(g, p))].filter(Boolean);
    const needs = stuck.length + rows.filter((r) => r.attn).length + (L.app_control || !hasPc ? 0 : 1);
    const controls = hasPc && k.online ? `<h3>Controls</h3><ul class="list">
        ${pcRow("ok", "Power", "Shows a 1-minute warning first", `<button class="ghost small" data-cmd="restart" data-kid="${p.id}">Restart</button><button class="ghost small" data-cmd="shutdown" data-kid="${p.id}">Shut down</button>`)}
        ${pcRow("ok", "Windows desktop", "For signing in to the Microsoft Store or Xbox app", `<button class="ghost small" data-desktop="${p.id}" data-arg="30">30 min</button><button class="ghost small" data-desktop="${p.id}" data-arg="off">End</button>`)}
        ${k.warcraft ? pcRow("ok", "World of Warcraft add-ons", "Opens CurseForge on his screen", `<button class="ghost small" data-curseforge="${p.id}" data-arg="30">30 min</button><button class="ghost small" data-curseforge="${p.id}" data-arg="off">End</button>`) : ""}
      </ul>` : "";
    const worst = (list) => list.some((r) => r.tone === "bad") ? "bad" : list.some((r) => r.attn) ? "needs" : "ok";
    const count = (list) => { const n = list.filter((r) => r.attn).length; return n ? `${n} need${n === 1 ? "s" : ""} you` : ""; };
    const soft = sysRows.find((r) => r.app === "kidspc") || {};
    const hwt = hasPc ? hwCard(p, k, hw[p.id]) : null;
    const secs = [
      pcSec(`games-${p.id}`, open, "Games", "ok", `${done.length} installed`, `<ul class="list">${[...done, ...later].map((g) => installRow(g, p)).join("")
        || `<li class="muted">None yet. Approve one in Games and it installs by itself.</li>`}</ul>`),
      storeRows.length ? pcSec(`apps-${p.id}`, open, "Store apps and sign-ins", worst(storeRows), count(storeRows) || "All ready",
        `<ul class="list">${storeRows.map((r) => r.html).join("")}</ul>${p.steam ? `<p class="hint steamline t-${p.steam.tone}">${esc(p.steam.text)}</p>` : ""}`) : "",
      sysRows.length ? pcSec(`soft-${p.id}`, open, "GameBoundaries software", soft.tone === "bad" ? "bad" : "ok", soft.tone === "bad" ? "Update failed" : soft.now ? "Update ready" : newer ? "Update on its way" : "Up to date",
        `<p class="hint">Nothing to set up here: the hub installs these by itself and keeps them working.</p>
         <ul class="list">${sysRows.map((r) => r.html).join("")}${hasPc ? updates : ""}</ul>${newer ? `<p class="hint">${newer}</p>` : ""}`) : "",
      hasPc ? pcSec(`lock-${p.id}`, open, "Lockdown", L.app_control ? "ok" : "bad", L.app_control ? (L.steam_store || giftUntil ? "On, Steam store open" : "On") : "Anything can run",
        `<ul class="list">${lockApps}${lockStore}${lockCommunity}${allowed}</ul>`) : "",
      hasPc ? pcSec(`fix-${p.id}`, open, "Troubleshooting access", fx[p.id].on ? "needs" : "ok", fx[p.id].on ? "On" : "Off", fixBody(p, fx[p.id], fixKey)) : "",
      hwt ? pcSec(`hw-${p.id}`, open, "Hardware test", hwt.tone, hwt.status, hwt.body) : "",
      pcSec(`dev-${p.id}`, dv.length || p.seen_at ? open : [`dev-${p.id}`], dv.length > 1 ? "Devices" : "Device", "ok", dv.length === 1 ? esc(dv[0].name || dv[0].computer) : dv.length ? `${dv.length}` : "None yet",
        `${devices ? `<ul class="list">${devices}</ul>` : ""}<div class="actions"><button class="ghost small" data-setup="${p.id}">+ Add a device</button></div>`),
    ].join("");
    return `<div class="card pc ${p.online ? "online" : ""}">
      <div class="pchead"><div><h2>${esc(p.name)}'s PC</h2><div class="status"><span class="dot ${p.online ? "on" : ""}"></span>${esc(seen)}${p.disk_free_gb != null ? ` · ${gb(p.disk_free_gb)}` : ""}</div></div>
        ${needs ? `<span class="pill t-needs">${needs} need${needs === 1 ? "s" : ""} you</span>` : hasPc ? `<span class="pill t-ok">All good</span>` : ""}</div>
      ${first.length ? `<h3>${needs ? "Needs you" : "Happening now"}</h3><ul class="list">${first.join("")}</ul>` : ""}
      ${controls}
      <div class="secs">${secs}</div>
    </div>`;
  }).join("");
  const root = $("#pcs");
  wireInstalls(root, loadPcs);
  wireFix(root);
  root.querySelectorAll("[data-cmd]").forEach((b) => (b.onclick = async () => {
    const verb = b.dataset.cmd === "restart" ? "Restart" : "Shut down";
    if (!await sheet({ title: `${verb} ${kidName(b.dataset.kid)}'s PC?`, text: "A 1-minute warning shows on the screen first. The kids also have their own Power button for this.", ok: verb, kind: "bad" })) return;
    await api(`/api/parent/kids/${b.dataset.kid}/commands`, { method: "POST", body: { kind: b.dataset.cmd } }); b.textContent = "Sent";
  }));
  root.querySelectorAll("[data-update]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.update);
    if (!await sheet({ title: `Install the update on ${name}'s PC now?`, text: "The PC signs out for about a minute, even in the middle of a game, and restarts.", ok: "Install now", kind: "bad" })) return;
    await api(`/api/parent/kids/${b.dataset.update}/commands`, { method: "POST", body: { kind: "install_app", arg: "kidspc" } }); b.textContent = "Sent";
  }));
  root.querySelectorAll("[data-autoupdate]").forEach((b) => (b.onclick = async () => {
    const on = b.dataset.on !== "1", name = kidName(b.dataset.autoupdate);
    const text = on ? "A new build goes in once no game or call has been open for five minutes, and the PC signs out for about a minute."
      : "A new build waits for the next restart or sign-in, so it never interrupts.";
    if (!await sheet({ title: on ? `Install updates on ${name}'s PC right away?` : `Wait for a restart on ${name}'s PC?`, text, ok: on ? "Right away" : "At the next restart" })) return;
    await api(`/api/parent/kids/${b.dataset.autoupdate}/auto-update`, { method: "PUT", body: { on } }); loadPcs();
  }));
  root.querySelectorAll("[data-lockapps]").forEach((b) => (b.onclick = async () => {
    const on = b.dataset.on !== "1", name = kidName(b.dataset.lockapps);
    const text = on ? `Only programs installed by an administrator (Program Files, Windows, the game stores' folders) can start on ${name}'s account. Anything else is stopped and shows in Activity with an Allow button. Fully in force after the PC's next restart.`
      : `Any program ${name} gets onto the PC could run, including ones that get round the other controls. Only for trying something out. Fully off after the PC's next restart.`;
    if (!await sheet({ title: on ? `Only installed programs on ${name}'s PC?` : `Let any program run on ${name}'s PC?`, text, ok: on ? "Turn on" : "Let anything run", kind: on ? "" : "bad" })) return;
    await api(`/api/parent/kids/${b.dataset.lockapps}/lockdown`, { method: "PUT", body: { app_control: on } }); loadPcs();
  }));
  root.querySelectorAll("[data-lockstore]").forEach((b) => (b.onclick = async () => {
    const open = b.dataset.open !== "1", name = kidName(b.dataset.lockstore);
    const text = open ? `The Steam store loads on ${name}'s PC again (in Steam and its in-game overlay). Games he isn't approved for still won't start.`
      : `The Steam store won't load on ${name}'s PC. His library, downloads and approved games keep working. You buy games from the dashboard.`;
    if (!await sheet({ title: open ? `Open the Steam store on ${name}'s PC?` : `Close the Steam store on ${name}'s PC?`, text, ok: open ? "Open it" : "Close it" })) return;
    await api(`/api/parent/kids/${b.dataset.lockstore}/lockdown`, { method: "PUT", body: { steam_store: open } }); loadPcs();
  }));
  root.querySelectorAll("[data-lockcommunity]").forEach((b) => (b.onclick = async () => {
    const open = b.dataset.open !== "1", name = kidName(b.dataset.lockcommunity);
    const text = open ? `${name} can add Steam friends. Steam's public profiles, groups and forums load too, and people ${name} doesn't know can send friend requests.`
      : `${name} can't add new Steam friends, and Steam's public profiles, groups and forums won't load. Friends already added stay.`;
    if (!await sheet({ title: open ? `Open Steam's community pages on ${name}'s PC?` : `Close Steam's community pages on ${name}'s PC?`, text, ok: open ? "Open them" : "Close them" })) return;
    await api(`/api/parent/kids/${b.dataset.lockcommunity}/lockdown`, { method: "PUT", body: { steam_community: open } }); loadPcs();
  }));
  root.querySelectorAll("[data-unallow]").forEach((b) => (b.onclick = async () => {
    await api(`/api/parent/kids/${b.dataset.kid}/allowed-apps?path=${encodeURIComponent(b.dataset.unallow)}`, { method: "DELETE" }); loadPcs();
  }));
  root.querySelectorAll("[data-desktop]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.desktop), on = b.dataset.arg !== "off";
    const text = on
      ? `${name} is signed out now. When he signs back in he gets the ordinary Windows desktop for 30 minutes instead of his kid screen, so you can sign in to the Microsoft Store, the Xbox app and the Minecraft Launcher with the account that owns his games. Then he's signed out again and the kid screen comes back. Stay with him while it's on: the time limits don't show on the desktop.`
      : `${name} is signed out now, and his kid screen comes back when he signs in.`;
    if (!await sheet({ title: on ? `Windows desktop on ${name}'s PC?` : `End the Windows desktop on ${name}'s PC?`, text, ok: on ? "Sign out and switch" : "End it" })) return;
    await api(`/api/parent/kids/${b.dataset.desktop}/commands`, { method: "POST", body: { kind: "desktop", arg: b.dataset.arg } });
  }));
  root.querySelectorAll("[data-curseforge]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.curseforge), on = b.dataset.arg !== "off";
    const text = on
      ? `CurseForge opens on ${name}'s screen for 30 minutes, so you can add, update or remove add-ons at his PC. The first time, it's installed first and opens by itself a few minutes later (if nothing opens, restart the PC once and try again). If it doesn't list his game, add the game's folder by hand in its World of Warcraft settings (WoW Forever is C:\\Program Files (x86)\\World of Warcraft\\_forever_). If the game is running, type /reload in it afterwards. When the time is up CurseForge closes and the add-ons stay. ${name} can't open it himself.`
      : `CurseForge closes on ${name}'s PC. The add-ons stay in the game.`;
    if (!await sheet({ title: on ? `Open CurseForge on ${name}'s PC?` : `Close CurseForge on ${name}'s PC?`, text, ok: on ? "Open it" : "Close it" })) return;
    try { await api(`/api/parent/kids/${b.dataset.curseforge}/commands`, { method: "POST", body: { kind: "curseforge", arg: b.dataset.arg } }); b.textContent = "Sent"; } catch (err) { oops(err); }
  }));
  root.querySelectorAll("[data-opensignin]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.kid), store = APP_NAME[b.dataset.opensignin];
    b.disabled = true;
    try {
      await api(`/api/parent/kids/${b.dataset.kid}/commands`, { method: "POST", body: { kind: "open_signin", arg: b.dataset.opensignin } });
      b.textContent = "Opening…";
      sheet({ title: `${store} sign-in on ${name}'s PC`, cancel: "",
        text: `${store} opens on ${name}'s screen within a few seconds and stays there for 15 minutes. Sign in with ${SIGNIN_STORES[b.dataset.opensignin]} and tick "Remember me" (or "Keep me logged in"). If it asks for a code, it's in that account's email. This page says "signed in" once it's done.` });
    } catch (err) { oops(err); b.disabled = false; }
  }));
  root.querySelectorAll("[data-installapp]").forEach((b) => (b.onclick = async () => {
    await api(`/api/parent/kids/${b.dataset.kid}/commands`, { method: "POST", body: { kind: "install_app", arg: b.dataset.installapp } }); b.textContent = "Retrying…";
  }));
  root.querySelectorAll("[data-namedev]").forEach((b) => (b.onclick = async () => {
    const name = await sheet({ title: `Name this device`, text: `Windows calls it ${b.dataset.namedev}. A name like "${kidName(b.dataset.kid)}'s laptop" is easier to spot.`,
      input: { value: b.dataset.name, placeholder: `${kidName(b.dataset.kid)}'s PC` }, ok: "Save" });
    if (name == null) return;
    try { await api(`/api/parent/devices/${b.dataset.kid}/name`, { method: "PUT", body: { computer: b.dataset.namedev, name: String(name) } }); } catch (err) { return oops(err); }
    loadPcs();
  }));
  root.querySelectorAll("[data-setup]").forEach((b) => (b.onclick = () => setupDevice(b.dataset.setup).catch(oops)));
  root.querySelectorAll("[data-hwstart]").forEach((b) => (b.onclick = async () => {
    const plan = b.dataset.plan, name = kidName(b.dataset.hwstart);
    const how = { quick: "about 25 minutes", full: "about 2.5 hours", long: "about 6.5 hours" }[plan];
    if (!await sheet({ title: `Test ${name}'s PC hardware (${how})?`,
      text: "It works the CPU, memory and graphics card as hard as they go and checks every answer, while it watches temperatures. The fans get loud and games would stutter, so start it when nobody is using the PC. Updates wait until it's done. You can stop it at any time.",
      ok: "Start the test" })) return;
    try { await api(`/api/parent/kids/${b.dataset.hwstart}/hwtest`, { method: "POST", body: { plan } }); b.textContent = "Starting…"; } catch (err) { oops(err); }
  }));
  root.querySelectorAll("[data-hwstop]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: `Stop the hardware test on ${kidName(b.dataset.hwstop)}'s PC?`, text: "Parts already done keep their results.", ok: "Stop", kind: "bad" })) return;
    await api(`/api/parent/kids/${b.dataset.hwstop}/hwtest`, { method: "DELETE" }); b.textContent = "Stopping…";
  }));
  root.querySelectorAll("details[data-k^='hw-']").forEach((x) => x.addEventListener("toggle", () => { if (x.open) hwGraph(x.dataset.k.slice(3)); }));
  root.querySelectorAll("details[data-k^='hw-'][open]").forEach((x) => hwGraph(x.dataset.k.slice(3)));
  pcTimer = setTimeout(loadPcs, 10000);   // progress moves while the page is open
}

// Hardware test: start it, watch it, read the verdict part by part with the temperatures.
const HW_TONE = { pass: "t-ok", warn: "t-needs", fail: "t-bad", error: "t-needs", running: "t-busy", skipped: "", waiting: "" };
const HW_WORD = { pass: "Pass", warn: "Check", fail: "Fail", error: "Couldn't run", running: "Running", skipped: "Skipped", waiting: "Waiting" };
const deg = (v) => (v == null ? "–" : `${Math.round(v)}°C`);
function hwCard(p, k, hw) {
  const r = hw && hw.report, running = r && r.state === "running";
  const start = k.online && !running ? `<div class="actions even">
      <button class="ghost small" data-hwstart="${p.id}" data-plan="quick">Quick test (25 min)</button>
      <button class="ghost small" data-hwstart="${p.id}" data-plan="full">Full test (2.5 h)</button>
      <button class="ghost small" data-hwstart="${p.id}" data-plan="long">Overnight test (6.5 h)</button></div>` : "";
  if (!r) return { tone: "ok", status: "Never run", body: `<p class="hint">Checks the CPU, memory and graphics card under full load, with temperatures. Never run on this PC yet.</p>${start}` };
  const when = (iso) => iso ? new Date(iso).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }) : "";
  const verdict = running ? `<span class="pill t-busy">Running</span> started ${esc(when(r.started_at))}, done about ${esc(new Date(r.expected_end).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }))}`
    : `<span class="pill ${HW_TONE[r.verdict] || ""}">${esc({ pass: "All passed", warn: "Passed, with things to check", fail: "Failed", incomplete: "Not finished" }[r.verdict] || r.state)}</span> ${esc(r.plan)} test, ${esc(when(r.started_at))}${r.note ? ` · ${esc(r.note)}` : ""}`;
  const n = r.now || {};
  const now = running ? `<div class="muted">Now: ${esc((r.parts.find((x) => x.name === r.current) || {}).title || "starting")} · graphics card ${deg(n.gpu_temp)}, fan ${n.gpu_fan ?? "–"}%, ${n.gpu_power != null ? Math.round(n.gpu_power) + " W" : "–"} · CPU ${deg(n.cpu_temp)}, ${n.cpu_load != null ? Math.round(n.cpu_load) + "% busy" : ""}</div>` : "";
  const parts = (r.parts || []).map((x) => {
    const t = x.temps || {};
    const temps = t.gpu_max != null || t.cpu_max != null ? `<span class="muted"> · graphics card ${deg(t.gpu_max)} max, CPU ${deg(t.cpu_max)} max${t.fan_max != null ? `, fan ${Math.round(t.fan_max)}%` : ""}</span>` : "";
    return `<li><div><span class="pill ${HW_TONE[x.state] || ""}">${HW_WORD[x.state] || esc(x.state)}</span> <b>${esc(x.title)}</b> <span class="muted">${esc(x.minutes)} min</span>${temps}</div>
      ${(x.reasons || []).length ? `<ul class="hwreasons">${x.reasons.map((w) => `<li>${esc(w)}</li>`).join("")}</ul>` : ""}</li>`;
  }).join("");
  const stop = running && k.online ? `<div class="actions even"><button class="ghost small" data-hwstop="${p.id}">Stop the test</button></div>` : "";
  const word = running ? "Running" : { pass: "All passed", warn: "Passed, things to check", fail: "Failed", incomplete: "Not finished" }[r.verdict] || esc(r.state);
  return { tone: running ? "busy" : r.verdict === "fail" ? "bad" : r.verdict === "warn" ? "needs" : "ok", status: word,
    body: `<div class="hwverdict">${verdict}</div>${now}${r.cpu_sensor ? `<div class="muted">CPU temperature sensor: ${esc(r.cpu_sensor)}</div>` : ""}${stop}${start}
      <div class="hwgraph" id="hwgraph-${p.id}"></div><ul class="list">${parts}</ul>` };
}

async function hwGraph(kid) {
  const box = document.getElementById(`hwgraph-${kid}`);
  if (!box) return;
  let r;
  try { r = (await api(`/api/parent/kids/${kid}/hwtest`)).report; } catch { return; }
  const s = (r && r.samples || []).filter((x) => x.gpu_temp != null || x.cpu_temp != null);
  if (s.length < 2) { box.innerHTML = `<p class="muted">The graph shows once there are readings.</p>`; return; }
  const W = 640, H = 160, t0 = Date.parse(s[0].t), t1 = Date.parse(s[s.length - 1].t), lo = 20, hi = 100;
  const x = (iso) => ((Date.parse(iso) - t0) / Math.max(1, t1 - t0)) * W, y = (v) => H - ((v - lo) / (hi - lo)) * H;
  const line = (key) => s.filter((p) => p[key] != null).map((p, i) => `${i ? "L" : "M"}${x(p.t).toFixed(1)},${y(p[key]).toFixed(1)}`).join("");
  const bands = (r.parts || []).filter((p) => p.started_at).map((p, i) => {
    const a = x(p.started_at), b = x(p.ended_at || s[s.length - 1].t);
    return `<rect x="${a}" y="0" width="${Math.max(0, b - a)}" height="${H}" fill="${i % 2 ? "#00000008" : "#00000000"}"><title>${esc(p.title)}</title></rect>`;
  }).join("");
  const grid = [40, 60, 80].map((v) => `<line x1="0" x2="${W}" y1="${y(v)}" y2="${y(v)}" stroke="#0000001a"/><text x="2" y="${y(v) - 2}" font-size="10" fill="#888">${v}°C</text>`).join("");
  box.innerHTML = `<svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" style="width:100%;height:160px">${bands}${grid}
    <path d="${line("gpu_temp")}" fill="none" stroke="#3b6fe0" stroke-width="1.6" vector-effect="non-scaling-stroke"/>
    <path d="${line("cpu_temp")}" fill="none" stroke="#e0703b" stroke-width="1.6" vector-effect="non-scaling-stroke"/></svg>
    <div class="muted"><span style="color:#3b6fe0">■</span> graphics card &nbsp; <span style="color:#e0703b">■</span> CPU &nbsp; shaded bands are the test's parts (hover for names)</div>`;
}

// Add a device: a one-time code, and the one line to paste on the new PC, with the steps spelled out.
async function setupDevice(kid) {
  const name = kidName(kid);
  const c = await api(`/api/parent/kids/${kid}/setup-code`, { method: "POST" });
  const when = new Date(c.expires_at).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  const text = `This is done once per computer, on the new PC itself (a Windows desktop or laptop).\n\n` +
    `1. Sign in to Windows on that PC with its administrator account: the account made when Windows was first set up. This is not your GameBoundaries sign-in.\n` +
    `2. Right-click the Start button and choose Terminal (Admin). Say Yes when Windows asks.\n` +
    `3. Paste the whole line below, starting with "irm", and press Enter.\n\n${c.command}\n\n` +
    `It installs everything, makes ${name}'s Windows account, and restarts into ${name}'s screen, in about 10 minutes. The line works until ${when}.`;
  if (await sheet({ title: `Add a device for ${name}`, text, ok: "Copy the line", cancel: "Close" })) await copyText(c.command);
}
$("#kidForm").onsubmit = async (e) => {
  e.preventDefault();
  const name = new FormData(e.target).get("name").trim();
  let k;
  try { k = await api("/api/parent/kids", { method: "POST", body: { name } }); } catch (err) { return oops(err); }
  e.target.reset();
  await refresh().catch(() => {});
  go(`kid/${k.id}/pc`);
  if (await sheet({ title: `${k.name} is added`, text: `Next, set up ${k.name}'s computer. You can also do it later from this page, under Device.`, ok: "Set up a device now", cancel: "Later" }))
    setupDevice(k.id).catch(oops);
};

const STORE = { steam: "Steam", battlenet: "Battle.net", epic: "Epic Games", minecraft: "Minecraft", gamepass: "PC Game Pass", direct: "Installed by hand" };
// Where an approved game stands on one kid's PC, in a few words (the PC page has the detail and the fix).
const INSTALL_WORDS = { installed: "On the PC", queued: "Installing soon", downloading: "Installing", installing: "Installing",
  needs_signin: "Needs a sign-in", not_owned: "Not bought yet", no_space: "PC is full", failed: "Didn't install", removing: "Being removed" };
function ago(iso) {
  if (!iso) return "";
  const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(iso).setHours(0, 0, 0, 0)) / 864e5);
  return days <= 0 ? "today" : days === 1 ? "yesterday" : days < 7 ? new Date(iso).toLocaleDateString([], { weekday: "long" }) : `${days} days ago`;
}
// No store art (Battle.net, by hand): the game's first letter on a colour picked from its name.
function cover(g, cls = "cover") {
  if (g.image_url) return `<img class="${cls}" src="${esc(g.image_url)}" alt="" loading="lazy" data-l="${esc((g.title || "?")[0])}"
    onerror="this.replaceWith(Object.assign(document.createElement('div'), { className: this.className + ' noart', textContent: this.dataset.l }))">`;
  const hue = [...(g.title || "")].reduce((h, c) => (h * 31 + c.charCodeAt(0)) % 360, 7);
  return `<div class="${cls} noart" style="--h:${hue}">${esc((g.title || "?")[0])}</div>`;
}
const games = { all: [], who: "", filter: "", open: 0 };
async function loadGames() {
  games.all = await api("/api/parent/games");
  renderGames();
  loadBought().catch(() => { $("#boughtCard").hidden = true; });
}
const GAME_STUCK = ["needs_signin", "not_owned", "no_space", "failed"];
// Allow a game for a kid, or stop it, with Undo.
async function setApproved(gid, kid, on) {
  const g = games.all.find((x) => x.id === gid);
  try { await api(`/api/parent/games/${gid}/kids/${kid}`, { method: "PUT", body: { approved: on } }); } catch (err) { return oops(err); }
  toast(on ? `${g.title} is approved for ${kidName(kid)} and installs by itself` : `${kidName(kid)} can't start ${g.title} any more`, () => setApproved(gid, kid, !on));
  await loadGames();
}
function renderGames() {
  const who = [["", "Everyone"], ...state.kids.map((k) => [k.id, k.name])];
  $("#gameWho").innerHTML = who.map(([id, name]) => `<option value="${esc(id)}" ${games.who === id ? "selected" : ""}>${esc(name)}</option>`).join("");
  const f = games.filter.toLowerCase();
  let list = games.all.filter((g) => (!games.who || g.approved_for.includes(games.who)) && (!f || g.title.toLowerCase().includes(f)));
  if (games.who) list = [...list].sort((a, b) => (b.kids[games.who].last_played || "").localeCompare(a.kids[games.who].last_played || "") || a.title.localeCompare(b.title));
  $("#games").innerHTML = list.map((g) => {
    const stuck = state.kids.filter((k) => g.approved_for.includes(k.id) && !(g.kids[k.id] || {}).buying && GAME_STUCK.includes((g.kids[k.id] || {}).install));
    return `<li><button type="button" class="gopen" data-game="${g.id}" aria-label="More about ${esc(g.title)}">${cover(g, "thumb")}<span><b>${esc(g.title)}</b>
        <span class="muted">${g.rating ? `${esc(g.rating)} · ` : ""}${esc(STORE[g.launcher] || g.launcher)}</span>
        ${stuck.map((k) => `<span class="warn">${esc(k.name)}: ${esc(INSTALL_WORDS[g.kids[k.id].install].toLowerCase())}</span>`).join("")}</span></button>
      <span class="allow">${state.kids.map((k) => { const on = g.approved_for.includes(k.id);
        return `<button type="button" class="namepill ${on ? "on" : ""}" aria-pressed="${on}" aria-label="${esc(k.name)} may play ${esc(g.title)}" data-appr="${g.id}" data-kid="${k.id}">${esc(k.name)}</button>`; }).join("")}</span></li>`;
  }).join("") || `<li class="muted">${games.all.length ? "No games match." : "No games yet. Add one, or pick from Ideas."}</li>`;
  document.querySelectorAll("#games [data-appr]").forEach((b) => (b.onclick = () => { b.classList.toggle("on"); setApproved(+b.dataset.appr, b.dataset.kid, b.classList.contains("on")); }));
  document.querySelectorAll("[data-game]").forEach((b) => (b.onclick = () => gameSheet(+b.dataset.game)));
  if ($("#gameSheet").open) gameSheet(games.open);
}
// One game: each kid's line (allowed, on the PC, how much they play it), how it is played together, and Remove.
function gameSheet(gid) {
  const g = games.all.find((x) => x.id === gid), d = $("#gameSheet"), box = $("#gameSheetBody");
  if (!g) return d.open && d.close();
  games.open = gid;
  const kidRow = (k) => {
    const on = g.approved_for.includes(k.id), st = g.kids[k.id] || {};
    const words = !on ? "Not allowed" : [st.buying && st.install !== "installed" ? "Being bought" : INSTALL_WORDS[st.install] || "", st.minutes ? `${fmtMin(st.minutes)} played` : "Not played yet",
      st.last_played ? `last ${ago(st.last_played)}` : ""].filter(Boolean).join(" · ");
    const buyBtn = on && !st.buying && st.install !== "installed" && (st.install === "not_owned" || (st.owned === false && !st.free)) && g.launcher !== "direct" ? `<button class="small" data-gbuy="${g.id}" data-kid="${k.id}">Buy</button>` : "";
    return `<li class="split"><span><b>${esc(k.name)}</b><span class="muted line ${on && GAME_STUCK.includes(st.install) ? "warn" : ""}">${esc(words)}</span></span>
      <span class="do">${buyBtn}${switchBtn(on, `${k.name} may play ${g.title}`, `data-sheetappr="${k.id}" data-on="${on ? 1 : 0}"`)}</span></li>`;
  };
  box.innerHTML = `${cover(g)}<h2>${esc(g.title)}</h2>
    <p class="muted">${g.rating ? `Rated ${esc(g.rating)} · ` : ""}${esc(STORE[g.launcher] || g.launcher)}</p>
    <ul class="list">${state.kids.map(kidRow).join("")}</ul>
    <label>How the kids play it together <select data-together="${g.id}">${TOGETHER.map(([v, w]) => `<option value="${v}" ${(g.together || "") === v ? "selected" : ""}>${w}</option>`).join("")}</select></label>
    <div class="actions rev"><button type="button" data-closegame>Done</button><button type="button" class="ghost no" data-delgame>Remove</button></div>`;
  box.querySelectorAll("[data-sheetappr]").forEach((b) => (b.onclick = () => setApproved(gid, b.dataset.sheetappr, b.dataset.on !== "1")));
  box.querySelectorAll("[data-gbuy]").forEach((b) => (b.onclick = () => { d.close(); buy({ kid_id: b.dataset.kid, game_id: gid }, b).then(loadGames); }));
  box.querySelector("[data-together]").onchange = async (e) => {
    try { await api(`/api/parent/games/${gid}`, { method: "PATCH", body: { together: e.target.value } }); g.together = e.target.value; toast("Saved"); } catch (err) { oops(err); }
  };
  box.querySelector("[data-closegame]").onclick = () => d.close();
  box.querySelector("[data-delgame]").onclick = async () => {
    if (!await sheet({ title: `Remove ${g.title}?`, text: "It leaves the library for every kid, and they can't start it from their home screen any more. It stays installed on their PCs.", ok: "Remove", kind: "bad" })) return;
    try { await api(`/api/parent/games/${gid}`, { method: "DELETE" }); } catch (err) { return oops(err); }
    d.close(); loadGames();
  };
  if (!d.open) d.showModal();
}
$("#gameSheet").onclick = (e) => { if (e.target === e.currentTarget) e.currentTarget.close(); };   // a tap beside it closes it
$("#gameWho").onchange = (e) => { games.who = e.target.value; renderGames(); };
$("#gameFilter").oninput = (e) => { games.filter = e.target.value.trim(); renderGames(); };

const CAP_WORDS = { off: "Don't show ideas", E: "Rated E only", "E10+": "Up to E10+", T: "Up to T", M: "Up to M" };
async function loadIdeas() {
  const d = await api("/api/parent/games/ideas");
  $("#ideaCaps").innerHTML = state.kids.map((k) => `<label>${esc(k.name)} sees
    <select data-cap="${esc(k.id)}">${d.choices.map((c) => `<option value="${c}" ${d.caps[k.id] === c ? "selected" : ""}>${CAP_WORDS[c] || c}</option>`).join("")}</select></label>`).join("");
  document.querySelectorAll("[data-cap]").forEach((s) => (s.onchange = async () => {
    try { await api(`/api/parent/kids/${s.dataset.cap}/ideas`, { method: "PUT", body: { rating: s.value } }); } catch (err) { oops(err); }
  }));
  const shelves = [];
  for (const i of d.ideas) { let sh = shelves.find((x) => x.title === i.shelf); if (!sh) shelves.push(sh = { title: i.shelf, ideas: [] }); sh.ideas.push(i); }
  $("#ideas").innerHTML = shelves.map((sh) => `<h3>${esc(sh.title)}</h3><ul class="ideagrid">${sh.ideas.map((i) => `<li>${cover(i, "icover")}
      <b>${esc(i.title)}</b><div class="meta">${i.esrb ? `<span class="tagline rating">${esc(i.esrb)}</span>` : ""} ${esc(i.store)}</div>
      <div class="who">${state.kids.map((k) => i.approved_for.includes(k.id)
        ? `<span class="namepill on">${esc(k.name)}</span>`
        : `<button type="button" class="namepill" data-idea="${esc(i.ref)}" data-kid="${esc(k.id)}">${esc(k.name)}</button>`).join("")}</div></li>`).join("")}</ul>`).join("");
  document.querySelectorAll("[data-idea]").forEach((b) => (b.onclick = async () => {
    b.disabled = true; b.textContent = "Adding…";
    try { await api("/api/parent/games/from-search", { method: "POST", body: { ref: b.dataset.idea, approved_for: [b.dataset.kid] } }); } catch (err) { b.disabled = false; b.textContent = kidName(b.dataset.kid); return oops(err); }
    toast(`Approved for ${kidName(b.dataset.kid)}. It installs by itself`);
    b.textContent = kidName(b.dataset.kid); b.classList.add("on");
  }));
}
$("#gameForm").onsubmit = async (e) => {
  e.preventDefault();
  const f = new FormData(e.target);
  try {
    await api("/api/parent/games", { method: "POST", body: {
      title: f.get("title"), launcher: f.get("launcher"), launch_ref: f.get("launch_ref"), rating: f.get("rating"), approved_for: f.getAll("kid"),
    } });
  } catch (err) { oops(err); return; }
  e.target.reset(); toast("Added to the library"); go("games");
};
$("#gameForm [name=launcher]").onchange = (e) => {
  const steam = e.target.value === "steam";
  $("#gameForm [name=launch_ref]").closest("label").firstChild.textContent = steam ? "Steam store link or app id " : "Launch reference ";
  $("#gameForm [name=title]").placeholder = steam ? "Leave blank for Steam: filled in from the store" : "";
};

// navigator.clipboard only exists on https pages, and the dashboard is usually opened over plain http on the
// home network, so fall back to the old select-and-copy way.
async function copyText(text) {
  try { if (navigator.clipboard && window.isSecureContext) { await navigator.clipboard.writeText(text); return true; } } catch { /* fall through */ }
  const t = document.createElement("textarea");
  t.value = text; t.readOnly = true; t.style.cssText = "position:fixed;top:0;left:0;opacity:0";
  (document.querySelector("dialog[open]") || document.body).appendChild(t);
  t.select(); t.setSelectionRange(0, text.length);
  let ok = false;
  try { ok = document.execCommand("copy"); } catch { /* not allowed */ }
  t.remove();
  return ok;
}

// Messages and calls: approved friends (standing links), what each has done lately, and invites -----------
const msgState = { tab: "chats", keep: null };
$("#msgTabs").querySelectorAll("button").forEach((b) => (b.onclick = () => { msgState.tab = b.dataset.msgtab; LOADERS.messages(); }));
async function loadInvites() {
  const [inv, fr, keep, calls, chats, rel] = await Promise.all([api("/api/parent/invites"), api("/api/parent/friends"), api("/api/parent/retention").catch(() => null),
    api("/api/parent/calls?days=30").catch(() => []), api("/api/parent/chats"), api("/api/parent/relatives").catch(() => [])]);
  msgState.people = { friends: fr, relatives: rel, parents: chats.parents || [], me: chats.me };

  // Voice calls: who was on, who joined, how long.
  const t = (iso) => new Date(iso).toLocaleString([], { weekday: "short", month: "short", day: "numeric", hour: "numeric", minute: "2-digit" });
  $("#calls").innerHTML = calls.slice(0, 20).map((c) => `<li><div class="split"><span><b>${esc(kidName(c.kid_id))}</b> <span class="muted">${esc(c.room)}</span></span><span class="pill">${fmtMin(c.minutes)}</span></div>
      <div>${c.with.length ? `With ${esc(c.with.join(", "))}` : `<span class="muted">Nobody else joined</span>`}</div><div class="muted">${esc(t(c.started_at))}</div></li>`).join("")
    || `<li class="muted">No calls yet.</li>`;

  // Approved friends
  const past = inv.filter((i) => i.revoked), links = Object.fromEntries(inv.map((i) => [i.code, i.link]));
  const days = keep ? keep.days.invites : 7;
  const last = (f) => [f.last_call ? `last call ${ago(f.last_call)}` : "no calls yet", f.messages ? `${f.messages} message${f.messages > 1 ? "s" : ""}, last ${ago(f.last_message)}` : "no messages yet"].join(" · ");
  // One row per friend, whichever kids they are friends with.
  const people = [...new Set(fr.map((f) => f.person))].map((p) => fr.filter((f) => f.person === p));
  $("#invites").innerHTML = people.map(([f, ...more]) => `<li><div class="split"><span><b>${esc(f.friend_name)}</b> <span class="muted">with ${esc(andList([f, ...more].map((x) => kidName(x.kid_id))))}</span></span>
      <span class="muted">since ${esc(ago([f, ...more].map((x) => x.added).sort()[0]))}</span></div>
    ${[f, ...more].map((x) => `<div class="muted">${more.length ? `${esc(kidName(x.kid_id))}: ` : ""}${esc(last(x))}</div>`).join("")}
    <div class="muted">${f.alerts ? "Gets alerts when a kid calls or writes" : "Alerts are off: they turn them on at the top of their page"}</div>
    <div class="actions"><button class="small" data-copy="${esc(links[f.code] || "")}">Copy link</button>
      ${[f, ...more].map((x) => `<button class="ghost small" data-readconv="${esc(x.conv)}">${more.length ? `Chat with ${esc(kidName(x.kid_id))}` : "Read chat"}</button>`).join("")}
      ${state.kids.length > 1 ? `<button class="ghost small" data-friendkids="${esc(f.code)}">Change kids</button>` : ""}
      <button class="ghost small" data-revoke="${esc(f.code)}" data-name="${esc(f.friend_name)}">Revoke</button></div></li>`).join("")
    || `<li class="muted">No friends yet. Invite one below.</li>`;
  if (past.length) $("#invites").insertAdjacentHTML("beforeend", `<li class="past"><details>
      <summary>Revoked (${past.length})</summary>
      <p class="muted">These links no longer work. ${days ? `They are deleted ${days === 1 ? "a day" : `${days} days`} after you revoke them.` : "They are kept until you clear them."}</p>
      <ul class="list">${past.map((i) => `<li><b>${esc(i.friend_name)}</b> with ${esc(kidName(i.kid_id))} <span class="tagline bad">Revoked</span>
        <div class="muted">${i.revoked_at ? `Revoked ${esc(localTime(i.revoked_at))}` : ""}</div></li>`).join("")}</ul>
      <button class="ghost small" id="clearInvites">Clear revoked links</button></details></li>`);

  const box = panel("messages");
  box.querySelectorAll("#invites [data-copy]").forEach((b) => (b.onclick = async () => { b.textContent = (await copyText(b.dataset.copy)) ? "Copied" : "Couldn't copy: press and hold the link"; }));
  box.querySelectorAll("[data-friendkids]").forEach((b) => (b.onclick = () => friendKids(people.find(([f]) => f.code === b.dataset.friendkids))));
  box.querySelectorAll("[data-readconv]").forEach((b) => (b.onclick = () => go(`messages/${b.dataset.readconv}`)));

  // Family members outside the house: their links and the groups they are in.
  $("#relatives").innerHTML = rel.map((r) => `<li><div class="split"><span><b>${esc(r.name)}</b></span><span class="muted">since ${esc(ago(r.added))}</span></div>
      <div class="muted">${r.groups.length ? `In ${esc(r.groups.join(", "))}` : "Not in a group yet: press New group."}${r.last_message ? ` · last wrote ${esc(ago(r.last_message))}` : ""}</div>
      <div class="actions"><button class="small" data-copy="${esc(r.link)}">Copy link</button>
        <button class="ghost small" data-revoke="${esc(r.code)}" data-name="${esc(r.name)}">Revoke</button></div></li>`).join("")
    || `<li class="muted">No relatives yet. Add one below, then put them in a group.</li>`;
  box.querySelectorAll("#relatives [data-copy]").forEach((b) => (b.onclick = async () => { b.textContent = (await copyText(b.dataset.copy)) ? "Copied" : "Couldn't copy: press and hold the link"; }));
  box.querySelectorAll("#relatives [data-revoke]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: `Revoke ${b.dataset.name}'s link?`, text: "The link stops working straight away and they leave every group. You can still read what they wrote.", ok: "Revoke", kind: "bad" })) return;
    await api(`/api/parent/invites/${b.dataset.revoke}`, { method: "DELETE" }); loadInvites();
  }));
  box.querySelectorAll("#invites [data-revoke]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: `Revoke ${b.dataset.name}'s link?`, text: "The link stops working straight away, they are dropped from a call they are in, and their chat ends. You can still read it.", ok: "Revoke", kind: "bad" })) return;
    await api(`/api/parent/invites/${b.dataset.revoke}`, { method: "DELETE" }); loadInvites();
  }));
  const clr = $("#clearInvites");
  if (clr) clr.onclick = async () => { await api("/api/parent/history/invites", { method: "DELETE" }); loadInvites(); };
}

// Which kids a friend may talk to. The friend's link stays the same.
async function friendKids(rows) {
  const box = $("#addPick"), has = new Set(rows.map((r) => r.kid_id));
  const choices = state.kids.map((k) => ({ who: k.id, label: k.name }));
  box.innerHTML = pickHtml(choices, "checkbox", (x) => has.has(x.who));
  box.hidden = false;
  const ok = await sheet({ title: `${rows[0].friend_name} can talk with`, text: "Their link stays the same and shows the kids you tick.", ok: "Save" });
  box.hidden = true;
  if (!ok) return;
  const kid_ids = [...box.querySelectorAll("input:checked")].map((i) => choices[+i.value].who);
  if (!kid_ids.length) return sheet({ title: "Pick at least one kid", text: `To end it altogether, press Revoke next to ${rows[0].friend_name}.`, cancel: "" });
  try { await api(`/api/parent/invites/${encodeURIComponent(rows[0].code)}/kids`, { method: "PUT", body: { kid_ids } }); } catch (err) { return oops(err); }
  loadInvites(); loadConvs().catch(() => {});
}

// Everything a parent can do with a chat, behind the "..." at its top.
$("#chatMore").onclick = async () => {
  const c = chat.convs.find((x) => x.id === chat.conv);
  if (!c) return;
  if (!msgState.people) await loadInvites();
  const url = `/api/parent/chats/${encodeURIComponent(c.id)}`, after = () => { loadConvs().catch(() => {}); loadInvites().catch(() => {}); };
  const pick = await menu(c.title, chatActions(c));
  try {
    if (pick === "add") return await addToChat(c);
    if (pick === "rename") {
      const name = await sheet({ title: "Name this chat", text: "Everyone in it sees the new name. Leave it empty to go back to the list of names.",
        input: { value: c.named ? c.title : "", placeholder: "Minecraft crew" }, ok: "Save" });
      if (name === null) return;
      await api(`${url}/name`, { method: "PUT", body: { name } }); after();
    } else if (pick === "end") {
      if (!await sheet({ title: `End ${c.title}?`, text: "Nobody can write in it any more and it leaves the kids' PCs and their friends' pages. You can still read it here.", ok: "End group", kind: "bad" })) return;
      await api(`/api/parent/groups/${encodeURIComponent(c.id)}`, { method: "DELETE" }); after();
    } else if (pick.startsWith("out|")) {
      const [, kind, who] = pick.split("|");
      if (!await sheet({ title: "Take them out of this chat?", text: "They stop seeing it straight away. Their own chats aren't touched.", ok: "Take out", kind: "bad" })) return;
      await api(`${url}/members/${kind}/${encodeURIComponent(who)}`, { method: "DELETE" }); after();
    }
  } catch (err) { oops(err); }
};
function chatActions(c) {
  const group = (c.kind === "friend" || c.kind === "group") && c.active;
  return [group && { id: "add", label: "Add someone" }, (group || c.kind === "kids") && { id: "rename", label: "Rename" },
    ...(c.members || []).map((m) => ({ id: `out|${m.kind}|${m.who}`, label: `Take ${m.name} out`, kind: "no" })),
    c.started && c.active && { id: "end", label: "End this group", kind: "no" }].filter(Boolean);
}

// Everyone a parent may put in a group: the kids, the parents, family members with a link, approved friends.
function groupChoices(skip = new Set()) {
  const P = msgState.people || { friends: [], relatives: [], parents: [], me: "" };
  return [
    ...state.kids.map((k) => ({ kind: "kid", who: k.id, label: k.name, head: "Kids" })),
    ...P.parents.map((n) => ({ kind: "parent", who: n, label: n === P.me ? `${n} (you)` : n, head: "Parents" })),
    ...P.relatives.map((r) => ({ kind: "relative", who: r.code, label: r.name, head: "Relatives" })),
    ...P.friends.filter((f, i) => P.friends.findIndex((x) => x.person === f.person) === i).map((f) => {   // once each, however many kids they know
      const all = P.friends.filter((x) => x.person === f.person);
      return { kind: "friend", who: f.code, codes: all.map((x) => x.code), label: `${f.friend_name} (${andList(all.map((x) => kidName(x.kid_id)))}'s friend)`, head: "Approved friends" };
    }),
  ].filter((x) => !(x.codes || [x.who]).some((w) => skip.has(`${x.kind}|${w}`)));
}
function pickHtml(choices, type, checked = () => false) {
  let head = "";
  return choices.map((x, i) => (x.head !== head ? `<div class="pickhead">${esc((head = x.head))}</div>` : "") +
    `<label class="pick"><input type="${type}" name="addwho" value="${i}" ${checked(x, i) ? "checked" : ""}><span>${esc(x.label)}</span></label>`).join("");
}

// A new group: a name and who is in it.
$("#newGroup").onclick = async () => {
  if (!msgState.people) await loadInvites();
  const choices = groupChoices(), box = $("#addPick");
  box.innerHTML = pickHtml(choices, "checkbox", (x) => x.kind === "kid");
  box.hidden = false;
  const name = await sheet({ title: "New group chat", text: "Pick at least one kid and anyone else. Friends and relatives need their own link first (under People). You can write in it if you put yourself in.",
    input: { placeholder: "Group name (optional), e.g. Minecraft crew" }, ok: "Start group" });
  box.hidden = true;
  if (name === null) return;
  const members = [...box.querySelectorAll("input:checked")].map((i) => choices[+i.value]).map(({ kind, who }) => ({ kind, who }));
  try { await api("/api/parent/groups", { method: "POST", body: { name, members } }); } catch (err) { return oops(err); }
  loadInvites(); loadConvs().catch(() => {});
};

// Add someone to a group, or to a friend's chat (which makes it a group).
async function addToChat(c) {
  if (!c) return;
  const own = (msgState.people.friends || []).find((f) => f.conv === c.id);
  const skip = new Set([...(c.members || []).map((m) => `${m.kind}|${m.who}`), ...(c.started ? [] : (c.kid_ids || []).map((k) => `kid|${k}`)), own ? `friend|${own.code}` : ""]);
  const choices = groupChoices(skip);
  if (!choices.length) return sheet({ title: "Nobody else to add", text: "Everyone at home, every relative and every friend is already in this chat. Invite a friend or add a relative first, under People.", cancel: "" });
  const box = $("#addPick");
  box.innerHTML = pickHtml(choices, "radio", (x, i) => !i);
  box.hidden = false;
  const ok = await sheet({ title: `Add someone to ${c.title}`, text: "They see what is said from now on, not what was said before. You can take them out again.", ok: "Add" });
  box.hidden = true;
  if (!ok) return;
  const x = choices[+box.querySelector("input:checked").value];
  try { await api(`/api/parent/chats/${encodeURIComponent(c.id)}/members`, { method: "POST", body: { kind: x.kind, who: x.who } }); } catch (err) { return oops(err); }
  loadInvites(); loadConvs().catch(() => {});
}
$("#relativeForm").onsubmit = async (e) => {
  e.preventDefault();
  const name = new FormData(e.target).get("name").trim();
  let made;
  try { made = await api("/api/parent/relatives", { method: "POST", body: { name } }); } catch (err) { return oops(err); }
  e.target.reset(); loadInvites();
  sheet({ title: `${name}'s link is ready`, text: "Copy it from the list and send it to them. Then put them in a group (New group, or Add someone at the top of a group).", cancel: "" });
  return made;
};
$("#inviteForm").onsubmit = async (e) => {
  e.preventDefault();
  const f = new FormData(e.target), names = [...new Set(f.get("friend_name").split(/[,\n]/).map((n) => n.trim()).filter(Boolean))].slice(0, 10);
  const kid_ids = state.kids.length > 1 ? f.getAll("kid_ids") : [state.kids[0].id], made = [];
  if (!kid_ids.length) return sheet({ title: "Pick at least one kid", text: "Tick who this friend can talk with.", cancel: "" });
  try {
    for (const n of names) {
      // The same name again is nearly always the same kid: keep the link they already have.
      const old = ((msgState.people || {}).friends || []).filter((x) => x.friend_name.trim().toLowerCase() === n.toLowerCase());
      if (old.length && await sheet({ title: `${old[0].friend_name} already has a link`, text: `Is this the same ${old[0].friend_name} who talks with ${andList(old.map((x) => kidName(x.kid_id)))}? Then the link they have will work for ${andList(kid_ids.map(kidName))} too.`, ok: "Same friend", cancel: "Someone else" })) {
        await api(`/api/parent/invites/${encodeURIComponent(old[0].code)}/kids`, { method: "PUT", body: { kid_ids: [...new Set([...old.map((x) => x.kid_id), ...kid_ids])] } });
        continue;
      }
      made.push(await api("/api/parent/invites", { method: "POST", body: { kid_ids, friend_name: n } }));
    }
  } catch (err) { oops(err); }
  e.target.reset(); loadInvites();
  if (made.length) sheet({ title: made.length > 1 ? `${made.length} links made` : `${names[0]}'s link is ready`,
    text: `Press Copy link and send it to ${made.length > 1 ? "each friend's" : "the friend's"} parent. On the page, turn on alerts, so the friend hears when ${andList(kid_ids.map(kidName))} calls.`, cancel: "" });
};

// History and clean-up (Settings) ---------------------------------------------
const keepLabel = (d) => (d === 0 ? "Forever" : d === 1 ? "1 day" : d === 365 ? "1 year" : `${d} days`);
async function loadRetention() {
  const r = await api("/api/parent/retention");
  $("#retention").innerHTML = r.kinds.map((k) => `<li class="split keep"><span>${esc(k.label)}</span><span class="inrow">
      <select data-keep="${k.kind}" aria-label="Keep ${esc(k.label)} for">${r.choices.map((d) => `<option value="${d}" ${d === k.days ? "selected" : ""}>${keepLabel(d)}</option>`).join("")}</select>
      <button class="ghost small" data-clearkind="${k.kind}" data-label="${esc(k.label)}">Clear</button></span></li>`).join("");
  document.querySelectorAll("[data-keep]").forEach((s) => (s.onchange = async () => {
    try { await api("/api/parent/retention", { method: "PUT", body: { days: { [s.dataset.keep]: +s.value } } }); } catch (err) { oops(err); }
    loadRetention();
  }));
  document.querySelectorAll("[data-clearkind]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: `Clear ${b.dataset.label.toLowerCase()}?`, text: "This deletes all of it now, for both kids. It can't be undone.", ok: "Clear", kind: "bad" })) return;
    try { const r = await api(`/api/parent/history/${b.dataset.clearkind}`, { method: "DELETE" }); b.textContent = `Cleared ${r.deleted}`; b.disabled = true; } catch (err) { oops(err); }
  }));
}
$("#startFresh").onclick = async () => {
  if (!await sheet({ title: "Start fresh?", text: "Every chat and all history is deleted for every kid. The dashboard can't undo it.", ok: "Start fresh", kind: "bad" })) return;
  try { await api("/api/parent/start-fresh", { method: "POST" }); toast("All clean. A backup was saved on the hub."); } catch (err) { oops(err); }
};
// The iPhone app calls this after a tapped alert has changed the address.
function goHash() { show(); }
refresh().then(show).catch(() => {});
setInterval(() => { if (!$("#app").hidden && !document.hidden && ["home", "kid"].includes(route.page)) refresh().catch(() => {}); }, 10000);
setInterval(() => { if (!$("#app").hidden && !document.hidden && route.page === "home") loadLatest().catch(() => {}); }, 60000);
// Home on the screen: a new ask from a kid, a newly stuck install or a held picture shows up by itself,
// without wiping a game a parent is choosing (the page only redraws when one of those changes).
setInterval(async () => {
  if ($("#app").hidden || panel("home").hidden || document.hidden) return;
  try {
    const [reqs, o] = await Promise.all([api("/api/parent/requests"), api("/api/parent/overview")]);
    const sig = reqs.map((r) => r.id).join(",") + "|" + o.kids.map((k) => (k.installs || {}).needs || 0).join(",") + "|" + (o.held_pictures || 0);
    if (state.shownSig && sig !== state.shownSig) { loadRequests().catch(() => {}); refresh().catch(() => {}); }
    state.shownSig = sig;
  } catch {}
}, 10000);

// Screen time ---------------------------------------------------------------
const DAY_NAMES = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
const pt = { data: null, kid: null, day: 0, view: "dates" };

// "15:30" -> "3:30 PM" in the phone's own style.
const clock = (hhmm) => {
  if (hhmm === "24:00") return "midnight";
  const [h, m] = hhmm.split(":").map(Number);
  return new Date(2000, 0, 1, h, m).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
};
function nextPlay(iso) {
  const at = new Date(iso), days = Math.round((new Date(at).setHours(0, 0, 0, 0) - new Date().setHours(0, 0, 0, 0)) / 864e5);
  const t = at.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  return days <= 0 ? `at ${t}` : days === 1 ? `tomorrow at ${t}` : `${at.toLocaleDateString([], { weekday: "long" })} at ${t}`;
}

// Screen time: the usual week, and changes for single dates shown on a calendar week ---------------
const iso = (d) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
const parseDay = (s) => { const [y, m, d] = s.split("-").map(Number); return new Date(y, m - 1, d); };
const shortDate = (s) => parseDay(s).toLocaleDateString([], { month: "short", day: "numeric" });
function daysBetween(a, b) {
  const out = [], end = parseDay(b);
  for (let d = parseDay(a); d <= end && out.length < 62; d.setDate(d.getDate() + 1)) out.push(iso(d));
  return out;
}

// Skylight: chore points from the family calendar, spent by the kids on extra time --------------
async function loadSkylight(pending = null) {
  let d;
  try { d = await api("/api/parent/skylight"); } catch { $("#skylight").innerHTML = ""; return; }
  const box = $("#skylight");
  if (!d.linked) {
    box.innerHTML = `<div class="card"><h2>Skylight chore points</h2>
      <p class="muted">Link your Skylight calendar and the kids see their chore points on their PC, and can spend them on extra time. Your password goes to Skylight only; the hub keeps a sign-in token, not the password.</p>
      ${pending ? `<form id="skyCode"><label>Skylight emailed you a 6-digit code <input name="code" inputmode="numeric" autocomplete="one-time-code" required></label>
        <button class="wide">Finish linking</button></form>`
      : `<form id="skySignIn"><label>Skylight email <input name="email" type="email" autocomplete="username" required></label>
        <label>Password <input name="password" type="password" autocomplete="current-password" required></label>
        <button class="wide">Link Skylight</button></form>`}</div>`;
    const done = (r) => (r.code_needed ? loadSkylight(r.code_needed) : loadSkylight());
    if ($("#skySignIn")) $("#skySignIn").onsubmit = async (e) => {
      e.preventDefault(); const f = new FormData(e.target), b = e.target.querySelector("button");
      b.disabled = true; b.textContent = "Linking…";
      try { done(await api("/api/parent/skylight/signin", { method: "POST", body: { email: f.get("email"), password: f.get("password") } })); }
      catch (err) { b.disabled = false; b.textContent = "Link Skylight"; oops(err); }
    };
    if ($("#skyCode")) $("#skyCode").onsubmit = async (e) => {
      e.preventDefault();
      try { done(await api("/api/parent/skylight/code", { method: "POST", body: { id: pending, code: new FormData(e.target).get("code") } })); } catch (err) { oops(err); }
    };
    return;
  }
  const opts = (sel) => `<option value="">Not linked</option>` + d.people.map((p) => `<option value="${esc(p.id)}" ${p.id === sel ? "selected" : ""}>${esc(p.name)}</option>`).join("");
  box.innerHTML = `<div class="card skylight"><h2 class="split">Skylight chore points <button class="ghost small" data-skyunlink="1">Unlink</button></h2>
    <p class="muted">Each kid sees his points next to his time, and can buy extra time with them straight away, up to the daily limit.</p>
    ${d.error ? `<div class="alert"><span>${esc(d.error)}</span></div>` : ""}
    ${d.frames.length > 1 ? `<label>Household <select id="skyFrame">${d.frames.map((f) => `<option value="${esc(f.id)}" ${f.id === d.frame_id ? "selected" : ""}>${esc(f.name)}</option>`).join("")}</select></label>` : ""}
    <ul class="list">${state.kids.map((k) => { const m = d.members[k.id], bal = m ? d.balances[m] : null;
      return `<li class="split"><span><b>${esc(k.name)}</b> <span class="muted">${bal != null ? `${bal} points` : m ? "points not read yet" : ""}${d.bought_today?.[k.id] ? ` · bought ${fmtMin(d.bought_today[k.id])} today` : ""}</span></span>
        <select data-skykid="${esc(k.id)}" aria-label="${esc(k.name)} in Skylight">${opts(m)}</select></li>
        ${(d.purchases?.[k.id] || []).map((b) => `<li class="split sub"><span class="muted">Bought ${fmtMin(b.minutes)} for ${b.points || d.price_points} points</span>
          <button class="ghost small" data-skyback="${esc(k.id)}" data-grant="${b.id}" data-pts="${b.points || d.price_points}" data-min="${b.minutes}" data-name="${esc(k.name)}">Give back</button></li>`).join("")}`; }).join("")}</ul>
    <div class="row prices">
      <label><input id="skyPts" type="number" min="1" value="${d.price_points}"> points buy</label>
      <label><input id="skyMin" type="number" min="5" max="120" step="5" value="${d.price_minutes}"> minutes</label>
      <label>Up to <input id="skyCap" type="number" min="0" max="240" step="5" value="${d.daily_cap}"> min a day</label>
    </div>
    <h3>Games</h3>
    <label class="check"><input id="skyGames" type="checkbox" ${d.games_on ? "checked" : ""}> Kids can pay for games with points</label>
    <div class="row prices" ${d.games_on ? "" : "hidden"}>
      <label><input id="skyGamePts" type="number" min="1" value="${d.game_points}"> points</label>
      <label>= $<input id="skyGameUsd" type="number" min="1" max="1000" value="${d.game_dollars}"> of a game</label>
    </div>
    <p class="muted">${d.games_on ? `A $29.99 game costs ${Math.ceil(2999 * d.game_points / (d.game_dollars * 100) - 1e-9)} points. He asks with his points, they're held until you press Buy on his request, and they go back if you decline or cancel. Works for Steam games and Minecraft (the hub knows their prices).` : "Turned off: kids only ask for games."}${
      Object.entries(d.held || {}).filter(([, v]) => v).map(([k, v]) => ` ${esc(kidName(k))} has ${v} points held for a game.`).join("")}</p></div>`;
  const save = async (body) => { try { await api("/api/parent/skylight", { method: "PUT", body }); } catch (err) { oops(err); } loadSkylight(); };
  box.querySelectorAll("[data-skykid]").forEach((s) => (s.onchange = () => save({ members: Object.fromEntries([...box.querySelectorAll("[data-skykid]")].map((x) => [x.dataset.skykid, x.value])) })));
  if ($("#skyFrame")) $("#skyFrame").onchange = (e) => save({ frame_id: e.target.value, members: {} });
  ["#skyPts", "#skyMin", "#skyCap"].forEach((id) => ($(id).onchange = () => save({ price_points: +$("#skyPts").value, price_minutes: +$("#skyMin").value, daily_cap: +$("#skyCap").value })));
  ["#skyGames", "#skyGamePts", "#skyGameUsd"].forEach((id) => ($(id).onchange = () => save({ games_on: $("#skyGames").checked, game_points: +$("#skyGamePts").value, game_dollars: +$("#skyGameUsd").value })));
  box.querySelectorAll("[data-skyback]").forEach((b) => (b.onclick = async () => {
    const { skyback: kid, grant, pts, min, name } = b.dataset;
    if (!await sheet({ title: `Give ${name} his ${pts} points back?`, text: `The points go back in Skylight and the ${fmtMin(+min)} he bought come off today's time. If he's already used them, his PC may lock.`, ok: "Give back" })) return;
    b.disabled = true;
    try { await api("/api/parent/skylight/giveback", { method: "POST", body: { kid_id: kid, grant_id: +grant } }); } catch (err) { oops(err); }
    loadSkylight();
  }));
    box.querySelector("[data-skyunlink]").onclick = async () => {
    if (!await sheet({ title: "Unlink Skylight?", text: "The kids stop seeing their points. Nothing changes in Skylight.", ok: "Unlink", kind: "bad" })) return;
    await api("/api/parent/skylight", { method: "DELETE" }); loadSkylight();
  };
}
// Sign-in codes: Steam, Battle.net, Epic and the rest email codes to the kids' addresses. The hub reads only mail
// to those addresses, and the codes show here for a parent (never on the kid's PC unless you press Show on his PC).
const SERVICE_ICON = { "Battle.net": "B", "Steam": "S", "Epic Games": "E", "Microsoft": "M", "Nintendo": "N" };
function minsAgo(iso) {
  const m = Math.round((Date.now() - new Date(iso)) / 6e4);
  return m < 1 ? "just now" : m < 60 ? `${m} min ago` : new Date(iso).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
}
function codeCard(c) {
  return `<div class="card code"><div class="codehead"><span class="avatar">${esc(SERVICE_ICON[c.service] || c.service.slice(0, 1))}</span>
      <span><b>${esc(c.service)} code for ${esc(kidName(c.kid_id))}</b><span class="muted">${esc(minsAgo(c.at))} · ${esc(c.subject)}</span></span></div>
    <button class="codebig" data-copycode="${esc(c.code)}" title="Copy">${esc(c.code)}</button>
    <div class="actions even"><button class="ghost" data-copycode="${esc(c.code)}">Copy</button>
      <button data-showcode="${c.id}" data-kid="${esc(c.kid_id)}" title="Pops up on ${esc(kidName(c.kid_id))}'s screen">Send to PC</button>
      <button class="ghost" data-codedone="${c.id}">Done</button></div></div>`;
}
function wireCodes(root, after) {
  root.querySelectorAll("[data-copycode]").forEach((b) => (b.onclick = async () => { await copyText(b.dataset.copycode); }));
  root.querySelectorAll("[data-codedone]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/mail/${b.dataset.codedone}/seen`, { method: "POST" }); } catch (err) { oops(err); } after();
  }));
  root.querySelectorAll("[data-showcode]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.kid);
    if (!await sheet({ title: `Show the code on ${name}'s PC?`, text: `It pops up on his screen like a parent message. Only do this when you're with him: a code can also change his password.`, ok: "Show it" })) return;
    try { await api(`/api/parent/mail/${b.dataset.showcode}/show`, { method: "POST" }); b.textContent = "Sent"; b.disabled = true; } catch (err) { oops(err); }
  }));
}
async function loadCodes() {
  const d = await api("/api/parent/mail/codes");
  const html = d.codes.map(codeCard).join("");
  if (html === loadCodes.last) return;
  loadCodes.last = html;
  $("#codes").innerHTML = html;
  wireCodes($("#codes"), () => { loadCodes.last = null; loadCodes(); });
}
setInterval(() => { if (!$("#app").hidden && !$('[data-panel="home"]').hidden) loadCodes().catch(() => {}); }, 5000);

const mailState = { kid: "" };
async function loadMail() {
  const d = await api(`/api/parent/mail${mailState.kid ? `?kid_id=${encodeURIComponent(mailState.kid)}` : ""}`);
  const box = $("#mailBox"), g = d.gmail;
  const anyGmail = Object.keys(g.kids).length > 0;
  // 1. Each kid's own Gmail, signed in with Google (supervised kid accounts can't use app passwords).
  const gmailPart = !g.client
    ? `<h2 class="sub">Each kid's own Gmail</h2>
      <p class="muted">A kid's Gmail under Family Link can't give out an app password, so the hub signs in to it with Google instead, read-only. That needs a free Google Cloud "client" of your own (one time, about 5 minutes; the steps are in the hub's docs, EMAIL-CODES.md).</p>
      <form id="gmailClient"><label>Google client <textarea name="text" rows="3" required placeholder="Paste the downloaded client_secret….json, or the Client ID and Client secret"></textarea></label>
        <button class="wide">Save client</button></form>`
    : `<h2 class="sub">Each kid's own Gmail</h2>
      <ul class="list">${d.kids.map((k) => { const x = g.kids[k.id];
        return `<li><div class="split"><span><b>${esc(k.name)}</b> <span class="muted">${x ? esc(x.email || "connected") : "not connected"}</span></span>
          ${x ? `<button class="ghost small" data-gmailoff="${esc(k.id)}">Disconnect</button>` : `<button class="small" data-gmailon="${esc(k.id)}">Connect</button>`}</div>
          ${x && x.error ? `<div class="alert"><span>${esc(x.error)}</span>${x ? `<button class="small" data-gmailon="${esc(k.id)}">Connect again</button>` : ""}</div>` : ""}</li>`; }).join("")}</ul>`;
  // 2. Or a mailbox the accounts send to (a parent's Gmail with plus addresses), over IMAP with an app password.
  const imapForm = `<form id="mailLink"><label>Email address <input name="user" type="email" autocomplete="username" required value="${esc(d.user)}" placeholder="you@gmail.com"></label>
      <label>App password <input name="password" type="password" autocomplete="off" required placeholder="16 letters"></label>
      <p class="hint">Gmail: make one at myaccount.google.com/apppasswords (it needs 2-Step Verification on). iCloud and Yahoo have app passwords too. Outlook and Hotmail don't work.</p>
      <details><summary class="muted">Other mail server</summary><label>IMAP server <input name="host" placeholder="worked out from the address" value=""></label></details>
      <button class="wide">Link mailbox</button></form>`;
  const imapPart = d.linked
    ? `<h2 class="sub split">Parent mailbox <button class="ghost small" data-mailunlink="1">Unlink</button></h2>
      <p class="muted">Reading ${esc(d.user)}, only emails to the addresses below.</p>
      ${d.error ? `<div class="alert"><span>${esc(d.error)}</span></div>` : ""}
      <ul class="list">${d.kids.map((k) => `<li class="split"><span><b>${esc(k.name)}</b> <span class="muted">${k.addresses.length ? esc(k.addresses.join(", ")) : "no address yet"}</span></span>
        <button class="ghost small" data-mailaddr="${esc(k.id)}">${k.addresses.length ? "Change" : "Add"}</button></li>`).join("")}</ul>`
    : `<details class="imap"><summary><b>Or a parent mailbox</b> <span class="muted">for accounts that email you+adam@gmail.com and the like</span></summary>
      <p class="muted">The hub only reads emails sent to each kid's address there, never the rest, and opens the mailbox read-only.</p>${imapForm}</details>`;
  const row = (m) => `<li><button class="mailrow" data-openmail="${m.id}"><span><b>${esc(m.service)}${mailState.kid ? "" : ` · ${esc(kidName(m.kid_id))}`}</b><span class="muted">${esc(Date.now() - new Date(m.at) < 864e5 ? minsAgo(m.at) : ago(m.at))}</span></span>
      <span><span class="muted subj">${esc(m.subject)}</span>${m.code ? `<span class="codechip">${esc(m.code)}</span>` : ""}</span></button></li>`;
  const listPart = d.linked || anyGmail || d.messages.length
    ? `<h2 class="sub split">Their account emails <select id="mailKid" aria-label="Whose emails"><option value="">Everyone</option>${state.kids.map((k) => `<option value="${esc(k.id)}" ${k.id === mailState.kid ? "selected" : ""}>${esc(k.name)}</option>`).join("")}</select></h2>
      <ul class="list mails">${d.messages.map(row).join("") || `<li class="muted">Nothing yet. Emails from the last two days show here.</li>`}</ul>` : "";
  box.innerHTML = `<div class="card mail"><h2>Sign-in codes from email</h2>
    <p class="muted">Steam, Battle.net and Epic email a code when the kids sign in on a new PC. The hub reads those emails and puts the code on Home the moment it arrives, for you only. Everything it reads stays on this hub.</p>
    ${gmailPart}${imapPart}${listPart}</div>`;

  const gc = $("#gmailClient");
  if (gc) gc.onsubmit = async (e) => {
    e.preventDefault();
    try { await api("/api/parent/gmail/client", { method: "PUT", body: { text: new FormData(e.target).get("text") } }); loadMail().catch(oops); } catch (err) { oops(err); }
  };
  box.querySelectorAll("[data-gmailon]").forEach((b) => (b.onclick = async () => {
    const kid = b.dataset.gmailon, name = kidName(kid);
    const tab = window.open("", "_blank");            // opened now, while the tap still counts, so phones don't block it
    let url;
    try { url = (await api(`/api/parent/gmail/${kid}/start`, { method: "POST" })).url; } catch (err) { if (tab) tab.close(); return oops(err); }
    if (tab) tab.location = url; else location.assign(url);
    const back = await sheet({ title: `Connect ${name}'s Gmail`,
      text: `In the Google tab: sign in as ${name}, choose Continue past "Google hasn't verified this app", tick "Read your email" and press Continue.\n\nThe tab then shows a page that can't load (its address starts with http://localhost). That's expected: copy that whole address and paste it here.`,
      input: { placeholder: "http://localhost/?state=…&code=…" }, ok: "Connect" });
    if (!back) return;
    try { const r = await api("/api/parent/gmail/finish", { method: "POST", body: { url: back } }); if (tab) tab.close();
      sheet({ title: `${name}'s Gmail is connected`, text: `Reading ${r.email}. New codes show on Home within a few seconds.`, cancel: "" }); }
    catch (err) { oops(err); }
    loadMail().catch(oops);
  }));
  box.querySelectorAll("[data-gmailoff]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.gmailoff);
    if (!await sheet({ title: `Disconnect ${name}'s Gmail?`, text: "The hub forgets its Google sign-in and asks Google to cancel it. Emails it already has stay until History clears them.", ok: "Disconnect", kind: "bad" })) return;
    try { await api(`/api/parent/gmail/${b.dataset.gmailoff}`, { method: "DELETE" }); } catch (err) { oops(err); }
    loadMail().catch(oops);
  }));
  const ml = $("#mailLink");
  if (ml) ml.onsubmit = async (e) => {
    e.preventDefault(); const f = new FormData(e.target), b = e.target.querySelector("button.wide");
    b.disabled = true; b.textContent = "Checking with the mail server…";
    try { await api("/api/parent/mail/link", { method: "POST", body: { user: f.get("user"), password: f.get("password"), host: f.get("host") || "" } }); loadMail(); }
    catch (err) { b.disabled = false; b.textContent = "Link mailbox"; oops(err); }
  };
  if ($("#mailKid")) $("#mailKid").onchange = (e) => { mailState.kid = e.target.value; loadMail().catch(oops); };
  box.querySelectorAll("[data-mailaddr]").forEach((b) => (b.onclick = async () => {
    const k = d.kids.find((x) => x.id === b.dataset.mailaddr);
    const v = await sheet({ title: `${k.name}'s email address`, input: { value: (k.addresses.length ? k.addresses : d.suggested[k.id] || []).join(", ") },
      text: "The address his game accounts use in this mailbox. Several? Separate them with commas. Leave it empty to stop reading his emails here.", ok: "Save" });
    if (v === null) return;
    try { await api("/api/parent/mail", { method: "PUT", body: { kids: { ...Object.fromEntries(d.kids.map((x) => [x.id, x.addresses])), [k.id]: v.split(/[,\s]+/).filter(Boolean) } } }); } catch (err) { oops(err); }
    loadMail().catch(oops);
  }));
  box.querySelectorAll("[data-openmail]").forEach((b) => (b.onclick = async () => {
    const m = await api(`/api/parent/mail/${b.dataset.openmail}`);
    sheet({ title: m.subject || "(no subject)", text: `From ${m.sender}\n${new Date(m.at).toLocaleString()}${m.code ? `\nCode: ${m.code}` : ""}\n\n${m.body}`, ok: m.code ? "Copy code" : "Close", cancel: m.code ? "Close" : "" })
      .then((ok) => { if (ok && m.code) copyText(m.code); });
  }));
  const un = box.querySelector("[data-mailunlink]");
  if (un) un.onclick = async () => {
    if (!await sheet({ title: "Unlink the mailbox?", text: "The hub forgets the app password and stops reading it. Emails it already has stay until History clears them.", ok: "Unlink", kind: "bad" })) return;
    await api("/api/parent/mail", { method: "DELETE" }); loadMail().catch(oops);
  };
}
// Steam accounts: each PC says which account it's signed in to; with a Web API key the hub reads what that account
// owns, so a kid's PC page can say "not on his account" before anyone waits on a download.
async function loadSteamLink() {
  let d;
  try { d = await api("/api/parent/steam"); } catch { $("#steamLink").innerHTML = ""; return; }
  const box = $("#steamLink");
  box.innerHTML = `<div class="card"><h2 class="split">Steam accounts ${d.has_key ? `<button class="ghost small" data-steamunlink="1">Remove key</button>` : ""}</h2>
    <p class="muted">Each PC tells the hub which Steam account is signed in. With a Steam Web API key the hub also reads which games that account owns,
      so it can say when an approved game isn't on his account (and open Steam's Install box on his PC for free games). The key stays on your hub.</p>
    ${d.has_key ? "" : `<form id="steamKey"><label>Steam Web API key <input name="key" autocomplete="off" spellcheck="false" placeholder="32 letters and numbers" required></label>
      <p class="hint">Get one free at steamcommunity.com/dev/apikey, signed in to your own Steam account (any domain name works, e.g. home).</p>
      <button class="wide">Save key</button></form>`}
    <ul class="list">${d.kids.map((k) => `<li><div class="split"><b>${esc(k.name)}</b>
        <button class="ghost small" data-steamacct="${esc(k.id)}" data-manual="${k.manual ? 1 : 0}">${k.manual ? "Change" : "Set account"}</button></div>
        <div class="steamline t-${k.line.tone}">${esc(k.line.text)}</div></li>`).join("")}</ul></div>`;
  const save = async (body) => { try { await api("/api/parent/steam", { method: "PUT", body }); } catch (err) { oops(err); } loadSteamLink(); };
  if ($("#steamKey")) $("#steamKey").onsubmit = (e) => { e.preventDefault(); const b = e.target.querySelector("button"); b.disabled = true; b.textContent = "Checking with Steam…"; save({ api_key: new FormData(e.target).get("key").trim() }); };
  box.querySelectorAll("[data-steamacct]").forEach((b) => (b.onclick = async () => {
    const name = kidName(b.dataset.steamacct);
    const v = await sheet({ title: `${name}'s Steam account`, input: { placeholder: "steamcommunity.com/id/… or /profiles/7656…" },
      text: `Paste the link to his Steam profile. Leave it empty to go by whichever account is signed in on his PC.`, ok: "Save" });
    if (v === null) return;
    save({ kid_id: b.dataset.steamacct, account: v });
  }));
  const un = box.querySelector("[data-steamunlink]");
  if (un) un.onclick = async () => {
    if (!await sheet({ title: "Remove the Steam key?", text: "The hub stops checking which games each account owns. The accounts the PCs report still show.", ok: "Remove", kind: "bad" })) return;
    await api("/api/parent/steam", { method: "DELETE" }); loadSteamLink();
  };
}
async function loadScreenTime() {
  const [w, p] = await Promise.all([api(`/api/parent/screentime${pt.start ? `?start=${pt.start}` : ""}`), api("/api/parent/playtimes")]);
  pt.st = w; pt.data = p; pt.start = w.start;
  document.querySelectorAll("[data-stview]").forEach((b) => (b.onclick = () => { pt.view = b.dataset.stview; loadScreenTime().catch(oops); }));
  markTabs("#stView", "stview", pt.view);
  $("#stDates").hidden = pt.view !== "dates"; $("#stUsual").hidden = pt.view !== "usual";
  if (!pt.kid || !p.kids.some((k) => k.id === pt.kid)) pt.kid = p.kids[0]?.id;
  renderPlaytimes();
  renderWeek();
}
// One day as a line on a phone and a column on a laptop: how long, between which times, and bedtime.
function dayFacts(d) {
  const wins = d.windows.length ? d.windows.map((x) => `${clock(x.start)}–${clock(x.end)}`).join(", ") : d.bedtime ? "Any time before bed" : "Any time";
  return d.daily_minutes ? `<span class="facts"><b class="lim">${fmtMin(d.daily_minutes)}</b><span>${esc(wins)}</span></span><span class="bed">${d.bedtime ? `Bed ${esc(clock(d.bedtime))}` : "No bedtime"}</span>`
    : `<span class="facts"><b class="lim">No play</b></span><span class="bed"></span>`;
}
function renderWeek() {
  const k = pt.st.kids.find((x) => x.id === pt.kid);
  if (!k) { $("#stWeek").innerHTML = ""; return; }
  const mon = parseDay(pt.st.start), sun = parseDay(pt.st.start); sun.setDate(sun.getDate() + 6);
  $("#stWeekName").textContent = `${mon.toLocaleDateString([], { month: "short", day: "numeric" })} – ${sun.toLocaleDateString([], { month: "short", day: "numeric" })}`;
  $("#stToday").hidden = pt.st.start <= pt.st.today && pt.st.today <= iso(sun);
  $("#stWeek").innerHTML = k.week.map((d) => `<button class="day ${d.changed ? "changed" : ""} ${d.date === pt.st.today ? "today" : ""} ${d.date < pt.st.today ? "past" : ""}" data-stday="${d.date}">
      <span class="dayname"><b>${DAY_NAMES[d.weekday].slice(0, 3)} ${parseDay(d.date).getDate()}</b>${d.date === pt.st.today ? `<small>Today</small>` : ""}</span>
      ${dayFacts(d)}${d.changed ? `<span class="why">${esc(d.label || "Changed")}</span>` : ""}</button>`).join("");
  document.querySelectorAll("[data-stday]").forEach((b) => (b.onclick = () => editDate(b.dataset.stday)));
  $("#stUpcoming").innerHTML = k.upcoming.length ? `<div class="card"><h2>Coming up</h2><ul class="list">${k.upcoming.map((u) =>
      `<li class="split"><span><b>${esc(u.label || "Changed")}</b> <span class="muted">${u.days > 1 ? `${shortDate(u.from)} to ${shortDate(u.to)}` : shortDate(u.from)} · ${u.daily_minutes ? `${fmtMin(u.daily_minutes)} a day` : "no play"}</span></span>
       <span class="inrow"><button class="ghost small" data-upedit="${u.from}">Change</button><button class="ghost small" data-upclear="${u.from}|${u.to}">Remove</button></span></li>`).join("")}</ul></div>` : "";
  document.querySelectorAll("[data-upedit]").forEach((b) => (b.onclick = () => { const u = k.upcoming.find((x) => x.from === b.dataset.upedit); editDate(u.from, u.to); }));
  document.querySelectorAll("[data-upclear]").forEach((b) => (b.onclick = async () => {
    const [a, z] = b.dataset.upclear.split("|");
    if (!await sheet({ title: "Back to the usual week?", text: `${k.name}'s ${a === z ? shortDate(a) : `${shortDate(a)} to ${shortDate(z)}`} goes back to the usual rules.`, ok: "Remove" })) return;
    try { await api(`/api/parent/screentime/${k.id}/dates/clear`, { method: "POST", body: { dates: daysBetween(a, z) } }); } catch (err) { return oops(err); }
    loadScreenTime().catch(oops); refresh().catch(() => {});
  }));
}
const moveWeek = (n) => { const d = parseDay(pt.st.start); d.setDate(d.getDate() + 7 * n); pt.start = iso(d); loadScreenTime().catch(oops); };
$("#stPrev").onclick = () => moveWeek(-1);
$("#stNext").onclick = () => moveWeek(1);
$("#stToday").onclick = () => { pt.start = ""; loadScreenTime().catch(oops); };
$("#stAdd").onclick = () => editDate(pt.st.today);
$("#stCopy").onclick = async () => {
  const name = kidName(pt.kid);
  if (!await sheet({ title: `Copy this week to next week for ${name}?`, text: `Next week's days become the same as this week's, as changes for those dates. The usual week stays as it is, and takes over again after.`, ok: "Copy" })) return;
  try { await api(`/api/parent/screentime/${pt.kid}/copy-week`, { method: "POST", body: { start: pt.st.start, weeks: 1 } }); } catch (err) { return oops(err); }
  moveWeek(1);
};

// Consoles: a linked Nintendo Switch shares the same daily time ------------------
async function loadConsoles() {
  let c;
  try { c = await api("/api/parent/consoles"); } catch { $("#consoles").innerHTML = ""; return; }   // turned off in config.yaml
  renderConsoles(c);
}
function renderConsoles(c) {
  const box = $("#consoles"), n = c.nintendo;
  const kidOpts = (sel, none) => `<option value="">${none}</option>` + c.kids.map((k) => `<option value="${k.id}" ${k.id === sel ? "selected" : ""}>${esc(k.name)}</option>`).join("");
  if (!n) {
    box.innerHTML = `<div class="card"><h2>Nintendo Switch</h2>
      <p class="muted">Link the Nintendo account you use in the Nintendo Switch Parental Controls app. Switch play then comes out of the same daily time as the PC, and the Switch stops the game when that time runs out.</p>
      <button data-nconnect="1">Connect Nintendo account</button></div>`;
  } else {
    const synced = n.synced_at ? new Date(n.synced_at).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }) : "not yet";
    box.innerHTML = `<div class="card"><h2 class="split">Nintendo Switch <button class="ghost small" data-nsync="1">Check now</button></h2>
      <p class="muted">Linked as ${esc(n.label)}. Last checked ${esc(synced)}. Switch play reaches the hub about every 15 minutes.</p>
      ${n.error ? `<div class="alert"><span>${esc(n.error)}</span>${/again/.test(n.error) ? `<button class="bad small" data-nconnect="1">Connect</button>` : ""}</div>` : ""}
      ${c.devices.map((d) => `<div class="card day">
        <div class="dayhead"><b>${esc(d.name)}</b><span class="tagline">${esc(d.model)}</span></div>
        <label class="muted">Daily limit on this Switch
          <select data-nlimit="${esc(d.device_id)}">${kidOpts(d.limit_kid, "Leave it to Nintendo's app")}</select></label>
        ${d.limit_kid ? `<p><label class="check" style="white-space:normal"><input type="checkbox" data-nstop="${esc(d.device_id)}" ${d.stop_game ? "checked" : ""}> Stop the game when time is up, not just an alarm</label></p>
          <div class="muted">${d.extra_time ? "Bonus time from Nintendo's app is running, so the hub waits until it ends." : d.limit_now != null ? `Limit today: ${fmtMin(d.limit_now)} on this Switch.` : ""}</div>` : ""}
        <ul class="list">${d.players.map((p) => `<li class="split"><span>${esc(p.nickname)} <span class="muted">${fmtMin(p.minutes)} today</span></span>
          <select data-nplayer="${esc(p.player_id)}" data-dev="${esc(d.device_id)}" aria-label="Whose time is ${esc(p.nickname)}">${kidOpts(p.kid_id, "Not counted")}</select></li>`).join("")}</ul>
      </div>`).join("") || `<p class="muted">No Switch found yet. Set one up in the Parental Controls app first.</p>`}
      <button class="ghost small" data-nunlink="1">Unlink</button></div>`;
  }
  box.insertAdjacentHTML("beforeend", xboxCard(c, kidOpts));
  box.querySelectorAll("[data-xconnect]").forEach((b) => (b.onclick = () => connectXbox().catch(oops)));
  const saveMember = async (id) => {
    const kid = box.querySelector(`[data-xkid="${CSS.escape(id)}"]`).value, lock = box.querySelector(`[data-xlock="${CSS.escape(id)}"]`);
    renderConsoles(await api(`/api/parent/consoles/xbox/members/${encodeURIComponent(id)}`, { method: "PUT", body: { kid_id: kid, enforce: lock ? lock.checked : true } }));
    refresh();
  };
  box.querySelectorAll("[data-xkid]").forEach((s) => (s.onchange = () => saveMember(s.dataset.xkid).catch(oops)));
  box.querySelectorAll("[data-xlock]").forEach((s) => (s.onchange = () => saveMember(s.dataset.xlock).catch(oops)));
  box.querySelectorAll("[data-xunlink]").forEach((b) => (b.onclick = async () => {
    if (!(await sheet({ title: "Unlink Xbox?", text: "Xbox play stops counting toward the PC, and any Xbox block the hub set is lifted.", ok: "Unlink", kind: "bad" }))) return;
    await api("/api/parent/consoles/xbox", { method: "DELETE" }).catch(oops);
    loadConsoles();
  }));
  box.querySelectorAll("[data-nconnect]").forEach((b) => (b.onclick = () => connectNintendo().catch(oops)));
  box.querySelectorAll("[data-nsync]").forEach((b) => (b.onclick = async () => renderConsoles(await api("/api/parent/consoles/sync", { method: "POST" }).catch(oops) || c)));
  box.querySelectorAll("[data-nplayer]").forEach((s) => (s.onchange = async () => {
    renderConsoles(await api(`/api/parent/consoles/nintendo/devices/${encodeURIComponent(s.dataset.dev)}/players/${encodeURIComponent(s.dataset.nplayer)}`, { method: "PUT", body: { kid_id: s.value } }));
    refresh();
  }));
  const saveDev = async (id) => {
    const lim = box.querySelector(`[data-nlimit="${CSS.escape(id)}"]`).value, stop = box.querySelector(`[data-nstop="${CSS.escape(id)}"]`);
    renderConsoles(await api(`/api/parent/consoles/nintendo/devices/${encodeURIComponent(id)}`, { method: "PUT", body: { limit_kid: lim, stop_game: stop ? stop.checked : true } }));
  };
  box.querySelectorAll("[data-nlimit]").forEach((s) => (s.onchange = () => saveDev(s.dataset.nlimit).catch(oops)));
  box.querySelectorAll("[data-nstop]").forEach((s) => (s.onchange = () => saveDev(s.dataset.nstop).catch(oops)));
  box.querySelectorAll("[data-nunlink]").forEach((b) => (b.onclick = async () => {
    if (!(await sheet({ title: "Unlink Nintendo?", text: "Switch play stops counting toward the PC. Each Switch keeps today's limit; change it in Nintendo's app if you need to.", ok: "Unlink", kind: "bad" }))) return;
    await api("/api/parent/consoles/nintendo", { method: "DELETE" }).catch(oops);
    loadConsoles();
  }));
}
function xboxCard(c, kidOpts) {
  const x = c.xbox;
  if (!x) return `<div class="card"><h2>Xbox</h2>
    <p class="muted">Link the Microsoft account you use in the Family Safety app (the family organizer). Xbox play then comes out of the same daily time as the PC, and the hub locks his Xbox when that time runs out.</p>
    <button data-xconnect="1">Connect Microsoft account</button></div>`;
  const synced = x.synced_at ? new Date(x.synced_at).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }) : "not yet";
  const rows = x.members.map((m) => `<li><div class="split"><span>${esc(m.nickname)} <span class="muted">${m.role === "Admin" ? "organizer" : `${fmtMin(m.minutes)} on Xbox today`}${m.blocked ? " · Xbox locked" : ""}</span></span>
      <select data-xkid="${esc(m.player_id)}" aria-label="Whose time is ${esc(m.nickname)}">${kidOpts(m.kid_id, "Not counted")}</select></div>
      ${m.kid_id ? `<label class="check" style="white-space:normal"><input type="checkbox" data-xlock="${esc(m.player_id)}" ${m.enforce ? "checked" : ""}> Lock his Xbox when his time is up</label>` : ""}</li>`).join("");
  return `<div class="card"><h2 class="split">Xbox <button class="ghost small" data-nsync="1">Check now</button></h2>
    <p class="muted">Linked ${esc(x.linked_by ? `by ${x.linked_by}` : "")}. Last checked ${esc(synced)}. Xbox time can take a few minutes to show up, so a lock may come a few minutes late.</p>
    ${x.error ? `<div class="alert"><span>${esc(x.error)}</span>${/again/.test(x.error) ? `<button class="bad small" data-xconnect="1">Connect</button>` : ""}</div>` : ""}
    <ul class="list">${rows || `<li class="muted">No one in this Microsoft family has Family Safety turned on yet.</li>`}</ul>
    <button class="ghost small" data-xunlink="1">Unlink</button></div>`;
}
async function connectXbox() {
  const { login_url } = await api("/api/parent/consoles/xbox/start", { method: "POST" });
  window.open(login_url, "_blank", "noopener");
  const link = await sheet({
    title: "Paste the Microsoft address",
    text: "Sign in on the page that just opened with the family organizer's Microsoft account. You'll end on a blank page: copy its whole address (it contains \"code=\") and paste it here.",
    input: "https://login.live.com/oauth20_desktop.srf?code=…", ok: "Link",
  });
  if (!link) return;
  renderConsoles(await api("/api/parent/consoles/xbox/finish", { method: "POST", body: { link } }));
}
async function connectNintendo() {
  const { login_url } = await api("/api/parent/consoles/nintendo/start", { method: "POST" });
  window.open(login_url, "_blank", "noopener");
  const link = await sheet({
    title: "Paste the Nintendo link",
    text: "Sign in on the page that just opened. On \"Link an account\", don't click the red \"Select this account\" button (on a computer it does nothing). Right-click it, choose Copy Link Address, and paste it here. On a phone, press and hold it and copy the link.",
    input: "npf54789befb391a838://auth#…", ok: "Link",
  });
  if (!link) return;
  renderConsoles(await api("/api/parent/consoles/nintendo/finish", { method: "POST", body: { link } }));
}

function renderPlaytimes() {
  const kid = pt.data.kids.find((k) => k.id === pt.kid);
  if (!kid) { $("#ptDays").innerHTML = `<p class="muted">No kids set up yet.</p>`; return; }
  $("#ptDays").innerHTML = kid.days.map((d) => `<button class="day ${d.day === pt.data.today ? "today" : ""}" data-ptday="${d.day}" aria-label="Edit ${DAY_NAMES[d.day]}">
      <span class="dayname"><b>${DAY_NAMES[d.day].slice(0, 3)}</b>${d.day === pt.data.today ? `<small>Today</small>` : ""}</span>${dayFacts(d)}</button>`).join("");
  document.querySelectorAll("[data-ptday]").forEach((b) => (b.onclick = () => editPlaytime(+b.dataset.ptday)));
}

function windowRow(w = { start: "15:30", end: "17:30" }) {
  return `<div class="winrow"><input type="time" data-w="start" value="${esc(w.start)}" required aria-label="From">
    <span>to</span><input type="time" data-w="end" value="${esc(w.end === "24:00" ? "00:00" : w.end)}" required aria-label="Until">
    <button type="button" class="ghost small" data-delwin aria-label="Remove this play time">✕</button></div>`;
}
function wireWindows() {
  const box = $("#ptWindows");
  if (!box.querySelector(".winrow")) box.innerHTML = `<p class="hint">None: they can play any time from 6 AM until bedtime.</p>`;
  box.querySelectorAll("[data-delwin]").forEach((b) => (b.onclick = () => { b.closest(".winrow").remove(); wireWindows(); }));
}

// One editor for both: a weekday of the usual week, or a run of dates (holiday, vacation).
// Closing the editor (Save or Cancel) leaves no day looking picked.
$("#ptSheet").addEventListener("close", () => { if (document.activeElement && document.activeElement.closest("#stWeek")) document.activeElement.blur(); });
function editDate(from, to = from) {
  const kid = pt.data.kids.find((k) => k.id === pt.kid), wk = pt.st.kids.find((k) => k.id === pt.kid);
  const d = wk.week.find((x) => x.date === from) || kid.days[parseDay(from).getDay() === 0 ? 6 : parseDay(from).getDay() - 1];
  fillEditor(kid, d, "date");
  const f = $("#ptForm");
  f.from.value = from; f.to.value = to; f.label.value = d.label || "";
  $("#ptUsual").hidden = !d.changed;
  $("#ptTitle").textContent = `${kid.name}: ${parseDay(from).toLocaleDateString([], { weekday: "long", month: "short", day: "numeric" })}`;
  $("#ptSheet").showModal();
}
function editPlaytime(day) {
  const kid = pt.data.kids.find((k) => k.id === pt.kid);
  fillEditor(kid, kid.days[day], "week", day);
  $("#ptTitle").textContent = `${kid.name}'s usual ${DAY_NAMES[day]}`;
  $("#ptSheet").showModal();
}
// The time limit: the box holds minutes, the words beside it say the same in hours.
function setMinutes(m) {
  const f = $("#ptForm");
  f.daily_minutes.value = Math.max(0, Math.min(1440, m)); minutesWords();
}
function minutesWords() { const m = +$("#ptForm").daily_minutes.value; $("#ptHours").textContent = m ? `min${m >= 60 ? ` (${fmtMin(m)})` : ""}` : "No play"; }
$("#ptForm").daily_minutes.oninput = minutesWords;
document.querySelectorAll("#ptForm [data-step]").forEach((b) => (b.onclick = () => setMinutes(+$("#ptForm").daily_minutes.value + +b.dataset.step)));
function fillEditor(kid, d, mode, day = 0) {
  const f = $("#ptForm");
  pt.mode = mode; pt.day = day;
  $("#ptDateBox").hidden = mode !== "date"; $("#ptWeekBox").hidden = mode !== "week";
  f.from.required = f.to.required = mode === "date";
  f.daily_minutes.value = d.daily_minutes;
  $("#ptQuick").innerHTML = [0, 30, 60, 90, 120, 180].map((m) => `<button type="button" class="ghost small" data-quick="${m}">${m ? fmtMin(m) : "No play"}</button>`).join("");
  $("#ptQuick").querySelectorAll("[data-quick]").forEach((b) => (b.onclick = () => setMinutes(+b.dataset.quick)));
  setMinutes(d.daily_minutes);
  f.bedtime.value = d.bedtime || "20:30"; f.nobed.checked = !d.bedtime; f.bedtime.disabled = !d.bedtime;
  f.nobed.onchange = () => (f.bedtime.disabled = f.nobed.checked);
  $("#ptWindows").innerHTML = d.windows.map(windowRow).join(""); wireWindows();
  $("#ptDaysPick").innerHTML = DAY_NAMES.map((n, i) => `<label class="pick"><input type="checkbox" name="day" value="${i}" ${i === day ? "checked" : ""}><span>${n.slice(0, 3)}</span></label>`).join("");
  $("#ptKidsPick").innerHTML = pt.data.kids.length < 2 ? "" : pt.data.kids.map((k) => `<label class="pick"><input type="checkbox" name="kid" value="${k.id}" ${k.id === kid.id ? "checked" : ""}><span>${esc(k.name)}</span></label>`).join("");
  $("#ptErr").textContent = "";
}
$("#ptUsual").onclick = async () => {
  const f = $("#ptForm"), kids = [...f.querySelectorAll('[name=kid]:checked')].map((c) => c.value);
  try { for (const k of kids.length ? kids : [pt.kid]) await api(`/api/parent/screentime/${k}/dates/clear`, { method: "POST", body: { dates: daysBetween(f.from.value, f.to.value || f.from.value) } }); }
  catch (err) { $("#ptErr").textContent = err.message; return; }
  $("#ptSheet").close(); loadScreenTime().catch(oops); refresh().catch(() => {});
};
$("#ptAdd").onclick = () => {
  const box = $("#ptWindows"), last = [...box.querySelectorAll('[data-w="end"]')].pop();
  if (!box.querySelector(".winrow")) box.innerHTML = "";
  const start = last ? last.value : "15:30", [h, m] = start.split(":").map(Number);
  box.insertAdjacentHTML("beforeend", windowRow({ start, end: `${String(Math.min(23, h + 1)).padStart(2, "0")}:${String(m).padStart(2, "0")}` }));
  wireWindows();
};
$("#ptDayQuick").querySelectorAll("[data-pick]").forEach((b) => (b.onclick = () => {
  const want = b.dataset.pick.split(",");
  $("#ptDaysPick").querySelectorAll("input").forEach((c) => (c.checked = want.includes(c.value) || +c.value === pt.day));
}));
$("#ptSave").onclick = async (e) => {
  e.preventDefault();
  const f = $("#ptForm");
  if (!f.reportValidity()) return;
  const windows = [...$("#ptWindows").querySelectorAll(".winrow")].map((r) => {
    const end = r.querySelector('[data-w="end"]').value;
    return { start: r.querySelector('[data-w="start"]').value, end: end === "00:00" ? "24:00" : end };
  });
  const body = {
    days: [...f.querySelectorAll('[name=day]:checked')].map((c) => +c.value),
    daily_minutes: +f.daily_minutes.value, bedtime: f.nobed.checked ? "" : f.bedtime.value, windows,
  };
  if (!body.days.length) body.days = [pt.day];
  const sorted = [...windows].sort((a, b) => (a.start < b.start ? -1 : 1));
  const span = (w) => `${clock(w.start)} to ${clock(w.end)}`;
  const backwards = sorted.find((w) => w.end <= w.start);
  if (backwards) { $("#ptErr").textContent = `The play time ${span(backwards)} ends before it starts.`; return; }
  const clash = sorted.findIndex((w, i) => i && w.start < sorted[i - 1].end);
  if (clash > 0) { $("#ptErr").textContent = `Two play times overlap: ${span(sorted[clash - 1])} and ${span(sorted[clash])}.`; return; }
  const kids = [...f.querySelectorAll('[name=kid]:checked')].map((c) => c.value);
  try {
    if (pt.mode === "date") {
      if (f.to.value < f.from.value) { $("#ptErr").textContent = "The last date is before the first."; return; }
      const dates = daysBetween(f.from.value, f.to.value);
      if (dates.length >= 62) { $("#ptErr").textContent = "Pick up to two months at a time."; return; }
      for (const k of kids.length ? kids : [pt.kid]) await api(`/api/parent/screentime/${k}/dates`, { method: "PUT", body: { ...body, dates, label: f.label.value.trim() } });
    } else {
      for (const k of kids.length ? kids : [pt.kid]) await api(`/api/parent/playtimes/${k}`, { method: "PUT", body });
    }
  } catch (err) { $("#ptErr").textContent = err.message; return; }
  $("#ptSheet").close();
  loadScreenTime().catch(oops); refresh().catch(() => {});
};

// Chat ----------------------------------------------------------------------
// Conversations: the family chat (parents write here), the kids' own chat ("Kids at home"), each friend's chat (read only),
// and "Pictures & links", every picture and link sent in any of them. Parents can remove a message: the kids
// and the friend then see that a parent removed it, and the parents keep seeing what it was.
const chat = { conv: "family", last: 0, seen: {}, convs: [], started: false };
// On a phone a chat opens over the list on Messages. On a laptop it sits beside the list there, and on every other
// page it is a bar docked in the bottom right corner (same 900px as app.css) that opens over the page: body.chat-open while it is open, body.chat-unread for the red dot.
function chatOpen() {
  if ($("#app").hidden) return false;
  return !panel("chat").hidden || (wide.matches && document.body.classList.contains("chat-open"));
}
const pageTitle = document.title;
// A short two-note sound for a new chat message. Browsers only allow sound after the page has been tapped or
// clicked once, so a dashboard that was only ever looked at stays silent; the dots and the tab title still show.
function chatSound() {
  try {
    const ctx = chatSound.ctx || (chatSound.ctx = new (window.AudioContext || window.webkitAudioContext)());
    [[660, 0], [880, 0.16]].forEach(([hz, at]) => {
      const o = ctx.createOscillator(), g = ctx.createGain();
      o.frequency.value = hz; o.connect(g); g.connect(ctx.destination);
      g.gain.setValueAtTime(0.0001, ctx.currentTime + at);
      g.gain.exponentialRampToValueAtTime(0.15, ctx.currentTime + at + 0.02);
      g.gain.exponentialRampToValueAtTime(0.0001, ctx.currentTime + at + 0.3);
      o.start(ctx.currentTime + at); o.stop(ctx.currentTime + at + 0.32);
    });
  } catch (e) { /* no sound on this browser */ }
}
// The tab title says how many conversations have something new, so it shows with the dashboard in a background tab.
function chatTitle() {
  const n = chat.convs.filter((c) => c.last_id > (chat.seen[c.id] || 0) && !(chatOpen() && c.id === chat.conv)).length;
  document.title = n ? `(${n}) New message \u00B7 ${pageTitle}` : pageTitle;
}
function chatSeen() {
  const c = chat.convs.find((x) => x.id === chat.conv);
  if (c) chat.seen[c.id] = c.last_id;
  if (chat.conv === "family" || !chat.convs.length) chat.seen.family = Math.max(chat.seen.family || 0, chat.last);
  updateChatDot(); renderConvs(); chatTitle();
}
// The red dot is for the family chat, where messages are for the parents. The other chats get a dot on their button.
function updateChatDot() {
  const fam = chat.convs.find((c) => c.id === "family");
  const unread = fam && fam.last_id > (chat.seen.family || 0) && !(chatOpen() && chat.conv === "family");
  $("#chatDot").textContent = unread ? "●" : "";
  document.body.classList.toggle("chat-unread", !!unread);
}
{
  const bar = $(".chathead");
  bar.tabIndex = 0; bar.setAttribute("role", "button");
  const toggle = () => {
    if (!wide.matches || route.page === "messages") return;
    const open = document.body.classList.toggle("chat-open");
    bar.setAttribute("aria-expanded", open);
    if (!open) return;
    chatSeen(); $("#chatLog").scrollTop = $("#chatLog").scrollHeight; if (chat.conv === "family") $("#chatForm").text.focus();
    loadChat().catch(() => {}); loadConvs().catch(() => {});
  };
  bar.onclick = (e) => { if (!e.target.closest("button")) toggle(); };
  bar.onkeydown = (e) => { if (e.target === bar && (e.key === "Enter" || e.key === " ")) { e.preventDefault(); toggle(); } };
}

async function loadConvs() {
  const r = await api("/api/parent/chats");
  const first = !chat.convs.length;
  chat.convs = r.convs;
  for (const c of r.convs) if (first || !(c.id in chat.seen)) chat.seen[c.id] = Math.max(chat.seen[c.id] || 0, c.last_id);   // old messages aren't new
  // A sound once per new message in a conversation that isn't open in front of the parent (any chat, not only Family).
  chat.told = chat.told || {};
  let news = false;
  for (const c of r.convs) {
    const told = c.id in chat.told ? chat.told[c.id] : chat.seen[c.id] || 0;
    if (c.last_id > told && !(chatOpen() && c.id === chat.conv && !document.hidden)) news = true;
    chat.told[c.id] = Math.max(told, c.last_id);
  }
  if (news && !first) chatSound();
  if (chatOpen()) { const c = r.convs.find((x) => x.id === chat.conv); if (c) chat.seen[c.id] = c.last_id; }
  renderConvs(); updateChatDot(); chatTitle();
}
const convName = (c) => (c.kind === "family" ? "Family" : c.kind === "kids" ? (c.named ? c.title : "Kids at home") : c.title);
// Messages: every chat, newest first, with its last line. The dot is something you haven't read.
function renderChatList() {
  const shared = chat.convs.reduce((n, c) => n + c.pictures + c.links, 0);
  const rows = chat.convs.filter((c) => c.count || c.active).sort((a, b) => (b.last_at || "").localeCompare(a.last_at || ""));
  const html = rows.map((c) => {
    const isNew = c.last_id > (chat.seen[c.id] || 0) && !(chatOpen() && c.id === chat.conv);
    return `<li><button type="button" class="${chatOpen() && c.id === chat.conv ? "on" : ""}" data-route="messages/${esc(c.id)}">
      <span class="avatar k-${c.kind}">${esc(convName(c).slice(0, 1))}</span>
      <span class="what"><b>${esc(convName(c))}</b>${c.flagged ? ` <span class="tagline bad">Flagged ${c.flagged}</span>` : ""}${c.active ? "" : ` <span class="tagline">Ended</span>`}
        <span class="muted line">${c.last ? `${esc(c.last.sender)}: ${esc((c.last.text || "Picture or video").slice(0, 80))}` : "No messages yet"}</span></span>
      <span class="val">${c.last_at ? esc(ago(c.last_at)) : ""}${isNew ? `<i class="new" title="New"></i>` : ""}</span></button></li>`;
  }).join("") + (shared ? `<li><button type="button" class="${chatOpen() && chat.conv === "shared" ? "on" : ""}" data-route="messages/shared"><span class="avatar k-shared">▣</span><span class="what"><b>Pictures and links</b><span class="muted line">Everything sent in any chat</span></span><span class="val">${shared}</span></button></li>` : "");
  if (renderChatList.last !== html) $("#chatList").innerHTML = renderChatList.last = html;
}
// The top of the open chat: its name, and "..." when there is something to do with it.
function drawChatHead() {
  const c = chat.convs.find((x) => x.id === chat.conv);
  $("#chatName").textContent = wide.matches && route.page !== "messages" ? "Chats" : chat.conv === "shared" ? "Pictures and links" : c ? convName(c) : "Family";
  $("#chatMore").hidden = !c || !chatActions(c).length;
}
function openConv(conv) {
  if (conv !== chat.conv) return switchConv(conv);
  chatSeen(); drawChatHead(); loadChat().catch(() => {});
}
function renderConvs() {
  renderChatList(); drawChatHead();
  const shown = chat.convs.filter((c) => c.kind === "family" || c.count || c.active);
  const shared = chat.convs.reduce((n, c) => n + c.pictures + c.links, 0);
  $("#chatConvs").innerHTML = shown.map((c) => {
    const isNew = c.last_id > (chat.seen[c.id] || 0) && c.id !== chat.conv;
    return `<button type="button" role="tab" data-conv="${esc(c.id)}" class="${c.id === chat.conv ? "on" : ""} ${isNew ? "dot" : ""} ${c.active ? "" : "off"}"
      aria-selected="${c.id === chat.conv}" title="${esc(c.who)}">${esc(convName(c))}${c.flagged ? `<span class="n" title="Flagged words">!${c.flagged}</span>` : ""}</button>`;
  }).join("") + (shared ? `<button type="button" role="tab" data-conv="shared" class="${chat.conv === "shared" ? "on" : ""}">Pictures &amp; links</button>` : "");
  document.querySelectorAll("[data-conv]").forEach((b) => (b.onclick = () => switchConv(b.dataset.conv)));
}
function switchConv(conv) {
  if (conv === chat.conv) return;
  if (route.page === "messages" && route.sub !== conv) return go(`messages/${conv}`);
  chat.conv = conv; chat.last = 0; chat.started = false;
  $("#chatLog").innerHTML = "";
  const c = chat.convs.find((x) => x.id === conv);
  const family = conv === "family", canWrite = family || !!(c && c.can_send);
  $("#chatForm").hidden = !canWrite;
  $("#chatNote").hidden = family;
  $("#chatNote").textContent = conv === "shared" ? "Every picture and link sent in any chat, newest first. Tap a picture to see it full size."
    : c && canWrite ? `${c.who}: ${(c.people || []).join(", ")}. You're in this group.`
    : c ? `${c.who}. You can read this chat; ${c.kind === "kids" ? "only the kids at home write in it" : c.kind === "group" ? `only ${(c.people || []).join(", ")} write in it` : "only the kid and the friend write in it"}.` : "";
  chatSeen();
  loadChat().catch(oops);
}

// Text with its links as links. Everything else is escaped.
function linked(text, links) {
  let out = "", at = 0;
  for (const l of links || []) {
    const i = text.indexOf(l, at);
    if (i < 0) continue;
    const href = /^https?:\/\//i.test(l) ? l : `https://${l}`;
    out += esc(text.slice(at, i)) + `<a href="${esc(href)}" target="_blank" rel="noopener noreferrer">${esc(l)}</a>`;
    at = i + l.length;
  }
  return out + esc(text.slice(at));
}
const picUrl = (id) => `/api/parent/chat/picture/${id}`;
const vidUrl = (id) => `/api/parent/chat/video/${id}`;
// A clip plays in place; its first frame shows until it is played.
const clipHtml = (m, pic, vid) => `<video controls playsinline preload="none" ${m.picture ? `poster="${pic}"` : ""} src="${vid}"></video>`;
function msgHtml(m) {
  const pic = m.video ? clipHtml(m, picUrl(m.id), vidUrl(m.id)) : m.picture ? `<a href="${picUrl(m.id)}" target="_blank"><img src="${picUrl(m.id)}" alt="Picture from ${esc(m.sender)}" loading="lazy"></a>` : "";
  const words = m.text ? (m.removed ? `<s>${linked(m.text, m.links)}</s>` : linked(m.text, m.links)) : "";
  const tools = [m.flagged ? `<span class="flag">Flagged words</span>` : "",
    m.held && !m.removed ? `<span class="flag">Held by the picture check: the kids can't see it</span><button type="button" data-release="${m.id}">Let it through</button>` : "",
    m.removed ? `<span>Removed by ${esc(m.removed_by)}. Hidden from the kids.</span>` : !m.mine ? `<button type="button" data-remove="${m.id}">Remove</button>` : ""].filter(Boolean).join("");
  return `<div class="msg ${m.mine ? "mine" : ""} ${m.kid_id ? "kid" : ""} ${m.friend ? "friend" : ""} ${m.removed ? "removed" : ""} ${m.flagged ? "flagged" : ""}" data-mid="${m.id}">
    ${m.mine ? "" : `<div class="who">${esc(m.sender)}${m.friend ? " (friend)" : m.relative ? " (family)" : ""}</div>`}<div class="bubble">${pic}${words}</div>
    <div class="when">${esc(new Date(m.at).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }))}</div>${tools ? `<div class="tools">${tools}</div>` : ""}</div>`;
}
function wireRemove(root, after = reloadChat) {
  root.querySelectorAll("[data-remove]").forEach((b) => (b.onclick = async () => {
    if (!await sheet({ title: "Remove this message?", text: "The kids (and the friend) will see that a parent removed it. You will still see it here.", ok: "Remove", kind: "bad" })) return;
    try { await api(`/api/parent/chat/${b.dataset.remove}`, { method: "DELETE" }); } catch (err) { return oops(err); }
    after();
  }));
}
function reloadChat() { chat.last = 0; chat.started = false; $("#chatLog").innerHTML = ""; loadChat().catch(oops); }

async function loadChat() {
  const log = $("#chatLog");
  if (chat.conv === "shared") {
    const items = await api("/api/parent/chat-shared");
    const title = (m) => (chat.convs.find((c) => c.id === m.conv) || {}).title || "";
    log.innerHTML = `<div class="shared">${items.map((m) => `<div class="item">
      ${m.video ? clipHtml(m, picUrl(m.id), vidUrl(m.id)) : m.picture ? `<a href="${picUrl(m.id)}" target="_blank"><img src="${picUrl(m.id)}" alt="" loading="lazy"></a>` : ""}
      <b>${esc(m.sender)}</b> <span class="muted">in ${esc(m.conv === "family" ? "Family" : title(m))}</span><br>
      ${m.removed ? "<s>" : ""}${linked(m.text, m.links)}${m.removed ? "</s> <span class='muted'>(removed)</span>" : ""}
      <div class="muted">${esc(new Date(m.at).toLocaleString([], { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" }))}</div></div>`).join("")
      || `<p class="muted">No pictures or links yet.</p>`}</div>`;
    return;
  }
  const conv = chat.conv;
  const msgs = await api(`/api/parent/chats/${encodeURIComponent(conv)}?after=${chat.last}`);
  if (conv !== chat.conv) return;   // switched while this was on its way
  if (!msgs.length) {
    if (!chat.started && !log.children.length) log.innerHTML = `<p class="muted">Nothing here yet.</p>`;
    chat.started = true;
    return;
  }
  if (!chat.started) log.innerHTML = "";
  const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 40;
  log.insertAdjacentHTML("beforeend", msgs.map(msgHtml).join(""));
  wireRemove(log);
  log.querySelectorAll("[data-release]").forEach((b) => (b.onclick = async () => {
    try { await api(`/api/parent/chat/${b.dataset.release}/release`, { method: "POST" }); } catch (err) { return oops(err); }
    reloadChat();
  }));
  if (atBottom || !chat.started) log.scrollTop = log.scrollHeight;
  chat.started = true;
  chat.last = msgs[msgs.length - 1].id;
  const c = chat.convs.find((x) => x.id === conv);
  if (c) c.last_id = Math.max(c.last_id, chat.last);
  if (chatOpen()) chatSeen();
}
$("#chatForm").onsubmit = async (e) => {
  e.preventDefault();
  const input = e.target.text;
  const text = input.value.trim();
  if (!text) return;
  input.value = "";
  try { await api("/api/parent/chat", { method: "POST", body: { text, conv: chat.conv } }); } catch (err) { input.value = text; oops(err); }
  loadChat().catch(() => {});
};
$("#chatPic").onchange = async (e) => {
  const file = e.target.files[0];
  e.target.value = "";
  if (!file) return;
  const text = $("#chatForm").text.value.trim();
  if (file.type.startsWith("video/")) {
    if (file.size > 100 * 1024 * 1024) return oops(new Error("That video is too big. Videos can be up to 30 seconds."));
    try {
      const r = await fetch(`/api/parent/chat/video?text=${encodeURIComponent(text)}&conv=${encodeURIComponent(chat.conv)}`, { method: "POST", credentials: "same-origin", body: file });
      if (!r.ok) throw new Error((await r.json().catch(() => ({}))).detail || r.statusText);
      $("#chatForm").text.value = "";
    } catch (err) { return oops(err); }
    return loadChat().catch(() => {});
  }
  if (file.size > 15 * 1024 * 1024) return oops(new Error("That picture is too big. Try a smaller one."));
  const data = await new Promise((ok, bad) => { const r = new FileReader(); r.onload = () => ok(r.result); r.onerror = bad; r.readAsDataURL(file); });
  try { await api("/api/parent/chat/picture", { method: "POST", body: { data, text, conv: chat.conv } }); $("#chatForm").text.value = ""; } catch (err) { return oops(err); }
  loadChat().catch(() => {});
};

// Chat rules (Settings).
async function loadChatSettings() {
  const [{ settings: c }, h] = await Promise.all([api("/api/parent/chats"), api("/api/parent/chat-held").catch(() => ({ check: "off: unknown" }))]);
  const check = h.check;
  const sw = (key, label, hint) => `<label class="switch"><input type="checkbox" data-chatset="${key}" ${c[key] ? "checked" : ""}>
      <span><b>${label}</b><small class="muted">${hint}</small></span></label>`;
  $("#chatSettings").innerHTML = `<div class="card chatset">
    <h2>Chat rules</h2>
    <p class="muted">The family chat is always on. You can read every chat in Messages.</p>
    ${sw("kids", "Kids at home chat with each other", "A chat just for the kids in the family. You can read it, but don't write in it.")}
    ${sw("friends", "Chat with invited friends", "Each friend with a link can type with that kid, from the same page as voice.")}
    ${sw("pictures", "Pictures", "Photos and screenshots. The hub strips hidden data such as where a photo was taken.")}
    <p class="muted check">Picture check: ${check === "on" ? "on. Pictures and videos from the kids and friends are checked for nudity on your own server; anything it flags waits for you on Home." : `off (${esc(check.replace(/^off: /, ""))}). Pictures arrive without a check.`}</p>
    ${sw("videos", "Videos", "Clips up to 30 seconds. The hub keeps a small copy without location data, on your own server.")}
    ${sw("links", "Links", "Web links in messages. On the kids' PCs a link opens in Chrome, under the same web rules.")}
  </div>`;
  document.querySelectorAll("[data-chatset]").forEach((x) => (x.onchange = async () => {
    try { await api("/api/parent/chat-settings", { method: "PUT", body: { [x.dataset.chatset]: x.checked } }); } catch (err) { x.checked = !x.checked; oops(err); }
  }));
}

let chatTick = 0;  // messages every 4 s with the chat open; the conversation list every 8 s (for the dots, the tab title and the sound)
setInterval(() => {
  if ($("#app").hidden) return;
  const open = chatOpen();
  if (open) loadChat().catch(() => {});
  if (++chatTick % 2 === 0) loadConvs().catch(() => {});
}, 4000);
