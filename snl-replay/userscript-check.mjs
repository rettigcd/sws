// Checks scripts/SnlStandby.user.js against the replay server: runs it in Chrome the way Tampermonkey does (injected into every frame at document
// start), with its built-in Test profile, and lets it register once. Then asks the server for the notes and refusals of its field check
// (GET /__replay/checks): there must be none. The userscript's own calls (its direct RSVP and the calls after it) are checked by the same table as
// the page's, so a note means the userscript sends something the page does not (or leaves out something it does): fix the userscript.
// Run browser-check.mjs first: if the table itself does not match the page, its notes come first.
// After a direct RSVP the userscript must send both follow-up calls by itself (load-for-visitor with the attendee, then the log-interaction that
// makes vow.app send the confirmation email): if it does not say it did within 60 s, the check fails (the replay's calls are slow on purpose, and
// with --failures the first ones fail, so the userscript's retries are needed).
//
// Setup, once:  cd snl-replay && npm install          (playwright-core only; it uses the Chrome installed on this computer)
// Run:          dotnet run snl-replay/SnlReplay.cs -- --port 45244          (in another window; not with --failures)
//               node snl-replay/userscript-check.mjs [--port=45244] [--open-in=5] [--headed] [--chrome=PATH] [--userscript=FILE]
// --open-in:    the userscript asks the server to open the show this many seconds after it starts (its CONFIG.TEST_OPEN_IN_SECONDS, set here).
// The userscript runs only on its own list of replay ports (REPLAY_PORTS); the port given here is added to that list in the copy that is run.
// Only localhost is reached. Exit code: 0 = registered with no notes, 1 = notes (printed), 2 = it did not register (the reason is printed).
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';
import { parseArgs, log, sleep, server, launchLocalChrome, reportNotes } from './browser-common.mjs';

const opt = parseArgs(['port', 'open-in', 'headed', 'chrome', 'userscript'], 'userscript-check.mjs');
const port = String(opt.port ?? '45244');
const base = `http://localhost:${port}`;
const openIn = Number(opt['open-in'] ?? 5);
const userscript = opt.userscript ?? fileURLToPath(new URL('../scripts/SnlStandby.user.js', import.meta.url));

const framesOf = (context) => context.pages().flatMap((p) => p.frames());

let browser;
let exitCode = 2;
try {
	// the copy that runs: the test open time set, and this port added to the ports it runs on
	const source = fs.readFileSync(userscript, 'utf8')
		.replace(/TEST_OPEN_IN_SECONDS:\s*null/, `TEST_OPEN_IN_SECONDS: ${openIn}`)
		.replace(/const REPLAY_PORTS = \[/, `const REPLAY_PORTS = ['${port}', `);
	if (source.includes('TEST_OPEN_IN_SECONDS: null') || !source.includes(`const REPLAY_PORTS = ['${port}', `))
		throw new Error(`${userscript}: "TEST_OPEN_IN_SECONDS: null" or "const REPLAY_PORTS = [" not found (the userscript changed; update this check)`);
	await server(base, '/__replay/checks?clear=1');

	const chrome = await launchLocalChrome(opt);
	browser = chrome.browser;
	const context = chrome.context;
	await context.addInitScript({ content: source });
	const page = await context.newPage();
	page.on('pageerror', (e) => log(`page error: ${e.message.slice(0, 200)}`));
	// the userscript's own log lines about its direct RSVP, so the report shows which way it registered (and whether the follow-ups were sent)
	let directRsvp = false, followUpDone = false, followUpFailed = '';
	page.on('console', (m) => {
		const t = m.text();
		if (!/^\[SNL auto\].*direct RSVP/.test(t)) return;
		log(`userscript: ${t.slice(11, 260)}`);
		if (/direct RSVP follow-up 1 done/.test(t)) directRsvp = true;
		if (/direct RSVP follow-up 2 done/.test(t)) followUpDone = true;
		if (/direct RSVP follow-up failed/.test(t)) followUpFailed = t.slice(11, 260);
	});
	log(`userscript ${userscript}; opening ${base}/ (it opens the show in ${openIn} s)`);
	await page.goto(base + '/');

	// its banner (in whichever frame it runs) says how it went
	let accepted = false, last = '';
	const deadline = Date.now() + (openIn + 120) * 1000;
	while (!accepted) {
		if (Date.now() > deadline) throw new Error('the userscript did not register within the time limit');
		const texts = [];
		for (const frame of framesOf(context)) {
			const t = await frame.$eval('#snl-auto-banner', (el) => el.innerText).catch(() => '');
			if (t) texts.push(t.replace(/\s+/g, ' '));
		}
		const now = texts.join(' | ');
		if (now.replace(/\d/g, '') !== last.replace(/\d/g, '')) log(`banner: ${now.slice(0, 300)}`);   // the countdown changes every second
		last = now;
		if (/RSVP accepted/.test(now)) accepted = true;
		else if (/FULL|RSVP failed|Rate limited|Gave up|Not running|Error:|Stopping/.test(now)) throw new Error(`the userscript stopped: ${now.slice(0, 300)}`);
		else await sleep(500);
	}

	// after a direct RSVP: both follow-up calls, sent by the userscript itself (through the registration page, the page sends them)
	const viaPage = framesOf(context).some((f) => /\/event\/[^/]+\/journeys\/\d+/.test(f.url()));
	if (viaPage) log('it registered through the registration page, which sends the follow-up calls itself');
	else {
		for (let i = 0; i < 240 && !followUpDone && !followUpFailed; i++) await sleep(250);
		if (followUpFailed) throw new Error(`the follow-up calls after the direct RSVP failed: ${followUpFailed}`);
		if (!followUpDone) throw new Error(`direct RSVP: the log-interaction (the call that makes vow.app send the email) was not sent within 60 s` +
			(directRsvp ? '' : ' (follow-up 1, load-for-visitor, did not finish either)'));
		log('direct RSVP: both follow-up calls sent (load-for-visitor, log-interaction)');
	}
	await sleep(2500);   // the last answers
	exitCode = 0;
} catch (e) {
	log(`FAILED: ${e.message}`);
}
await browser?.close();

const notes = await reportNotes(base, "the userscript's calls (and the page's, if it went through the registration page)",
	'The userscript sends something the page does not, or leaves something out (or the field table is out of date: run browser-check.mjs)');
if (notes < 0) exitCode = 2;
else if (notes > 0 && exitCode === 0) exitCode = 1;
else if (exitCode === 0) console.log('\nNo notes: the userscript registered and sent what the page sends.');
process.exit(exitCode);
