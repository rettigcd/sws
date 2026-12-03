// Shared by browser-check.mjs and userscript-check.mjs: their command line, the replay server's test control, and a Chrome that reaches only localhost.
import { chromium } from 'playwright-core';
import fs from 'node:fs';

/** --name=value / --flag parameters; anything not in allowed stops the run (exit 2). */
export function parseArgs(allowed, file) {
	const opt = {};
	for (const a of process.argv.slice(2)) {
		const m = a.match(/^--([a-z-]+)(?:=(.*))?$/);
		if (!m || !allowed.includes(m[1])) { console.error(`Unknown parameter: ${a} (see the top of ${file})`); process.exit(2); }
		opt[m[1]] = m[2] ?? true;
	}
	return opt;
}

const t0 = Date.now();
export const log = (s) => console.log(`${((Date.now() - t0) / 1000).toFixed(1).padStart(6)} s  ${s}`);
export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** A GET of the replay server's test control (/__replay/...): JSON or text. */
export async function server(base, path) {
	const r = await fetch(base + path).catch((e) => { throw new Error(`the replay server at ${base} does not answer (${e.cause?.code ?? e.message}); start it first`); });
	if (!r.ok) throw new Error(`${path}: HTTP ${r.status}`);
	return (r.headers.get('content-type') ?? '').includes('json') ? r.json() : r.text();
}

/** The installed Chrome (or --chrome=PATH), headless unless --headed. Every request and WebSocket to anything but localhost is blocked. */
export async function launchLocalChrome(opt) {
	const chrome = opt.chrome ?? ['C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', 'C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe']
		.find((f) => fs.existsSync(f));
	if (!chrome || !fs.existsSync(chrome)) throw new Error('Chrome not found; give its path with --chrome=PATH');
	const browser = await chromium.launch({ executablePath: chrome, headless: !opt.headed });
	const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
	await context.route((url) => url.hostname !== 'localhost', (route) => route.abort());
	await context.routeWebSocket((url) => url.hostname !== 'localhost', (ws) => ws.close());
	return { browser, context };
}

/** Prints the server's field-check notes; returns how many there were (or -1 if they could not be read). */
export async function reportNotes(base, who, fixWhat) {
	let notes;
	try { notes = (await server(base, '/__replay/checks')).notes; } catch (e) { console.log(`\nCould not read the notes: ${e.message}`); return -1; }
	if (notes.length) {
		console.log(`\nThe replay server noted ${notes.length} thing(s) about ${who}. ${fixWhat}:`);
		for (const n of notes) console.log(`  ${n}`);
	}
	return notes.length;
}
