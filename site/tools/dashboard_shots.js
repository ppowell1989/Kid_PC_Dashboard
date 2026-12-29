// Called by dashboard_shots.py: node dashboard_shots.js <hub url> <out dir> <art dir>
const { chromium } = require("playwright"), fs = require("fs"), path = require("path");
// Picture name: the dashboard's own address for that page.
const PAGES = { home: "home", requests: "home", activity: "kid/theo/activity", screentime: "kid/theo/time", web: "kid/theo/web", pc: "kid/theo/pc", games: "games", messages: "messages/family", settings: "settings/chat" };
(async () => {
  const [url, out, art] = process.argv.slice(2), b = await chromium.launch();
  const shoot = async (kind, viewport) => {
    const c = await b.newContext({ viewport, timezoneId: "America/New_York", deviceScaleFactor: 2, isMobile: kind === "phone", hasTouch: kind === "phone" }), p = await c.newPage();
    await p.route(/steamstatic/, (r) => { const f = path.join(art, r.request().url().match(/apps\/(\d+)/)[1] + ".jpg"); fs.existsSync(f) ? r.fulfill({ path: f }) : r.abort(); });
    await p.goto(url); await p.waitForSelector("#login:not([hidden])"); await p.waitForTimeout(300);
    if (kind === "phone") await p.screenshot({ path: `${out}/phone-signin.png` });
    await p.fill("[name=name]", "Mom"); await p.fill("[name=password]", "demo"); await p.click("#loginForm button");
    await p.waitForSelector("#kids .kid");
    for (const [name, page] of Object.entries(PAGES)) {
      await p.evaluate((x) => { location.hash = x; scrollTo(0, 0); }, page); await p.waitForTimeout(1300);
      await p.screenshot({ path: `${out}/${kind}-${name}.png` });
    }
    await c.close();
  };
  await Promise.all([shoot("phone", { width: 390, height: 844 }), shoot("laptop", { width: 1440, height: 900 })]);
  await b.close();
})();
