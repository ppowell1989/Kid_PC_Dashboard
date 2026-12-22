// Called by dashboard_shots.py: node dashboard_shots.js <hub url> <out dir> <art dir>
const { chromium } = require("playwright"), fs = require("fs"), path = require("path");
(async () => {
  const [url, out, art] = process.argv.slice(2), b = await chromium.launch();
  const shoot = async (kind, viewport, tabs) => {
    const c = await b.newContext({ viewport, timezoneId: "America/New_York", deviceScaleFactor: 2, isMobile: kind === "phone", hasTouch: kind === "phone" }), p = await c.newPage();
    await p.route(/steamstatic/, (r) => { const f = path.join(art, r.request().url().match(/apps\/(\d+)/)[1] + ".jpg"); fs.existsSync(f) ? r.fulfill({ path: f }) : r.abort(); });
    await p.goto(url); await p.waitForSelector("#login:not([hidden])"); await p.waitForTimeout(300);
    if (kind === "phone") await p.screenshot({ path: `${out}/phone-signin.png` });
    await p.fill("[name=name]", "Mom"); await p.fill("[name=password]", "demo"); await p.click("#loginForm button");
    await p.waitForSelector("#kids .kid");
    for (const t of tabs) {
      await p.evaluate((x) => go(x), t); await p.waitForTimeout(1300);
      await p.screenshot({ path: `${out}/${kind}-${t}.png` });
    }
    await c.close();
  };
  const all = ["home", "requests", "activity", "screentime", "games", "web", "messages", "family"];
  await Promise.all([shoot("phone", { width: 390, height: 844 }, all), shoot("laptop", { width: 1440, height: 900 }, all)]);
  await b.close();
})();
