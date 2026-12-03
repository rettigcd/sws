// Checks that the replay server's field check (SnlReplay.cs: RsvpShape and the others) still matches what the registration page really sends.
// It registers once through the REPLAYED site in Chrome, the way a person does it: the snlstandby page, the show list in its iframe, "Register Now",
// "BOOK STANDBY RESERVATION", the form (name, email, guests), SUBMIT. Every API call is made by the page's own code (the vow.app build in
// replay-data/), nothing by this script. Then it asks the server for the notes and refusals of its field check (GET /__replay/checks): there must be
// none, because the page is the reference the check is written from. Any note means the table in SnlReplay.cs (or replay-data/) is out of step with
// the page: fix the table, not the page.
// Run it after replay-data/ gets a new build (update_replay_from_fetched.py) and after changing the table. The scripts (VowTickets.cs,
// SnlStandby.user.js) are checked by the same table whenever they run against the replay server: their notes show on its console.
//
// Setup, once:  cd snl-replay && npm install          (playwright-core only; it uses the Chrome installed on this computer)
// Run:          dotnet run snl-replay/SnlReplay.cs -- --port 45244          (in another window; not with --failures)
//               node snl-replay/browser-check.mjs [--port=45244] [--open-in=5] [--show=live|dress] [--group-size=2] [--headed] [--chrome=PATH]
// --open-in:    the show opens this many seconds after the start (GET /__replay/open-in/N; it also gives the shows new ids and keys).
// --headed:     show the browser window.
// Only localhost is reached: every other request (fonts, analytics, the Pusher WebSocket) is blocked.
// Exit code: 0 = no notes (the table matches the page), 1 = notes (printed), 2 = the registration did not get through (the reason is printed).
import { chromium } from 'playwright-core';
import fs from 'node:fs';

const opt = {};
for (const a of process.argv.slice(2)) {
	const m = a.match(/^--([a-z-]+)(?:=(.*))?$/);
	if (!m || !['port', 'open-in', 'show', 'group-size', 'headed', 'chrome'].includes(m[1])) { console.error(`Unknown parameter: ${a} (see the top of browser-check.mjs)`); process.exit(2); }
	opt[m[1]] = m[2] ?? true;
}
const base = `http://localhost:${opt.port ?? '45244'}`;
const openIn = Number(opt['open-in'] ?? 5);
const showRe = (opt.show ?? 'live') === 'dress' ? /dress/i : /live/i;
const groupSize = Number(opt['group-size'] ?? 2);
const person = { first: 'Browser', last: 'Check', email: 'browser.check@example.com' };
// The page's elements, as SnlStandby.user.js finds them (its SEL).
const SEL = {
	card: 'article.nbc-card', cardTitle: '.nbc-card__title', cardRegisterLink: 'a.nbc-card__cta--register',
	landingButton: 'a.v-button[data-function="to"]', submitButton: 'a.v-button[data-function="rsvp_yes"]',
	input: '#VOW_custom_page_widget input.vow-glass-native-input',
	stepperButton: '#VOW_custom_page_widget .vow-glass-stepper-pill__btn', stepperCount: '#VOW_custom_page_widget .vow-glass-stepper-pill__count',
};

const t0 = Date.now();
const log = (s) => console.log(`${((Date.now() - t0) / 1000).toFixed(1).padStart(6)} s  ${s}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function server(path) {
	const r = await fetch(base + path).catch((e) => { throw new Error(`the replay server at ${base} does not answer (${e.cause?.code ?? e.message}); start it first`); });
	if (!r.ok) throw new Error(`${path}: HTTP ${r.status}`);
	return (r.headers.get('content-type') ?? '').includes('json') ? r.json() : r.text();
}

// Waits until fn() returns something truthy, every 250 ms, up to ms.
async function until(fn, ms, what) {
	const end = Date.now() + ms;
	for (;;) {
		const v = await fn().catch(() => null);
		if (v) return v;
		if (Date.now() > end) throw new Error(`${what}: nothing after ${ms / 1000} s`);
		await sleep(250);
	}
}

const allFrames = (context) => context.pages().flatMap((p) => p.frames());
const calls = [];          // what the page sent to the API: method, path, query names, body field names
let rsvpAttendeeLogged = false;
let browser;
let exitCode = 2;
try {
	log(`replay server: ${await server(`/__replay/open-in/${openIn}`)}`);
	await server('/__replay/checks?clear=1');

	const chrome = opt.chrome ?? ['C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', 'C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe']
		.find((f) => fs.existsSync(f));
	if (!chrome || !fs.existsSync(chrome)) throw new Error('Chrome not found; give its path with --chrome=PATH');
	browser = await chromium.launch({ executablePath: chrome, headless: !opt.headed });
	const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
	await context.route((url) => url.hostname !== 'localhost', (route) => route.abort());
	await context.routeWebSocket((url) => url.hostname !== 'localhost', (ws) => ws.close());
	context.on('request', (req) => {
		const u = new URL(req.url());
		if (u.hostname !== 'localhost' || !u.pathname.startsWith('/api/') || u.pathname.endsWith('/by-url/nbc/events')) return;
		let fields = '';
		const body = req.postData();
		if (body) { try { fields = Object.keys(JSON.parse(body)).join(', '); } catch { fields = '(not JSON)'; } }
		if (u.pathname.endsWith('/log-interaction') && /"attendee_id"/.test(body ?? '')) rsvpAttendeeLogged = true;
		const path = u.pathname.replace(/[0-9a-f]{8}-[0-9a-f-]{27}/, '{event}').replace(/journeys\/\d+/, 'journeys/{id}');
		calls.push(`${req.method().padEnd(4)} ${path}${u.search ? '  ?' + [...u.searchParams.keys()].join('&') : ''}${body ? `  {${fields}}` : ''}`);
	});
	const page = await context.newPage();
	page.on('pageerror', (e) => log(`page error: ${e.message.slice(0, 200)}`));

	// 1. the show list (in the iframe) until the show's "Register Now" link appears; the list page itself redraws only every 20 s
	await page.goto(base + '/');
	log(`opened ${base}/; waiting for the "Register Now" link (the show opens in ${openIn} s, the list redraws every 20 s)`);
	const listFrame = await until(async () => {
		for (const f of allFrames(context))
			if (await f.evaluate(([s, re]) => [...document.querySelectorAll(s.card)].some((c) => new RegExp(re, 'i').test(c.querySelector(s.cardTitle)?.textContent ?? '')
				&& c.querySelector(s.cardRegisterLink)), [SEL, showRe.source]).catch(() => false)) return f;
		return null;
	}, (openIn + 60) * 1000, 'the "Register Now" link');
	await listFrame.evaluate(([s, re]) => [...document.querySelectorAll(s.card)].find((c) => new RegExp(re, 'i').test(c.querySelector(s.cardTitle)?.textContent ?? ''))
		.querySelector(s.cardRegisterLink).click(), [SEL, showRe.source]);
	log('clicked "Register Now"');

	// 2. the registration page (wherever the link opened it), its landing page, the form
	const reg = await until(async () => allFrames(context).find((f) => /\/event\/[0-9a-f-]{36}\/journeys\/\d+/.test(f.url())), 20000, 'the registration page');
	log(`registration page: ${new URL(reg.url()).pathname}${new URL(reg.url()).search}`);
	const clickVowButton = (sel) => reg.evaluate((s) => {
		const a = document.querySelector(s);
		(a.querySelector('strong span') || a.querySelector('span') || a.firstElementChild || a).click();
	}, sel);
	await reg.waitForSelector(`${SEL.landingButton}, ${SEL.input}`, { timeout: 40000 });
	if (!(await reg.$(SEL.input))) { await clickVowButton(SEL.landingButton); log('clicked "BOOK STANDBY RESERVATION"'); }
	await reg.waitForFunction((s) => document.querySelectorAll(s).length >= 3, SEL.input, { timeout: 40000 });

	// the three inputs by their labels ("First Name*", ...), else in document order
	const order = await reg.evaluate((s) => {
		const inputs = [...document.querySelectorAll(s)];
		const at = (word) => inputs.findIndex((i) => (i.previousElementSibling?.textContent ?? '').toLowerCase().includes(word));
		const found = [at('first'), at('last'), at('email')];
		return found.every((i) => i >= 0) ? found : [0, 1, 2];
	}, SEL.input);
	const inputs = reg.locator(SEL.input);
	await inputs.nth(order[0]).fill(person.first);
	await inputs.nth(order[1]).fill(person.last);
	await inputs.nth(order[2]).fill(person.email);
	const count = async () => parseInt(await reg.locator(SEL.stepperCount).textContent(), 10);
	for (let i = 0; i < 6 && (await count()) !== groupSize; i++) await reg.locator(SEL.stepperButton).nth((await count()) < groupSize ? 1 : 0).click();
	if ((await count()) !== groupSize) throw new Error(`the guest count shows ${await count()}, wanted ${groupSize}`);
	log(`filled in: ${person.first} ${person.last}, ${person.email}, ${groupSize} guest(s) in total`);

	// 3. SUBMIT, the answer, then the calls the page makes after it (the journey reloaded, the log-interaction with the new attendee)
	const answer = reg.page().waitForResponse((r) => r.url().includes('/attendees/rsvp'), { timeout: 60000 });
	await clickVowButton(SEL.submitButton);
	log('clicked SUBMIT');
	const rsvp = await answer;
	log(`RSVP answered ${rsvp.status()}`);
	if (rsvp.status() !== 200) throw new Error(`the RSVP was answered ${rsvp.status()}: ${(await rsvp.text()).slice(0, 200)}`);
	await until(async () => rsvpAttendeeLogged, 30000, 'the log-interaction with the new attendee').catch((e) => log(e.message));
	await sleep(1500);   // its answer
	exitCode = 0;
} catch (e) {
	log(`FAILED: ${e.message}`);
}
await browser?.close();

console.log('\nWhat the page sent to the API (field names only):');
for (const c of calls) console.log(`  ${c}`);
let notes = [];
try { notes = (await server('/__replay/checks')).notes; } catch (e) { console.log(`\nCould not read the notes: ${e.message}`); exitCode = 2; }
if (notes.length) {
	console.log(`\nThe replay server noted ${notes.length} thing(s) about the page's calls. The field check in SnlReplay.cs (or replay-data/) does not match the page:`);
	for (const n of notes) console.log(`  ${n}`);
	if (exitCode === 0) exitCode = 1;
} else if (exitCode === 0) console.log('\nNo notes: the replay server\'s field check matches what the page sends.');
process.exit(exitCode);
