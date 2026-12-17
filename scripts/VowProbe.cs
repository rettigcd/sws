#:property PublishAot=false
// Checks before a show whether vow.app changed the code that VowTickets.cs and SnlStandby.user.js copy. On 2026-12-03 the registration page
// started sending an access key; its code was deployed on Tuesday 2026-12-01, two days before the open, and nothing looked. Run this on the
// Tuesday or Wednesday before a show, and again on Thursday around 09:30.
//
// Run:      dotnet run scripts/VowProbe.cs [-- [--accept] [--test-replay] [--full] [--from=DIR] [--out=DIR] [--baseline=FILE] [--help]]
// THE WEEKLY ROUTINE (all of it starts with the one command above):
//   - "No changes": nothing to do.
//   - New code: it is downloaded and tested at once in the replay server (step 4 below), and NEXT STEPS are printed: fix what the report points
//     at, run it again to re-test, and when everything passes run it with --accept (new baseline + the new build into snl-replay/replay-data/), commit.
// What it does:
//   1. Quick look (3 small files): go.vow.app's build id (/_nuxt/builds/latest.json, the Nuxt 3 registration app), the script names of
//      pro.vow.app/public/nbc (the show list page, Nuxt 2: new names = new code), and the iframe of snlstandby.nbcuni.com. Plus the show list
//      API (api.vow.app/api/v2/public/by-url/nbc/events): the field names of its events.
//   2. If a build changed (or with --full): downloads the whole build (the page, then every /_nuxt/ file the page and the scripts load), and
//      pulls "facts" out of the code: the API endpoints with their methods, the arguments of the calls we copy (journey.load,
//      journey.logInteraction, attendee.rsvp: which fields go into the query or body), the address parameters the page reads (query.key ...),
//      the request headers it sets, the page's runtime config (API host, Pusher key and cluster ...). Minified names change with every build,
//      so facts are names of fields, paths and settings, not code.
//   3. Compares the facts with the baseline (scripts/VowProbe.baseline.json, tracked by git) and prints what was added (+) and removed (-).
//      The downloaded files are kept in saz/vow/probe/<date_time>/ (git-ignored), laid out like saz/vow/snl_dec_03/fetched/, so
//      snl-replay/update_replay_from_fetched.py can put them into the replay server (it takes --fetched=<that folder>).
//   4. If the build changed (until --accept), or with --test-replay: the REPLAY TEST (class ReplayTest). A copy of snl-replay/replay-data/ (in
//      <download>/replay-test/) gets the new build, a replay server runs on that copy on a free port, then snl-replay/browser-check.mjs drives the
//      new page in Chrome (its calls must match the replay's field table in SnlReplay.cs), snl-replay/userscript-check.mjs runs SnlStandby.user.js
//      in Chrome and VowTickets.cs runs in every mode (each must register with no notes). The real replay-data/ is not touched. Needs python, node and Chrome; npm install for browser-check.mjs is done if needed.
// --full:   download and compare the code even when the build ids are the same as the baseline's.
// --test-replay: download the code and run the replay test even when nothing changed (to check that the setup works).
// --accept: after comparing, make what was found the new baseline, and put the downloaded build into snl-replay/replay-data/ (do it once the change
//           is understood and the scripts are fixed; then commit both).
// --from=DIR: read the files from DIR (laid out like saz/vow/snl_dec_03/fetched/) instead of the web. The show list API is not checked.
// --out=DIR: where to keep the downloaded files (default saz/vow/probe/<yyyy-MM-dd_HHmmss>). Nothing is kept with --from or after a quick look.
// --baseline=FILE: compare with FILE instead of scripts/VowProbe.baseline.json. If the file does not exist, it is created from this run.
// Exit code: 0 = nothing changed and the replay test (if run) passed, or --accept, or baseline created; 1 = something changed or the replay test
//           found problems; 2 = error.
// Show list fields: an event has different fields depending on its status (register_url only once open), so only NEW field names are reported;
//           the baseline keeps every name ever seen.
// Every request is a plain GET of a public file or the public show list, with a browser User-Agent (Cloudflare refuses others with 403).
// Nothing is sent to the registration API (no journey load, no RSVP, no log-interaction).

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string? from = null, outDir = null;
bool accept = false, full = false, testReplay = false;
string baselinePath = Path.Combine(Site.RepoRoot(), "scripts", "VowProbe.baseline.json");
foreach (var a in args) {
	if (a is "--help" or "-h" or "/?") { Console.WriteLine("Usage: dotnet run scripts/VowProbe.cs -- [--accept] [--test-replay] [--full] [--from=DIR] [--out=DIR] [--baseline=FILE]   (details at the top of the file)"); return 0; }
	else if (a.StartsWith("--from=")) from = Path.GetFullPath(a["--from=".Length..]);
	else if (a.StartsWith("--out=")) outDir = Path.GetFullPath(a["--out=".Length..]);
	else if (a.StartsWith("--baseline=")) baselinePath = Path.GetFullPath(a["--baseline=".Length..]);
	else if (a == "--accept") accept = true;
	else if (a == "--full") full = true;
	else if (a == "--test-replay") { testReplay = true; full = true; }
	else { Out.Line($"Unknown parameter: {a} (see --help)", ConsoleColor.Red); return 2; }
}

try {
	var started = DateTime.Now;
	Out.Line($"VowProbe {started:yyyy-MM-dd HH:mm:ss}, reading {(from ?? "the live sites")}");
	var baseline = File.Exists(baselinePath) ? Fingerprint.Load(baselinePath) : null;
	Out.Line(baseline == null ? $"No baseline yet ({baselinePath}): this run creates it." : $"Baseline: {baselinePath} (taken {baseline.TakenAt}, {baseline.Source})");
	var site = new SiteReader(from);
	var now = new Fingerprint { TakenAt = started.ToString("yyyy-MM-dd HH:mm"), Source = from ?? "live" };

	// 1. quick look
	var latest = JsonNode.Parse(await site.Text(Site.Go, "/_nuxt/builds/latest.json"))!;
	string buildId = (string)latest["id"]!;
	var builtAt = DateTimeOffset.FromUnixTimeMilliseconds((long)latest["timestamp"]!).ToLocalTime();
	now.Add(Cat.Builds, $"{Site.Go} build {buildId} (built {builtAt:yyyy-MM-dd HH:mm})");
	var proPage = await site.Text(Site.Pro, "/public/nbc");
	var proScripts = Regex.Matches(proPage, "<script[^>]*src=\"(/_nuxt/[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
	if (proScripts.Count == 0) throw new Exception($"no scripts found in {Site.Pro}/public/nbc");
	now.Add(Cat.Builds, $"{Site.Pro} scripts {string.Join(" ", proScripts.Select(Path.GetFileName))}");
	var standby = await site.Text(Site.Standby, "/");
	foreach (Match m in Regex.Matches(standby, "<iframe[^>]*src=\"([^\"]+)\"")) now.Add(Cat.Standby, $"iframe {m.Groups[1].Value}");
	if (!now.Has(Cat.Standby)) now.Add(Cat.Standby, "(no iframe)");

	var notes = new List<string>();
	var list = from == null ? await site.ShowList() : null;
	if (list == null) { now.Copy(Cat.ShowList, baseline); notes.Add("Show list API: not checked (--from)."); }
	else {
		var events = list["events"] as JsonArray;
		foreach (var key in list.AsObject().Select(p => p.Key)) now.Add(Cat.ShowList, $"list.{key}");
		foreach (var ev in events ?? []) foreach (var p in ev!.AsObject()) now.Add(Cat.ShowList, $"event.{p.Key}");
		var statuses = (events ?? []).Select(e => (string?)e!["status"]).Distinct();
		notes.Add($"Show list API: {events?.Count ?? 0} event(s){(events?.Count > 0 ? $", status {string.Join("/", statuses)}" : "")}.");
	}

	bool buildsSame = baseline != null && baseline.Same(now, Cat.Builds) && baseline.Same(now, Cat.Standby);
	bool readCode = full || !buildsSame;
	if (!readCode) {
		foreach (var c in Cat.FromCode) now.Copy(c, baseline);
		notes.Add("Builds unchanged, so the code was not downloaded (use --full to read it anyway).");
	} else {
		// 2. the whole build
		var goPage = await site.Text(Site.Go, "/");
		var gotBuild = Regex.Match(goPage, "buildId:\"([^\"]+)\"").Groups[1].Value;
		if (gotBuild != buildId) notes.Add($"WARNING: {Site.Go}/ has build {gotBuild}, latest.json says {buildId} (deploy in progress?).");
		await site.Get(Site.Go, $"/_nuxt/builds/meta/{buildId}.json", required: false);
		var goFiles = await site.Crawl(Site.Go, goPage);
		var proFiles = new List<(string path, string text)>();
		foreach (var path in proScripts) proFiles.Add((path, await site.Text(Site.Pro, path)));
		notes.Add($"Read {goFiles.Count} files of {Site.Go} and {proFiles.Count} of {Site.Pro}" +
			(site.Missing.Count > 0 ? $"; {site.Missing.Count} not found: {string.Join(", ", site.Missing)}." : "."));
		Code.Facts(now, Site.Go, goFiles.Where(f => f.path.EndsWith(".js")).Select(f => f.text));
		Code.Facts(now, Site.Pro, proFiles.Select(f => f.text));
		Code.PageConfig(now, goPage);
		if (from == null) {
			outDir ??= Path.Combine(Site.RepoRoot(), "saz", "vow", "probe", started.ToString("yyyy-MM-dd_HHmmss"));
			site.Save(outDir);
			notes.Add($"Files kept in {outDir}");
		}
	}

	// 3. compare
	foreach (var n in notes) Out.Line(n, n.StartsWith("WARNING") ? ConsoleColor.Yellow : null);
	Out.Line("");
	int changes = 0;
	var report = new StringBuilder();
	if (baseline == null) {
		Out.Line($"Baseline created with {now.Facts.Values.Sum(v => v.Count)} facts.", ConsoleColor.Green);
		now.Save(baselinePath);
		return 0;
	}
	foreach (var cat in Cat.Order) {
		var was = baseline.Get(cat); var isNow = now.Get(cat);
		var added = isNow.Except(was).ToList();
		var removed = cat == Cat.ShowList ? [] : was.Except(isNow).ToList();
		if (added.Count + removed.Count == 0) continue;
		changes += added.Count + removed.Count;
		Out.Line($"{cat}{(Cat.Important.Contains(cat) ? "   <-- check VowTickets.cs / SnlStandby.user.js" : "")}", ConsoleColor.Yellow);
		report.AppendLine(cat);
		foreach (var l in removed) { Out.Line($"  - {l}", ConsoleColor.Red); report.AppendLine($"  - {l}"); }
		foreach (var l in added) { Out.Line($"  + {l}", ConsoleColor.Green); report.AppendLine($"  + {l}"); }
	}
	if (outDir != null && Directory.Exists(outDir)) {
		File.WriteAllText(Path.Combine(outDir, "report.txt"), changes == 0 ? "No changes.\r\n" : report.ToString());
		now.Save(Path.Combine(outDir, "fingerprint.json"));
	}
	if (changes == 0) Out.Line($"No changes since the baseline of {baseline.TakenAt}.", ConsoleColor.Green);
	else Out.Line($"{changes} change(s) since the baseline of {baseline.TakenAt}.", ConsoleColor.Magenta);

	// 4. new code: test the new build in the replay server (a copy of replay-data), with the browser and with VowTickets
	bool newCode = !buildsSame;
	bool saved = outDir != null && Directory.Exists(outDir);
	bool replayOk = true;
	if (saved && (testReplay || (newCode && !accept)))
		replayOk = await ReplayTest.RunAsync(outDir!);

	if (accept) {
		foreach (var l in baseline.Get(Cat.ShowList)) now.Add(Cat.ShowList, l);   // keep every field name ever seen
		now.Save(baselinePath);
		Out.Line($"Baseline updated: {baselinePath}", ConsoleColor.Green);
		if (saved && newCode) await ReplayTest.ApplyAsync(outDir!);
	}
	else if (changes > 0 || !replayOk) {
		Out.Line("");
		Out.Line("NEXT STEPS", ConsoleColor.Magenta);
		Out.Line($"  1. Fix what the report above points at: the scripts (scripts/VowTickets.cs, scripts/SnlStandby.user.js) and, if the browser check had");
		Out.Line($"     notes, the field table in snl-replay/SnlReplay.cs. The new site files are in {outDir ?? "(not downloaded)"}.");
		Out.Line($"     (With an AI: give it this output and that folder.) Then run this again to re-test; it tests until you accept.");
		Out.Line($"  2. When everything passes: dotnet run scripts/VowProbe.cs -- --accept");
		Out.Line($"     That makes this the new baseline and puts the new build into snl-replay/replay-data/. Then commit.");
	}
	return accept || (changes == 0 && replayOk) ? 0 : 1;
} catch (Exception ex) {
	Out.Line($"FAILED: {ex.Message}", ConsoleColor.Red);
	return 2;
}


/// <summary>Tests a downloaded build in the replay server, without touching snl-replay/replay-data/: a copy of it gets the new build
/// (update_replay_from_fetched.py), a replay server runs on that copy, then snl-replay/browser-check.mjs (the page's own calls against the
/// replay's field table), snl-replay/userscript-check.mjs (SnlStandby.user.js's calls) and VowTickets.cs in every mode (the script's calls). The programs' output goes to files in &lt;download&gt;/replay-test/.</summary>
static class ReplayTest {
	static readonly string Repo = Site.RepoRoot();
	static readonly string[] Modes = ["min", "partial", "full", "fast"];

	public static async Task<bool> RunAsync(string download) {
		string work = Path.Combine(download, "replay-test");
		Out.Line("");
		Out.Line($"REPLAY TEST of the new build (everything runs on this computer; the output of each program is in {work})", ConsoleColor.Cyan);
		if (Directory.Exists(work)) Directory.Delete(work, true);
		string data = Path.Combine(work, "replay-data");
		CopyFolder(Path.Combine(Repo, "snl-replay", "replay-data"), data);
		var (code, output) = await Run("python", ["-I", Path.Combine(Repo, "snl-replay", "update_replay_from_fetched.py"), "--fetched", download, "--out", data],
			work, "update-replay-data", TimeSpan.FromMinutes(2));
		if (code != 0) { Out.Line($"  Could not put the new build into the replay copy: {Last(output)}", ConsoleColor.Red); return false; }
		Out.Line("  replay copy updated to the new build");

		if (!Directory.Exists(Path.Combine(Repo, "snl-replay", "node_modules", "playwright-core"))) {
			Out.Line("  installing playwright-core for the browser check (once)...");
			(code, output) = await Run("cmd.exe", ["/c", "npm", "install", "--no-audit", "--no-fund"], Path.Combine(Repo, "snl-replay"), "npm-install", TimeSpan.FromMinutes(5));
			if (code != 0) { Out.Line($"  npm install failed: {Last(output)}", ConsoleColor.Red); return false; }
		}

		int port = FreePort();
		using var server = Start("dotnet", ["run", Path.Combine(Repo, "snl-replay", "SnlReplay.cs"), "--", "--port", port.ToString(), "--no-load"], work, "replay-server");
		bool ok = true;
		try {
			using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
			if (!await WaitForServer(http, server, TimeSpan.FromMinutes(3))) { Out.Line("  the replay server did not start (see replay-server.txt)", ConsoleColor.Red); return false; }
			Out.Line($"  replay server running on port {port}");

			// the page itself: its calls must get no notes, or the field table in SnlReplay.cs is out of date
			(code, output) = await Run("node", [Path.Combine(Repo, "snl-replay", "browser-check.mjs"), $"--port={port}", "--open-in=3"], work, "browser-check", TimeSpan.FromMinutes(4));
			Out.Line(code switch {
				0 => "  Browser check: OK. The page sends what the replay's field table expects.",
				1 => "  Browser check: NOTES. The page's calls do not match the field table in snl-replay/SnlReplay.cs (update the table):",
				_ => "  Browser check: FAILED. The page could not be driven through the registration (its buttons or form changed?",
			}, code == 0 ? ConsoleColor.Green : ConsoleColor.Red);
			if (code == 2) Out.Line("     SnlStandby.user.js finds them the same way, so it is likely broken too):", ConsoleColor.Red);
			if (code != 0) foreach (var l in output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0)) Out.Line($"     {l}");
			ok &= code == 0;

			// the userscript in Chrome (its own direct RSVP and the calls after it): must register with no notes
			(code, output) = await Run("node", [Path.Combine(Repo, "snl-replay", "userscript-check.mjs"), $"--port={port}", "--open-in=3"], work, "userscript-check", TimeSpan.FromMinutes(4));
			Out.Line(code switch {
				0 => "  SnlStandby.user.js: registered, no notes.",
				1 => "  SnlStandby.user.js: NOTES. It sends something the page does not, or leaves something out (fix scripts/SnlStandby.user.js):",
				_ => "  SnlStandby.user.js: DID NOT REGISTER:",
			}, code == 0 ? ConsoleColor.Green : ConsoleColor.Red);
			if (code != 0) foreach (var l in output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0)) Out.Line($"     {l}");
			ok &= code == 0;

			// the script: every mode must register with no notes and no refusals
			string profiles = Path.Combine(work, "test-profiles.json");
			File.WriteAllText(profiles, """{ "test": { "Show": "Live", "FirstName": "Test", "LastName": "Person", "Email": "test@example.com", "GroupSize": 2 } }""");
			foreach (var mode in Modes) {
				await http.GetStringAsync("/__replay/checks?clear=1");
				(code, output) = await Run("dotnet", ["run", Path.Combine(Repo, "scripts", "VowTickets.cs"), "--", $"--profiles={profiles}", "--config=test", $"--mode={mode}",
					$"--replay={port}", "--open-in=2"], work, $"vowtickets-{mode}", TimeSpan.FromMinutes(3));
				var notes = JsonNode.Parse(await http.GetStringAsync("/__replay/checks"))!["notes"]!.AsArray().Select(n => (string)n!).ToList();
				bool registered = output.Contains("REGISTERED");
				bool good = code == 0 && registered && notes.Count == 0;
				Out.Line($"  VowTickets --mode={mode}: {(registered ? "registered" : "DID NOT REGISTER")}, {(notes.Count == 0 ? "no notes" : $"{notes.Count} note(s)")}",
					good ? ConsoleColor.Green : ConsoleColor.Red);
				foreach (var n in notes) Out.Line($"     {n}");
				if (!registered) Out.Line($"     {Last(output)}");
				ok &= good;
			}
		} finally {
			try { server.Kill(entireProcessTree: true); } catch (Exception) { }
		}
		Out.Line(ok ? "REPLAY TEST PASSED" : "REPLAY TEST FOUND PROBLEMS", ok ? ConsoleColor.Green : ConsoleColor.Red);
		return ok;
	}

	/// <summary>--accept: the downloaded build goes into snl-replay/replay-data/ itself.</summary>
	public static async Task ApplyAsync(string download) {
		var (code, output) = await Run("python", ["-I", Path.Combine(Repo, "snl-replay", "update_replay_from_fetched.py"), "--fetched", download],
			download, "update-replay-data-accepted", TimeSpan.FromMinutes(2));
		if (code == 0) Out.Line("snl-replay/replay-data/ now has the new build. Commit it together with scripts/VowProbe.baseline.json.", ConsoleColor.Green);
		else Out.Line($"Could not put the new build into snl-replay/replay-data/: {Last(output)}", ConsoleColor.Red);
	}

	static string Last(string output) => output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "(no output)";

	static int FreePort() {
		var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
		l.Start();
		int port = ((IPEndPoint)l.LocalEndpoint).Port;
		l.Stop();
		return port;
	}

	static async Task<bool> WaitForServer(HttpClient http, System.Diagnostics.Process server, TimeSpan limit) {
		var end = DateTime.Now + limit;
		while (DateTime.Now < end && !server.HasExited) {
			try { await http.GetStringAsync("/__replay/checks"); return true; } catch (HttpRequestException) { }
			await Task.Delay(1000);
		}
		return false;
	}

	static void CopyFolder(string from, string to) {
		foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
		Directory.CreateDirectory(to);
		foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
	}

	/// <summary>Starts a program whose output goes to &lt;cwd&gt;/&lt;name&gt;.txt.</summary>
	static System.Diagnostics.Process Start(string exe, IEnumerable<string> args, string cwd, string name) {
		var psi = new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
		foreach (var a in args) psi.ArgumentList.Add(a);
		Directory.CreateDirectory(cwd);
		var file = new StreamWriter(Path.Combine(cwd, name + ".txt")) { AutoFlush = true };
		var p = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
		p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (file) file.WriteLine(e.Data); };
		p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (file) file.WriteLine(e.Data); };
		p.Exited += (_, _) => { p.WaitForExit(); lock (file) file.Dispose(); };
		p.Start();
		p.BeginOutputReadLine();
		p.BeginErrorReadLine();
		return p;
	}

	/// <summary>Runs a program to the end (killed after limit); its output also goes to &lt;cwd&gt;/&lt;name&gt;.txt.</summary>
	static async Task<(int code, string output)> Run(string exe, IEnumerable<string> args, string cwd, string name, TimeSpan limit) {
		var psi = new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
		foreach (var a in args) psi.ArgumentList.Add(a);
		Directory.CreateDirectory(cwd);
		using var p = System.Diagnostics.Process.Start(psi)!;
		var stdout = p.StandardOutput.ReadToEndAsync();
		var stderr = p.StandardError.ReadToEndAsync();
		using var cancel = new CancellationTokenSource(limit);
		try { await p.WaitForExitAsync(cancel.Token); }
		catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch (Exception) { } }
		string output = (await stdout) + (await stderr);
		File.WriteAllText(Path.Combine(cwd, name + ".txt"), output);
		return (p.HasExited && !cancel.IsCancellationRequested ? p.ExitCode : -1, output);
	}
}


static class Site {
	public const string Go = "go.vow.app", Pro = "pro.vow.app", Standby = "snlstandby.nbcuni.com", Api = "api.vow.app";
	public const string ShowListPath = "/api/v2/public/by-url/nbc/events";
	// Same browser as VowTickets.cs (Vow.UserAgent): Cloudflare in front of vow.app refuses a script's default User-Agent.
	public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36";
	public static string RepoRoot([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, ".."));

	/// <summary>The file name a served path has in a folder laid out like saz/vow/snl_dec_03/fetched/ (see update_replay_from_fetched.py).</summary>
	public static string LocalName(string host, string path) => (host, path) switch {
		(Standby, "/") => "index.html",
		(Pro, "/public/nbc") => "public_nbc.html",
		(Go, "/") => "registration_page.html",
		(Go, "/_nuxt/builds/latest.json") => "builds_latest.json",
		(Go, _) when path.StartsWith("/_nuxt/builds/meta/") => "builds_meta_" + path["/_nuxt/builds/meta/".Length..],
		(_, _) when path.StartsWith("/_nuxt/") => path["/_nuxt/".Length..],
		_ => throw new ArgumentException($"no local name for {host}{path}"),
	};
}


/// <summary>Reads files from the live sites or from a folder, and keeps what it read (to save it).</summary>
sealed class SiteReader(string? folder) {
	readonly HttpClient http = MakeClient();
	readonly Dictionary<(string host, string path), byte[]> read = [];
	public List<string> Missing { get; } = [];

	static HttpClient MakeClient() {
		var h = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
		h.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Site.UserAgent);
		h.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
		return h;
	}

	public async Task<byte[]?> Get(string host, string path, bool required = true) {
		if (read.TryGetValue((host, path), out var have)) return have;
		byte[]? data = null;
		if (folder != null) {
			var f = Path.Combine(folder, host, Site.LocalName(host, path));
			if (File.Exists(f)) data = await File.ReadAllBytesAsync(f);
		} else {
			using var resp = await http.GetAsync($"https://{host}{path}");
			if (resp.IsSuccessStatusCode) data = await resp.Content.ReadAsByteArrayAsync();
			else if (resp.StatusCode != HttpStatusCode.NotFound) throw new Exception($"GET https://{host}{path}: HTTP {(int)resp.StatusCode}");
		}
		if (data == null) {
			if (required) throw new Exception($"not found: {(folder != null ? Path.Combine(folder, host, Site.LocalName(host, path)) : $"https://{host}{path}")}");
			Missing.Add(host + path);
			return null;
		}
		read[(host, path)] = data;
		return data;
	}

	public async Task<string> Text(string host, string path) => Encoding.UTF8.GetString((await Get(host, path))!);

	public async Task<JsonNode?> ShowList() {
		using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{Site.Api}{Site.ShowListPath}");
		req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
		req.Headers.TryAddWithoutValidation("Origin", $"https://{Site.Pro}");
		req.Headers.TryAddWithoutValidation("Referer", $"https://{Site.Pro}/");
		using var resp = await http.SendAsync(req);
		var body = await resp.Content.ReadAsStringAsync();
		if (!resp.IsSuccessStatusCode) throw new Exception($"show list: HTTP {(int)resp.StatusCode}: {body[..Math.Min(200, body.Length)]}");
		return JsonNode.Parse(body);
	}

	/// <summary>The page's /_nuxt/ files and everything they load (imports, the preload list, fonts in the styles), 6 at a time.</summary>
	public async Task<List<(string path, string text)>> Crawl(string host, string page) {
		var seen = new HashSet<string>();
		var queue = new List<string>();
		void Find(string text) {
			foreach (Match m in Regex.Matches(text, "(?:src|href)=\"(/_nuxt/[^\"?#]+)\"")) queue.Add(m.Groups[1].Value);
			foreach (Match m in Regex.Matches(text, "[\"'`(]\\./([A-Za-z0-9_.-]+\\.(?:js|css|woff2?|ttf))[\"'`)]")) queue.Add("/_nuxt/" + m.Groups[1].Value);
			foreach (Match m in Regex.Matches(text, "url\\((?:\\./)?([A-Za-z0-9_.-]+\\.(?:woff2?|ttf|png|jpg|svg))\\)")) queue.Add("/_nuxt/" + m.Groups[1].Value);
		}
		Find(page);
		var files = new List<(string, string)>();
		while (queue.Count > 0) {
			var batch = queue.Where(seen.Add).ToList();
			queue.Clear();
			using var gate = new SemaphoreSlim(6);
			var got = await Task.WhenAll(batch.Select(async p => {
				await gate.WaitAsync();
				try { return (p, data: await Get(host, p, required: false)); } finally { gate.Release(); }
			}));
			foreach (var (p, data) in got) {
				if (data == null) continue;
				string text = p.EndsWith(".js") || p.EndsWith(".css") ? Encoding.UTF8.GetString(data) : "";
				files.Add((p, text));
				Find(text);
			}
		}
		return files;
	}

	public void Save(string dir) {
		foreach (var ((host, path), data) in read) {
			var f = Path.Combine(dir, host, Site.LocalName(host, path));
			Directory.CreateDirectory(Path.GetDirectoryName(f)!);
			File.WriteAllBytes(f, data);
		}
	}
}


/// <summary>Facts pulled out of minified code: names of fields, paths, parameters and settings (minified variable names are dropped).</summary>
static class Code {
	static readonly string[] WatchedCalls = ["journey.load", "journey.logInteraction", "attendee.rsvp"];

	public static void Facts(Fingerprint fp, string host, IEnumerable<string> scripts) {
		foreach (var js in scripts) {
			// API endpoints, with the method when the code names it
			foreach (Match m in Regex.Matches(js, "([`\"'])(/?api/[^`\"'\\s]*)\\1")) {
				var path = "/" + Regex.Replace(m.Groups[2].Value, @"\$\{[^}]*\}", "{}").TrimStart('/');
				var after = js.Substring(m.Index + m.Length, Math.Min(150, js.Length - m.Index - m.Length));
				var cut = after.IndexOf("api/"); if (cut >= 0) after = after[..cut];
				var method = Regex.Match(after, Str("method:", @"\w+")).Groups["s"].Value;
				var before = js.Substring(Math.Max(0, m.Index - 10), Math.Min(10, m.Index));
				if (method == "") method = Regex.Match(before, @"\.(get|post|put|patch|delete)\($").Groups[1].Value.ToUpperInvariant();
				fp.Add(Cat.Endpoints, $"{host} {(method == "" ? "(GET)" : method)} {path}");
			}
			// calls through the app's API wrapper ($api.group.name(...)) and what goes into them
			foreach (Match m in Regex.Matches(js, @"\$api\.(\w+)\.(\w+)\(")) {
				var name = $"{m.Groups[1].Value}.{m.Groups[2].Value}";
				var args = Js.Args(js, m.Index + m.Length - 1);
				if (args == null) continue;
				var lookBack = js.Substring(Math.Max(0, m.Index - 500), Math.Min(500, m.Index));
				var shown = string.Join(", ", args.Select(a => Js.Describe(a, lookBack)));
				fp.Add(WatchedCalls.Contains(name) ? Cat.Calls : Cat.OtherCalls, $"{name}({shown})");
			}
			// what the page reads from its own address
			foreach (Match m in Regex.Matches(js, @"query\.([A-Za-z_$][\w$]*)")) fp.Add(Cat.Address, $"{host} query.{m.Groups[1].Value}");
			foreach (Match m in Regex.Matches(js, Str(@"URLSearchParams\([^)]{0,80}\)\.get\(", @"[^""'`]+") + @"\)")) fp.Add(Cat.Address, $"{host} URLSearchParams get(\"{m.Groups["s"].Value}\")");
			// request headers the code sets
			foreach (Match m in Regex.Matches(js, Str("", "[Xx]-[A-Za-z0-9-]+"))) fp.Add(Cat.Headers, $"{host} {m.Groups["s"].Value}");
			foreach (Match m in Regex.Matches(js, @"headers\.([A-Za-z][\w]*)=(?!=)")) fp.Add(Cat.Headers, $"{host} {m.Groups[1].Value}");
			// Pusher-style app keys (20 hex digits) anywhere in the code
			foreach (Match m in Regex.Matches(js, Str("", "[0-9a-f]{20}"))) fp.Add(Cat.Config, $"{host} key-like string {m.Groups["s"].Value}");
		}
	}

	/// <summary>A pattern for `prefix` followed by a string literal whose text matches `text` (group "s"), in any of JavaScript's quotes: "...",
	/// '...' or `...` (the same one at both ends). The minifier has used both: the go.vow.app build of 2026-12-11 writes `PUT` where the one
	/// before wrote "PUT", and a pattern that knew only "..." then found no methods, headers or address parameters at all.</summary>
	static string Str(string prefix, string text) => prefix + "(?<q>[\"'`])(?<s>" + text + @")\k<q>";

	/// <summary>The registration page's runtime config (window.__NUXT__.config): API host, Pusher key and cluster, ...</summary>
	public static void PageConfig(Fingerprint fp, string page) {
		var m = Regex.Match(page, @"window\.__NUXT__\.config=(.*?)</script>", RegexOptions.Singleline);
		if (!m.Success) { fp.Add(Cat.Config, $"{Site.Go} page: no window.__NUXT__.config"); return; }
		foreach (Match p in Regex.Matches(m.Groups[1].Value, "([A-Za-z_$][\\w$]*):(\"(?:[^\"\\\\]|\\\\.)*\"|true|false|-?\\d+(?:\\.\\d+)?)"))
			if (p.Groups[1].Value != "buildId")   // already under Builds
				fp.Add(Cat.Config, $"{Site.Go} page {p.Groups[1].Value}={Masked(p.Groups[2].Value)}");
	}

	/// <summary>A value in a format that secret scanners know (a Google API key: AIza...), as a fingerprint instead of the value: the baseline is
	/// committed and pushed, and a pushed key can be reported to its owner (vow.app's GOOGLE_PLACES_API_KEY, 2026-12-16). A changed key still shows
	/// as a change. The Pusher key stays readable: VowTickets.cs uses it, and it is in no scanner's format.</summary>
	static string Masked(string value) => Regex.Replace(value, "AIza[0-9A-Za-z_-]{35}", k =>
		"AIza...(sha256 " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(k.Value)))[..12].ToLowerInvariant() + ")");
}


/// <summary>Just enough JavaScript scanning to split call arguments and read object keys in minified code.</summary>
static class Js {
	/// <summary>The arguments of the call whose "(" is at open, or null if the ")" is not found.</summary>
	public static List<string>? Args(string s, int open) {
		int close = Matching(s, open);
		return close < 0 ? null : Split(s[(open + 1)..close]).Where(a => a.Length > 0).ToList();
	}

	static int Matching(string s, int open) {
		int depth = 0;
		for (int i = open; i < s.Length && i < open + 5000; i++) {
			char c = s[i];
			if (c is '"' or '\'' or '`') { i = EndOfString(s, i); continue; }
			if (c is '(' or '{' or '[') depth++;
			else if (c is ')' or '}' or ']') { if (--depth == 0) return i; }
		}
		return -1;
	}

	static int EndOfString(string s, int start) {
		char q = s[start];
		for (int i = start + 1; i < s.Length; i++) {
			if (s[i] == '\\') i++;
			else if (s[i] == q) return i;
		}
		return s.Length;
	}

	/// <summary>Splits on commas that are not inside brackets or strings.</summary>
	public static List<string> Split(string s) {
		var parts = new List<string>();
		int depth = 0, start = 0;
		for (int i = 0; i < s.Length; i++) {
			char c = s[i];
			if (c is '"' or '\'' or '`') { i = EndOfString(s, i); continue; }
			if (c is '(' or '{' or '[') depth++;
			else if (c is ')' or '}' or ']') depth--;
			else if (c == ',' && depth == 0) { parts.Add(s[start..i].Trim()); start = i + 1; }
		}
		parts.Add(s[start..].Trim());
		return parts;
	}

	/// <summary>An argument, without minified names: an object literal as its keys; a short variable as the fields assigned to it
	/// just before the call (like i.key=this.accessKey); anything else as its text with 1-2 letter names replaced by "_".</summary>
	public static string Describe(string arg, string lookBack) {
		if (arg.StartsWith('{') && arg.EndsWith('}')) return "{" + string.Join(", ", Keys(arg)) + "}";
		if (Regex.IsMatch(arg, @"^[A-Za-z_$][\w$]?$")) {
			var set = Regex.Matches(lookBack, @"(?<![\w$.])" + Regex.Escape(arg) + @"\.([A-Za-z_$][\w$]*)=(?!=)")
				.Select(m => m.Groups[1].Value).Distinct().ToList();
			return set.Count == 0 ? "_" : "_{" + string.Join(", ", set) + "}";
		}
		var text = Regex.Replace(arg, @"(?<![\w$.])[A-Za-z_$][\w$]?(?![\w$])", "_");
		return text.Length > 80 ? text[..77] + "..." : text;
	}

	static IEnumerable<string> Keys(string obj) {
		foreach (var part in Split(obj[1..^1])) {
			if (part.StartsWith("...")) { yield return "..." + Describe(part[3..], ""); continue; }
			var m = Regex.Match(part, "^(?:\"([^\"]+)\"|'([^']+)'|([A-Za-z_$][\\w$]*))\\s*(?::|\\(|$)");
			if (m.Success) yield return m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value;
		}
	}
}


static class Cat {
	public const string Builds = "Builds", Calls = "Calls the scripts copy (journey.load, journey.logInteraction, attendee.rsvp)",
		Address = "Address parameters the pages read", Headers = "Request headers the code sets", Config = "Settings (page config, Pusher-like keys)",
		ShowList = "Show list fields (only new ones are reported)", Standby = "snlstandby.nbcuni.com page", Endpoints = "API endpoints in the code",
		OtherCalls = "Other API calls";
	public static readonly string[] Order = [Builds, Calls, Address, Headers, Config, ShowList, Standby, Endpoints, OtherCalls];
	public static readonly string[] Important = [Calls, Address, Headers, Config, ShowList, Standby];
	public static readonly string[] FromCode = [Calls, Address, Headers, Config, Endpoints, OtherCalls];
}


sealed class Fingerprint {
	public string TakenAt { get; set; } = "";
	public string Source { get; set; } = "";
	public SortedDictionary<string, SortedSet<string>> Facts { get; set; } = new(StringComparer.Ordinal);

	public void Add(string cat, string line) {
		if (!Facts.TryGetValue(cat, out var set)) Facts[cat] = set = new SortedSet<string>(StringComparer.Ordinal);
		set.Add(line);
	}
	public bool Has(string cat) => Facts.ContainsKey(cat);
	public IReadOnlyCollection<string> Get(string cat) => Facts.TryGetValue(cat, out var s) ? s : [];
	public bool Same(Fingerprint other, string cat) => Get(cat).SequenceEqual(other.Get(cat));
	public void Copy(string cat, Fingerprint? from) { foreach (var l in from?.Get(cat) ?? []) Add(cat, l); }

	static readonly JsonSerializerOptions Options = new() { WriteIndented = true, NewLine = "\r\n" };
	public static Fingerprint Load(string file) {
		var fp = JsonSerializer.Deserialize<Fingerprint>(File.ReadAllText(file), Options)!;
		fp.Facts = new(fp.Facts.ToDictionary(p => p.Key, p => new SortedSet<string>(p.Value, StringComparer.Ordinal)), StringComparer.Ordinal);
		return fp;
	}
	public void Save(string file) => File.WriteAllText(file, JsonSerializer.Serialize(this, Options) + "\r\n");
}


static class Out {
	public static void Line(string text, ConsoleColor? color = null) {
		if (color is { } c) Console.ForegroundColor = c;
		Console.WriteLine(text);
		if (color != null) Console.ResetColor();
	}
}
