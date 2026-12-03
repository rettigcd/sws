#:property PublishAot=false
// Checks before a show whether vow.app changed the code that VowTickets.cs and SnlStandby.user.js copy. On 2026-12-03 the registration page
// started sending an access key; its code was deployed on Tuesday 2026-12-01, two days before the open, and nothing looked. Run this on the
// Tuesday or Wednesday before a show, and again on Thursday around 09:30.
//
// Run:      dotnet run scripts/VowProbe.cs [-- [--full] [--accept] [--from=DIR] [--out=DIR] [--baseline=FILE] [--help]]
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
//      snl-replay/update_replay_from_fetched.py can put them into the replay server once copied there.
// --full:   download and compare the code even when the build ids are the same as the baseline's.
// --accept: after comparing, make what was found the new baseline (do it once the change is understood and the scripts are fixed).
// --from=DIR: read the files from DIR (laid out like saz/vow/snl_dec_03/fetched/) instead of the web. The show list API is not checked.
// --out=DIR: where to keep the downloaded files (default saz/vow/probe/<yyyy-MM-dd_HHmmss>). Nothing is kept with --from or after a quick look.
// --baseline=FILE: compare with FILE instead of scripts/VowProbe.baseline.json. If the file does not exist, it is created from this run.
// Exit code: 0 = nothing changed (or baseline created), 1 = something changed, 2 = error.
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
bool accept = false, full = false;
string baselinePath = Path.Combine(Site.RepoRoot(), "scripts", "VowProbe.baseline.json");
foreach (var a in args) {
	if (a is "--help" or "-h" or "/?") { Console.WriteLine("Usage: dotnet run scripts/VowProbe.cs -- [--full] [--accept] [--from=DIR] [--out=DIR] [--baseline=FILE]   (details at the top of the file)"); return 0; }
	else if (a.StartsWith("--from=")) from = Path.GetFullPath(a["--from=".Length..]);
	else if (a.StartsWith("--out=")) outDir = Path.GetFullPath(a["--out=".Length..]);
	else if (a.StartsWith("--baseline=")) baselinePath = Path.GetFullPath(a["--baseline=".Length..]);
	else if (a == "--accept") accept = true;
	else if (a == "--full") full = true;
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
	else Out.Line($"{changes} change(s) since the baseline of {baseline.TakenAt}.{(accept ? "" : " Once understood, run again with --accept.")}", ConsoleColor.Magenta);
	if (accept) {
		foreach (var l in baseline.Get(Cat.ShowList)) now.Add(Cat.ShowList, l);   // keep every field name ever seen
		now.Save(baselinePath);
		Out.Line($"Baseline updated: {baselinePath}", ConsoleColor.Green);
	}
	return changes == 0 || accept ? 0 : 1;
} catch (Exception ex) {
	Out.Line($"FAILED: {ex.Message}", ConsoleColor.Red);
	return 2;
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
				var method = Regex.Match(after, "method:\"(\\w+)\"").Groups[1].Value;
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
			foreach (Match m in Regex.Matches(js, "URLSearchParams\\([^)]{0,80}\\)\\.get\\(\"([^\"]+)\"\\)")) fp.Add(Cat.Address, $"{host} URLSearchParams get(\"{m.Groups[1].Value}\")");
			// request headers the code sets
			foreach (Match m in Regex.Matches(js, "[\"']([Xx]-[A-Za-z0-9-]+)[\"']")) fp.Add(Cat.Headers, $"{host} {m.Groups[1].Value}");
			foreach (Match m in Regex.Matches(js, @"headers\.([A-Za-z][\w]*)=(?!=)")) fp.Add(Cat.Headers, $"{host} {m.Groups[1].Value}");
			// Pusher-style app keys (20 hex digits) anywhere in the code
			foreach (Match m in Regex.Matches(js, "\"([0-9a-f]{20})\"")) fp.Add(Cat.Config, $"{host} key-like string {m.Groups[1].Value}");
		}
	}

	/// <summary>The registration page's runtime config (window.__NUXT__.config): API host, Pusher key and cluster, ...</summary>
	public static void PageConfig(Fingerprint fp, string page) {
		var m = Regex.Match(page, @"window\.__NUXT__\.config=(.*?)</script>", RegexOptions.Singleline);
		if (!m.Success) { fp.Add(Cat.Config, $"{Site.Go} page: no window.__NUXT__.config"); return; }
		foreach (Match p in Regex.Matches(m.Groups[1].Value, "([A-Za-z_$][\\w$]*):(\"(?:[^\"\\\\]|\\\\.)*\"|true|false|-?\\d+(?:\\.\\d+)?)"))
			if (p.Groups[1].Value != "buildId")   // already under Builds
				fp.Add(Cat.Config, $"{Site.Go} page {p.Groups[1].Value}={p.Groups[2].Value}");
	}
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
