#:property PublishAot=false
// Signs up for SNL Standby tickets through the vow.app registration site (which replaced the Qudini booking widget).
// It sends the same API calls a browser sends. --mode picks how much of the browser's flow is copied, because which steps the
// server needs is NOT known. Which steps are needed was tested on 2026-09-24 against a full event; see "What was tested" below.
// Everything here is based on the captures saz/snl_sep_24/snl_sep_24_part_1.saz and snl_sep_24_part_2.saz,
// documented in docs/VOW_SNL_FLOW.md (read it first; section numbers below refer to it).
//
// Run:      dotnet run scripts/VowTickets.cs -- --config=NAME [--profiles=FILE] [--mode=min|partial|full|fast] [--no-submit] [--list] [--no-wait]
//                                               [--title=TEXT] [--group-size=N] [--proxy=PORT] [--no-proxy] [--help]
// --config: REQUIRED. The name of the profile (attendee and show) to use: an entry of credentials/profiles.json (any case), found next to the
//           scripts/ folder, wherever this is run from. That file is git-ignored (it holds personal data) and holds one entry per person:
//             { "dean": { "Show": "dress", "FirstName": "...", "LastName": "...", "Email": "...", "GroupSize": 2, "RunAt": "forSNL" }, "chris": { ... } }
//           (each entry is a UserConfig). --profiles=FILE reads another file of the same layout. --title and --group-size override the profile.
// Default:  full mode, and the RSVP IS sent. Add --no-submit for a dry run: the steps before the RSVP are sent, then the RSVP is NOT sent.
// --list:   print every event (uuid, start, status, seats, name) after step 3 and stop. Skips the wait for the run time.
// --no-wait: skip the wait for the run time (Thursday 09:59:59 for profiles with RunAt "forSNL") and start right away.
// Retries: 5xx answers and network errors are retried one try at a time. The first events list and the journey load keep trying every second for
//           up to 12 s; the RSVP gets up to 5 tries, 2 s apart, and none when the rate limit counter is low (see RsvpMaxAttempts and the constants at the top).
// --replay=PORT|URL: test against the local replay server (snl-replay/SnlReplay.cs) instead of the real vow.app. PORT is shorthand for
//           http://localhost:PORT. The API, the registration page and the listing page are all that one origin. The Pusher connection (partial and full modes) is
//           skipped (the replay server has none) and the wait for the run time is skipped (the replay server decides when the show opens; see its
//           /__replay/open-in/N), except with --open-in, which makes the run wait for the open time it sets. Nothing is sent to the real site.
// --proxy=PORT: send every request through the HTTP proxy listening on this computer at PORT (http://127.0.0.1:PORT), e.g. Fiddler on 8888.
//           Even requests to localhost go through it.
// --no-proxy: do not use a proxy at all: ignore the system-wide proxy setting and connect directly. Cannot be combined with --proxy.
//           With neither, the system-wide proxy setting is used (HttpClient's default).
// --open-in=SECONDS: only with --replay. Before anything else, asks the replay server to put the show list back to coming_soon and open
//           it SECONDS from now (its test endpoint /__replay/open-in/N; SECONDS may be fractional, 0 = open at once, at most 86400). The server also
//           gives both shows new random event and journey ids, which this script then reads from the list as usual. The run time becomes that open
//           time less 1 s (like Thursday 09:59:59 for a 10:00 open) and the run WAITS for it with the usual "Show Open In:" countdown (to the open time), unless --no-wait.
// Choosing: done at the run time from the events list; no uuid is stored anywhere. --title=TEXT, or "Show" in the profile
//           file, picks the first upcoming event whose name contains the text (any case). If nothing matches, the first event that is open, has seats
//           and has not passed is used instead.
// Early check: while waiting for the run time, the same choice is tested against the events list at the start and then every minute (green: found;
//           red: no event matches, with the names the list has; yellow: list empty or unreadable). It prints only when the answer changes, so there
//           is time to fix the profile's Show before the opening. It never stops the run.
// Build check: at the start and then every 5 minutes while waiting, vow.app's builds are compared with the baseline scripts/VowProbe.cs saved
//           (scripts/VowProbe.baseline.json). New code since the last probe run is printed in red (run VowProbe to see what changed). Never stops the run.
// Pusher:   the key and cluster are read from go.vow.app's page settings at the start (partial, full and fast modes); the built-in ones are the fallback.
// --mode:   what is sent once the event is open (all modes first poll the events list until it is open):
//           min = just the RSVP. Fastest; plus_ones is not checked against the journey's limit (assumed 1, as seen 2026-09-24 and 2026-10-01).
//           partial = load the journey (load-for-visitor) and, at the same time, the Pusher WebSocket (for X-Socket-ID), then the RSVP, then steps 12 and 13 (the journey reloaded for the new attendee and
//               the log-interaction report of the "YES" action that appears to trigger the confirmation email; see full).
//           full = (default) copy the browser: page view (not waited for), auth check, load the journey, Pusher WebSocket (for X-Socket-ID),
//               log-interaction for the landing page and the Continue click (sent WITHOUT waiting for the answers, like the page: it does
//               not await them either), the RSVP, then the journey reloaded for the new attendee and log-interaction for the result with the
//               attendee id and the "YES" action (not waited for; the log is completed at the end). That last report appears to be what
//               makes the server send the confirmation email (2026-10-08: without it, no email; sent by hand later, the email came).
//           fast = partial mode with the journey load taken off the RSVP's path. The run starts FastStartBeforeOpenMs before the open (09:59:45
//               for SNL) instead of 1 s, and sends the auth check (for the Laravel cookies) and the Pusher connection (for X-Socket-ID, kept alive
//               by answering Pusher's pings) while it polls. Once the event is open the journey load starts but is NOT waited for: the RSVP goes
//               out at once, with plus_ones checked against the assumed limit of 1 (like min) unless the journey already answered. Steps 12 and
//               13 (the confirmation email) wait for the journey after the RSVP. Risk: untested whether the server accepts an RSVP before the
//               visitor's journey load has been answered.
//           Whether min, partial and fast modes are enough is untested against an event that has room (see below).
//           Full mode sends every call after the event opens, in the browser's order. The auth check and the Pusher connection do not
//           depend on the event, so they COULD be sent during the polling to save time at the opening; see steps 6 and 8.
// Events:   the list is read from the vow.app "by-url" name NBC uses (Vow.SnlSlug, "nbc"). This script is for SNL only, so it is not a config setting.
// Note:     every run without --no-submit registers with the data in the profile and takes a real spot. Use --no-submit to test.
//
// What was tested (2026-09-24, both events full, RSVP sent with placeholder data; docs/VOW_SNL_FLOW.md 7.6):
//   The RSVP got the same answer, 422 "This event is full", with: partial mode; full mode; no cookies at all; a made-up X-Socket-ID;
//   and no Origin/Referer. So none of those is checked BEFORE the capacity check. This does not show they are unchecked for an event with room.
//   A browser User-Agent IS required: Cloudflare answers any request with a script's default User-Agent with 403 "Error 1010" (all api.vow.app endpoints).
//
// The success path was first captured on 2026-10-08 (saz/vow/snl_oct_10/snl_10_08.saz, a browser registration that got the email).
// Step 11 treats any 2xx as success and reads the booking reference, the attendee id and the places in line from the body; steps 12 and 13 follow that capture.
//
// Access key (since 2026-12-03): register_url ends with ?key=XXXXXXXX, one key per show. The registration page (go.vow.app PDifMX3y.js, fetched into
// saz/vow/snl_dec_03/fetched/) sends it on every call: ?key= on load-for-visitor (also the reload with ?attendee=), and "key" in the RSVP and
// log-interaction bodies. Seen in the userscript's request log of that day. This script does the same; with no key (replay server) nothing is added.

// ==== TODO ====
// Find out whether step 12 (load-for-visitor?attendee=) is needed for the confirmation email, or only step 13 (log-interaction with the attendee id).
// Confirm whether X-Socket-ID / Pusher / log-interaction / cookies / Origin are required once an event has room (untested; all skipped below full mode or not enforced when full).
// Find the rate-limit window (x-ratelimit-limit is 10 per window; see docs/VOW_SNL_FLOW.md 5.4).

using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

var JsonOptions = new JsonSerializerOptions {
	PropertyNameCaseInsensitive = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};

const string ForSNL = "forSNL";

// The run starts this long BEFORE the show opens (Thursday 09:59:59 for a 10:00 open): the first request, and its connection setup, happen
// before the opening and the polling catches it. Used for the weekly run time and for --open-in.
const int StartBeforeOpenMs = 1000;
// --mode=fast starts earlier, so the auth check (cookies) and the Pusher connection are done before the open. Pusher closes an idle socket after
// 120 s unless its pings are answered; fast mode answers them (KeepPusherAliveAsync), so a late opening does not lose the socket.
const int FastStartBeforeOpenMs = 15000;
// --mode=fast: once the event is open, the RSVP waits at most this long for those early calls (only matters when the run started late, e.g.
// --no-wait after the open). After that it is sent without them: no cookies yet, or no X-Socket-ID.
const int FastEarlyMaxWaitMs = 2000;

// ---- Retries after server errors (5xx) and network errors. Everything below is one at a time: nothing is ever sent twice at once. ----
// Read-only calls (the first events list, the journey): retry every RetryDelayMs for up to RetryBudgetSeconds counted from the first try,
// so a spell of server errors of up to about 10 s is survived.
const int RetryDelayMs = 1000;
const int RetryBudgetSeconds = 12;
// The RSVP is rate limited (x-ratelimit-limit 10 per window, shared) and a repeat of a request that may have got through could double-register,
// so it gets few tries, spaced further apart, and none once the limit's counter is low. Only 5xx answers and network errors are retried;
// 422 (full), 429 (rate limited) and the other 4xx never are. 5 tries 2 s apart survive about 8 s of errors, more when the errors are slow.
const int RsvpMaxAttempts = 5;
const int RsvpRetryDelayMs = 2000;
const int RsvpMinRateRemaining = 3;

// ---- Time limits for one request. HttpClient's own limit is 100 s, so without these a request that hangs would hold things up for that long. ----
// A request that hangs is given up on (the answer, if it ever comes, is not wanted any more) and the retry or the next poll goes on.
const int PollTimeoutMs = 5000;		// the events list: each poll (they overlap, so one that hangs just frees its slot), the first list and the show check (retried). It answers in about 0.1 s; 2.2 s was the worst seen at the 2026-10-01 go-live.
const int JourneyTimeoutMs = 10000;	// load-for-visitor: slow at the go-live (6.7 s seen 2026-10-01), so it is not cut off early.
const int JourneyBudgetSeconds = 30;	// retries of the journey load stop once this much time has passed since the first try (RetryBudgetSeconds is for the events list)
const int OptionalTimeoutMs = 10000;	// the browser-mimicking calls (registration page, auth check, log-interaction): the RSVP does not depend on them
const int PusherSettingsTimeoutMs = 5000;	// reading the Pusher key and cluster from go.vow.app at the start; the built-in ones are used if it takes longer
// At the end of the run, how long to wait for the calls still in the background (page view, log-interaction reports, steps 12-13) to be answered.
const int BackgroundWaitSeconds = 60;
// The RSVP has NO limit of its own on purpose (it keeps HttpClient's 100 s): it is the one call that must not be cut off, because the server may be
// about to accept it. What happens after a failed RSVP is described in Step11_SubmitRsvp.

// While waiting for the run time, the show name from the profile (or --title) is checked against the events list once at the start and then
// every this many seconds, so a wrong or renamed show is found with time to fix it, not at 09:59:59 when the selection is made.
const int ShowCheckEverySeconds = 60;
// The build check (CheckSiteBuildAsync): at the start and then every this many seconds during the wait, the vow.app builds are compared with
// the VowProbe baseline (scripts/VowProbe.baseline.json), so a deploy since the last probe run is noticed before the open.
const int BuildCheckEverySeconds = 300;

Console.WriteLine();   // a blank line between the command line that started this and everything it prints

var context = new Context();
var runConfig = new RunConfig();
// How long before the open the run starts, for the mode in use.
int StartLeadMs() => runConfig.Mode == 4 ? FastStartBeforeOpenMs : StartBeforeOpenMs;
Func<VowEvent, bool> available = e => e.IsOpen && e.SlotsAvailable > 0 && !e.HasPassed;
Func<VowEvent, bool> selector = available;
DateTime runTime = DateTime.Now;
DateTime? showOpenTime = null;	// when the show opens, if known (the SNL schedule, or the replay server's --open-in): the end of the run reports the time since then
string selectorText = "";	// what the selector looks for, in words: the profile's Show, or --title
string lastShowCheck = "";	// the text of the last show check that was printed; a check prints only when its result changes
bool countdownShowing = false;	// the countdown line (rewritten in place, no newline) is the last thing on the screen
bool firstShowCheck = true;	// the first show check always prints its step line; later ones only when something is wrong
Task? pusherSettings = null;	// reading the Pusher key and cluster from go.vow.app (started at the start of the run; the Pusher connection waits for it)
string lastBuildCheck = "";	// the text of the last build check that was printed; like the show check, it prints only when its result changes
DateTime scriptStart = DateTime.Now;

const string Usage = "Usage: dotnet run scripts/VowTickets.cs -- --config=NAME [--profiles=FILE] [--mode=min|partial|full|fast] [--no-submit] [--list] [--no-wait] [--title=TEXT] [--group-size=N] [--replay=PORT|URL] [--open-in=SECONDS] [--separate=SECONDS] [--proxy=PORT] [--no-proxy] [--help]   (--help describes each option)";

// --help: every option, one per line, in alphabetical order within its section (options, then the profile overrides)
string[] helpLines = {
	"VowTickets: registers for SNL Standby tickets on vow.app. Usage: dotnet run scripts/VowTickets.cs -- --config=NAME [options]",
	"",
	"  --config=NAME      REQUIRED. The profile (attendee and show) to use: the entry NAME (any case) in credentials/profiles.json.",
	"  --help             Show this list and exit.",
	"  --list             Print every event (uuid, start, status, seats, name) and stop. Skips the wait for the run time.",
	"  --mode=MODE        min|partial|full|fast What is sent once the event is open: min = just the RSVP; partial = journey, RSVP, then the report that triggers the email; full (the default) = copy the browser; fast = partial, but cookies and Pusher before the open (starts 15 s early) and the RSVP does not wait for the journey.",
	"  --no-proxy         Connect directly: ignore the system-wide proxy setting. Cannot be combined with --proxy.",
	"  --no-submit        Dry run: do NOT send the RSVP. Without it the RSVP is sent and takes a real spot.",
	"  --no-wait          Do not wait for the run time (Thursday 09:59:59 for profiles with RunAt \"forSNL\"); start right away.",
	"  --open-in=SECONDS  Only with --replay: make the replay server's show open SECONDS from now (0 to 86400). The run waits for it.",
	"  --profiles=FILE    Read the profiles from FILE instead of credentials/profiles.json (same layout).",
	"  --proxy=PORT       Send every request through the HTTP proxy at http://127.0.0.1:PORT (e.g. Fiddler on 8888), even requests to localhost.",
	"  --separate=SECONDS Wait this long (1 to 3600) between steps 12 and 13 after a successful RSVP, to see which one triggers the confirmation email: note when the email arrives. Do not stop the run during the wait. Not with --mode=min.",
	"  --replay=PORT|URL  Test against the local replay server instead of vow.app (PORT means http://localhost:PORT). Nothing is sent to the real site.",
	"  --submit           Send the RSVP. This is the default; it is still accepted so older commands keep working.",
	"",
	"Profile overrides (replace the same setting of the profile):",
	"  --group-size=N     Total people including you. Overrides the profile's GroupSize.",
	"  --title=TEXT       Use the first upcoming event whose name contains TEXT (any case). Overrides the profile's Show.",
};
const int HelpWidth = 100;   // --help lines are wrapped to this many characters
// Wraps one help line at word boundaries. A line of the form "  --option   description" continues under the start of its description; any other line
// continues at column 0. A word that does not fit goes to the next line (a word longer than a whole line is left on a line of its own).
IEnumerable<string> WrapHelp(string line, int width) {
	var option = System.Text.RegularExpressions.Regex.Match(line, @"^\s+--\S+\s{2,}");
	int start = option.Success ? option.Length : 0;   // where the description starts
	string indent = new string(' ', start);
	var row = new System.Text.StringBuilder(line[..start]);
	bool rowHasWord = false;
	foreach (string word in line[start..].Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
		if (rowHasWord && row.Length + 1 + word.Length > width) {
			yield return row.ToString();
			row.Clear().Append(indent);
			rowHasWord = false;
		}
		if (rowHasWord) row.Append(' ');
		row.Append(word);
		rowHasWord = true;
	}
	yield return row.ToString();
}
string? configArg = null;	// --config=NAME: the profile's name
string? profilesArg = null;	// --profiles=FILE: another profiles file than credentials/profiles.json
string? replayServer = null;
double? openShowIn = null;
int? proxyPort = null;
bool noProxy = false;
int? groupSizeOverride = null;
int separateSeconds = 0;	// --separate: wait between steps 12 and 13 (0 = none)
Func<VowEvent, bool>? selectorOverride = null;
string? selectorOverrideText = null;	// what selectorOverride looks for, in words, for the early show check
// Options that take a value are written --name=VALUE (GNU style); flags are written alone. "--name VALUE" is not accepted.
for (int i = 0; i < args.Length; i++) {
	string arg = args[i];
	int eq = arg.StartsWith("--") ? arg.IndexOf('=') : -1;
	string? value = eq < 0 ? null : arg[(eq + 1)..];
	switch (eq < 0 ? arg : arg[..eq]) {

		case "--help" when value == null: foreach (string line in helpLines.SelectMany(l => WrapHelp(l, HelpWidth))) Console.WriteLineEx(line); return 0;

		// the profile: attendee + show (required; applied after all arguments are read, so the overrides below win), and the file it is in
		case "--config" when value != null: configArg = value!; break;
		case "--profiles" when value != null: profilesArg = value!; break;

		// event selection
		case "--title" when value != null: {
			string titleText = value!;
			selectorOverride = e => e.Name.Contains(titleText, StringComparison.OrdinalIgnoreCase) && !e.HasPassed;
			selectorOverrideText = $"--title=\"{titleText}\"";
			break;
		}

		// config options
		case "--mode" when value != null: {
			int mode = value!.ToLowerInvariant() switch {
				"min" => 1,
				"partial" => 2,
				"full" => 3,
				"fast" => 4,
				_ => 0,
			};
			if (mode == 0) {
				Console.Error.WriteLine("--mode must be min, partial, full or fast.");
				Console.Error.WriteLine(Usage);
				return 2;
			}
			runConfig.Mode = mode;
			runConfig.ModeGiven = true;
			break;
		}
		case "--submit" when value == null: runConfig.Submit = true; break;	// the default; still accepted
		case "--no-submit" when value == null: runConfig.Submit = false; break;
		case "--list" when value == null: runConfig.ListOnly = true; break;
		case "--no-wait" when value == null: runConfig.Wait = false; break;
		case "--replay" when value != null: replayServer = value!; break;
		case "--open-in" when value != null: {
			if (!double.TryParse(value!, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double seconds) || seconds < 0 || seconds > 86400) {
				Console.Error.WriteLine($"--open-in must be a number of seconds from 0 to 86400 (got '{value}').");
				return 2;
			}
			openShowIn = seconds;
			break;
		}
		case "--proxy" when value != null: {
			if (!int.TryParse(value!, out int port) || port < 1 || port > 65535) {
				Console.Error.WriteLine($"--proxy must be a port number from 1 to 65535 (got '{value}').");
				return 2;
			}
			proxyPort = port;
			break;
		}
		case "--no-proxy" when value == null: noProxy = true; break;
		// user form info
		case "--group-size" when value != null: groupSizeOverride = int.Parse(value!); break;
		case "--separate" when value != null: {
			if (!int.TryParse(value!, out int seconds) || seconds < 1 || seconds > 3600) {
				Console.Error.WriteLine($"--separate must be a whole number of seconds from 1 to 3600 (got '{value}').");
				return 2;
			}
			separateSeconds = seconds;
			break;
		}

		default:
			Console.Error.WriteLine($"Unknown argument, or an option that needs =VALUE (written --name=VALUE), or a flag given a value: {arg}");
			Console.Error.WriteLine(Usage);
			return 2;
	}
}

if (separateSeconds > 0 && runConfig.Mode == 1) {
	Console.Error.WriteLine("--separate does not work with --mode=min (min mode sends neither step 12 nor step 13).");
	return 2;
}

if (noProxy && proxyPort != null) {
	Console.Error.WriteLine("--proxy and --no-proxy cannot be used together.");
	return 2;
}

// --open-in only makes sense against the replay server: it must never be sent to the real site.
if (openShowIn != null && replayServer == null) {
	Console.Error.WriteLine("--open-in only works together with --replay (it sets the open time on the replay server).");
	return 2;
}

// ---- --replay: point everything at the local replay server (before anything is sent) ----
if (replayServer != null) {
	string baseUrl = replayServer.All(char.IsDigit) ? $"http://localhost:{replayServer}" : replayServer.TrimEnd('/');
	if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var replayUri) || (replayUri.Scheme != "http" && replayUri.Scheme != "https")) {
		Console.Error.WriteLine($"--replay must be a port number or an http(s) URL (got '{replayServer}').");
		return 2;
	}
	Vow.UseReplayServer(baseUrl);
	if (openShowIn == null) runConfig.Wait = false;   // with --open-in the run waits for that open time (minus StartBeforeOpenMs), unless --no-wait
	Console.WriteLineEx($"REPLAY SERVER: every call goes to {baseUrl}, not to vow.app. No Pusher. " +
		(openShowIn == null ? "No wait for the run time." : runConfig.Wait ? "The run waits for the open time set by --open-in." : "No wait (--no-wait)."));
}

// ---- Load the profile (--config=NAME, an entry of the profiles file), then apply the command-line overrides. ----
string profilesPath = Path.GetFullPath(profilesArg ?? Path.Combine(ScriptsFolder(), "..", "credentials", "profiles.json"));
if (configArg == null) {
	Console.Error.WriteLine($"Missing --config=NAME (the profile with the attendee and show: an entry of {profilesPath}).");
	Console.Error.WriteLine(Usage);
	return 2;
}
Dictionary<string, UserConfig> profiles;
try {
	profiles = new Dictionary<string, UserConfig>(
		JsonSerializer.Deserialize<Dictionary<string, UserConfig>>(File.ReadAllText(profilesPath), JsonOptions) ?? throw new InvalidOperationException("the file is empty"),
		StringComparer.OrdinalIgnoreCase);
}
catch (Exception ex) {
	Console.Error.WriteLine($"Could not read the profiles file {profilesPath}: {(ex is FileNotFoundException ? "it does not exist" : ex.Message)}");
	Console.Error.WriteLine("It holds one entry per person: { \"dean\": { \"Show\": \"dress\", \"FirstName\": \"...\", \"LastName\": \"...\", \"Email\": \"...\", \"GroupSize\": 2, \"RunAt\": \"forSNL\" }, ... }");
	return 2;
}
if (!profiles.TryGetValue(configArg, out UserConfig? config)) {
	Console.Error.WriteLine($"No profile \"{configArg}\" in {profilesPath}. It has: {(profiles.Count == 0 ? "(none)" : string.Join(", ", profiles.Keys))}."
		+ (configArg.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || configArg.Contains('/') || configArg.Contains('\\')
			? " (--config now takes a profile name, not a file.)" : ""));
	return 2;
}
string profileName = profiles.Keys.First(k => k.Equals(configArg, StringComparison.OrdinalIgnoreCase));   // as written in the file
Console.WriteLineEx($"Profile: {profileName} in {profilesPath}");
Console.WriteLineEx($"Mode: {runConfig.ModeNameColored} ({runConfig.ModeDescription}){(runConfig.ModeGiven ? "" : " - the default; change it with --mode=min|partial|full|fast")}");
context.InitializeFrom(config);
selector = e => e.Name.Contains(context.Show, StringComparison.OrdinalIgnoreCase) && !e.HasPassed;
if (config.RunAt == ForSNL)
	{ runTime = GetNextThursday10Am(-StartLeadMs()); showOpenTime = runTime.AddMilliseconds(StartLeadMs()); }	// 09:59:59 (09:59:45 in fast mode): the first request (and its connection setup) happens before the opening; the polling catches it
if (groupSizeOverride != null) context.GroupSize = groupSizeOverride.Value;
if (selectorOverride != null) selector = selectorOverride;
selectorText = selectorOverrideText ?? $"the profile's Show \"{context.Show}\"";


// Control-C during the wait (WaitUntilRunTime) or the polling (Step4_PollUntilOpen) stops cleanly, so the log is still written.
// Outside those two, Control-C keeps its default behavior (the process ends at once) so it can always interrupt a stuck call.
var stop = new CancellationTokenSource();
bool ctrlCStopsCleanly = false;
Console.CancelKeyPress += (_, eventArgs) => {
	if (!ctrlCStopsCleanly) return;
	eventArgs.Cancel = true;
	stop.Cancel();
	Console.WriteLineEx("\nCancelled. Exiting.");
};

// ONE connection per host, using HTTP/2 (requests ask for it; see ApiRequest). HTTP/2 multiplexes, so the overlapping polls and
// the RSVP all share the connection the first request opened (at 09:59:59) and never pay for opening a new one.
// Tested 2026-10-01: api.vow.app (Cloudflare) answers HTTP/2; 4 concurrent polls on one connection took 88-161 ms each.
// .NET opens a single HTTP/2 connection per host by default (SocketsHttpHandler.EnableMultipleHttp2Connections = false);
// MaxConnectionsPerServer = 1 keeps it to one connection if the server ever falls back to HTTP/1.1 (overlapping polls then queue).
// UNTESTED for the RSVP: every RSVP so far (the 2026-09-24 script tests, the 2026-10-01 capture through Fiddler) was HTTP/1.1. HTTP/2 is what Chrome uses.
using var handler = new HttpClientHandler {
	CookieContainer = context.CookieJar,
	UseCookies = true,
	AutomaticDecompression = DecompressionMethods.All,
	// With --replay the replay server speaks plain HTTP/1.1, where overlapping requests need a connection each (the real site's HTTP/2
	// shares one connection between them), so allow several; one connection would queue them and hide the effect of not waiting.
	MaxConnectionsPerServer = Vow.IsReplay ? 8 : 1,
};
// --proxy=PORT: explicit proxy (BypassOnLocal stays false so localhost, e.g. the replay server, goes through it too). --no-proxy: ignore the system proxy.
// Neither: HttpClientHandler's default, the system-wide proxy.
if (proxyPort != null) handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}");
else if (noProxy) handler.UseProxy = false;
using var http = new HttpClient(handler);
context.Http = http;

var logItems = new List<string>();
void LogLn(string s){ logItems.Add(s); logItems.Add("\r\n"); }
LogLn($"{scriptStart:yyyy-MM-dd HH:mm:ss.fff} SCRIPT STARTED");
// What this run was started with, so a log can be matched to its settings later: the command line as given and the values of the profile.
LogLn($"Command line:  {(args.Length == 0 ? "(no parameters)" : string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)))}");
LogLn($"Mode:          {runConfig.ModeName} ({runConfig.ModeDescription}){(runConfig.ModeGiven ? "" : " - the default")}");
LogLn($"Profile:       {profileName} in {profilesPath}");
LogLn($"  Show:        {config.Show}");
LogLn($"  FirstName:   {config.FirstName}");
LogLn($"  LastName:    {config.LastName}");
LogLn($"  Email:       {config.Email}");
LogLn($"  GroupSize:   {config.GroupSize}");
LogLn($"  RunAt:       {config.RunAt ?? "(not set: start at once)"}");
LogLn("");
// The page view (step 5) is not awaited where it is sent; it is awaited at the end so its response still gets logged.
Task? pageView = null;
// The log-interaction reports (steps 9, 10, 12 and 13) are not waited for either: the site's code sends them and carries on, and so does this
// script. They are awaited at the end so their responses still get logged.
var background = new List<Task>();

try {
	// ---- --open-in: set the replay server's open time first, so everything below sees the show as coming soon until then ----
	if (openShowIn != null)
		await OpenShowInAsync(openShowIn.Value);

	// ---- the Pusher key and cluster from the site (modes that connect to Pusher), not waited for: step 8 waits for it ----
	if (runConfig.Mode >= 2 && !Vow.IsReplay && !runConfig.ListOnly) {
		pusherSettings = ReadPusherSettingsAsync();
		background.Add(pusherSettings);
	}

	// ---- has vow.app deployed new code since the last VowProbe run? (again every BuildCheckEverySeconds during the wait) Not waited for. ----
	if (!Vow.IsReplay && !runConfig.ListOnly)
		background.Add(CheckSiteBuildAsync());

	// ---- early check of the show name (again every ShowCheckEverySeconds during the wait) ----
	if (runConfig.Wait && !runConfig.ListOnly && runTime > DateTime.Now)
		await CheckShowNameAsync();

	// ---- wait ----
	// Inside the try so that stopping here still writes the log (in finally).
	if (runConfig.Wait && !runConfig.ListOnly && !WaitUntilRunTime())
		return 0;

	// 3. Which events exist, and are they open? (required)
	await Step3_GetEventsList(context);

	// ---- Exit Ramp ----
	if (runConfig.ListOnly) {
		foreach (var e in context.Events)
			Console.WriteLineEx($" - {e.Uuid} Starts At:{DateTimeOffset.Parse(e.StartsAt):yyyy-MM-dd HH:mm:ss}  {e.Status,-12} {e.SlotsAvailable,4} seats  {e.Name}");
		return 0;
	}

	// Select event.
	context.SelectedEvent
		= context.Events.Where(selector).FirstOrDefault()	// the one we want
		?? context.Events.Where(available).FirstOrDefault()	// fallback if desired one is unavailable
		?? throw new InvalidOperationException("No matching event is open with seats available. Use --list to see the events.");

	// Before it opens, the list omits journey_id (and capacity, register_url, ...), so poll until it appears.
	if (context.SelectedEvent.Status == "closed" && context.SelectedEvent.JourneyId == 0)
		throw new InvalidOperationException($"\"{context.SelectedEvent.Name}\" is closed. Nothing to wait for.");

	// fast mode: the auth check (Laravel cookies) and the Pusher connection (X-Socket-ID) go out now, while the polling runs, so they are done
	// by the open. Neither depends on the event. Neither throws (RunOptionalAsync).
	Task? early = runConfig.Mode == 4
		? Task.WhenAll(Step6_CheckAuthUser(context), Step8_ConnectPusher(context, keepAlive: true))
		: null;

	if (context.SelectedEvent.JourneyId == 0)
		await Step4_PollUntilOpen(context);

	Console.WriteLineEx($"[Green]   Selected Event: \"{context.SelectedEvent.Name}\" on {context.SelectedEvent.StartsAt}, status {context.SelectedEvent.Status}, {context.SelectedEvent.SlotsAvailable} seats [Restore](uuid {context.SelectedEvent.Uuid} journey {context.SelectedEvent.JourneyId} key {context.SelectedEvent.AccessKey ?? "(none)"})");
	Console.WriteLineEx($"   mode={runConfig.ModeNameColored} ({runConfig.ModeDescription})");

	// 5-6. What the browser does when the registration page opens. (full mode only; not proven required)
	// The page view is HTML from go.vow.app that the API cannot see, so nothing waits for it (it runs alongside the calls below).
	if (runConfig.Mode == 3) {
		pageView = Step5_OpenRegistrationPage(context);
		await Step6_CheckAuthUser(context);		// possible early call (see the step)
	}

	// 8 in partial mode: the Pusher connection (for X-Socket-ID on the RSVP and step 13), opened ALONGSIDE the journey load instead of after it,
	// so it adds little or no time before the RSVP. Never throws (a failure means no X-Socket-ID); at most 5 s (its timeout).
	Task? pusher = runConfig.Mode == 2 ? Step8_ConnectPusher(context) : null;

	// 7. Load the journey: sets the cookies and gives the step/action ids and the guest limit. (partial, full and fast modes; not proven required)
	if (runConfig.Mode == 2 || runConfig.Mode == 3)
		await Step7_LoadJourney(context);
	if (pusher != null)
		await pusher;

	// 7 in fast mode: started, NOT waited for. Only steps 12 and 13, after the RSVP, need it. A failure is reported and leaves Journey null.
	Task? journey = null;
	if (runConfig.Mode == 4) {
		journey = RunOptionalAsync(7, "load journey", () => Step7_LoadJourney(context));
		background.Add(journey);
		// The early calls were sent at least 15 s ago with the usual wait, so they are normally done. If the run started late they get a short wait.
		if (await Task.WhenAny(early!, Task.Delay(FastEarlyMaxWaitMs)) != early)
			WriteWarning($"the auth check or the Pusher connection had not finished {FastEarlyMaxWaitMs} ms after the open; the RSVP goes now without waiting for them"
				+ (context.SocketId == null ? " (no X-Socket-ID)." : "."));
	}

	// 8-10. Pusher connection and the "visitor clicked through the landing page" calls. (full mode only; not proven required)
	if (runConfig.Mode == 3) {
		await Step8_ConnectPusher(context);		// possible early call (see the step)
		// The page does not wait for these two reports (it does not await logInteraction), so they go out together, with no wait, and
		// the RSVP follows at once. Waiting for them cost two slow round trips before the RSVP (20.9 s against about 10 s with the replay
		// server under its default load).
		background.Add(Step9_LogLandingView(context));
		background.Add(Step10_LogContinueClick(context));
	}

	// ---- Exit Ramp ----
	if (!runConfig.Submit) {
		WriteStepLn(11, "submit RSVP", "dry run");
		Console.WriteLineEx($"   [Red]RSVP NOT submitted[Restore] (--no-submit was given)");
		//Console.WriteLineEx($"   PUT {Vow.ApiBase}/api/v2/events/{context.SelectedEvent.Uuid}/attendees/rsvp");
		//Console.WriteLineEx($"   {context.GetRsvpJson()}");
		return 0;
	}

	// 11. Register. (required)
	await Step11_SubmitRsvp(context);

	// 12-13. What the page does after the RSVP: reload the journey for the new attendee, then report the "YES" action with the attendee id.
	// (partial and full modes; it needs the journey's step and action ids) The report appears to be what makes the server send the confirmation
	// email (2026-10-08; see the step). It comes after the RSVP, so it costs no time getting the seat.
	if (runConfig.Mode >= 2)
		background.Add(journey == null ? ReportRsvpResult(context) : ReportAfterJourney(journey));
	async Task ReportAfterJourney(Task journeyLoad) { await journeyLoad; await ReportRsvpResult(context); }	// fast mode: steps 12-13 need the journey's ids

	return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) {
	// Control-C while polling (the message was printed by the handler).
	return 0;
}
catch (Exception ex) {
	Console.Error.WriteLine($"FAILED: {ex.Message}");
	return 1;
}
finally {
	ctrlCStopsCleanly = false;
	// Give a still-running page view and the log-interaction reports a few seconds to finish so their responses are in the log.
	// They never throw (RunOptionalAsync). Steps 12 and 13 (the confirmation email) run one after the other, each with up to OptionalTimeoutMs, and in
	// fast mode they first wait for the journey load, which has its own retries (up to JourneyBudgetSeconds). 10 s was too short: on the replay server
	// steps 12-13 took over 10 s and the run ended before step 13 was answered. Each call has its own time limit, so this is only a backstop.
	var stillRunning = background.Append(pageView).Where(t => t != null && !t.IsCompleted).Select(t => t!).ToList();
	if (stillRunning.Count > 0)
		await Task.WhenAny(Task.WhenAll(stillRunning), Task.Delay(TimeSpan.FromSeconds(BackgroundWaitSeconds + separateSeconds)));	// --separate adds its wait
	context.Pusher?.Dispose();

	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} SCRIPT COMPLETE");
	// how long it took, from the show's open time to the end of a successful run (a registered RSVP); to the console and to the log, just before the log file is written
	if (context.RsvpAccepted && showOpenTime != null) {
		DateTime finished = DateTime.Now;
		string took = $"Completed successfully {(finished - showOpenTime.Value).TotalSeconds:0.0} s after the show opened ({showOpenTime.Value:HH:mm:ss.fff}); the RSVP was accepted {(context.RsvpAcceptedAt!.Value - showOpenTime.Value).TotalSeconds:0.0} s after it opened.";
		Console.WriteLineEx($"[Green]{took}[Restore]");
		LogLn($"{finished:yyyy-MM-dd HH:mm:ss.fff} {took}");
	}
	string logPath = $"vow_{scriptStart:yyyy-MM-dd_HH-mm-ss}.log";
	lock (logItems)
		File.WriteAllText(logPath, string.Concat(logItems));
	Console.WriteLineEx($"Log written to {Path.GetFullPath(logPath)}");
}

// ==================================
// ======= Wait until Run Time ======
// ==================================
bool WaitUntilRunTime() {

	var now = DateTime.Now;
	if (runTime <= now) return true;

	if (!runConfig.Submit) {
		Console.WriteLineEx($"[Red]WARNING: The RSVP will NOT be submitted.[Restore] (--no-submit was given)\r\n");
	}

	ctrlCStopsCleanly = true;
	var redTimeSpan = TimeSpan.FromMinutes(5);
	DateTime opensAt = showOpenTime ?? runTime;   // the countdown's target (always known when there is a run time to wait for)
	var nextShowCheck = now.AddSeconds(ShowCheckEverySeconds);
	var nextBuildCheck = now.AddSeconds(BuildCheckEverySeconds);
	SetCursorVisible(false);	// the countdown rewrites its line twice a second; a visible cursor would flicker back and forth
	try {
		while (now < runTime && !stop.IsCancellationRequested) {
			if (now >= nextShowCheck && !runConfig.ListOnly) {	// not awaited: the countdown goes on while the list is fetched
				nextShowCheck = now.AddSeconds(ShowCheckEverySeconds);
				_ = CheckShowNameAsync();
			}
			if (now >= nextBuildCheck && !runConfig.ListOnly && !Vow.IsReplay) {	// not awaited either
				nextBuildCheck = now.AddSeconds(BuildCheckEverySeconds);
				_ = CheckSiteBuildAsync();
			}
			// The countdown shows the time to the show's OPENING; the wait itself ends at the run time, a little earlier (StartLeadMs()).
			TimeSpan remaining = runTime - now;
			TimeSpan toOpen = opensAt - now;
			string days = toOpen.Days > 0 ? $"{toOpen.Days} {(toOpen.Days == 1 ? "Day" : "Days")} " : "";
			countdownShowing = true;
			// trailing spaces: the line is rewritten in place, and it gets shorter when the days part goes
			Console.WriteEx($"\rShow Open In: [Bg::DarkBlue][{(toOpen < redTimeSpan ? "Red" : "Green")}]{days}{toOpen:hh\\:mm\\:ss}[Restore][Bg::Restore] at {opensAt:HH:mm:ss} on {opensAt:MMM d}  (Control-C to exit)      ");
			stop.Token.WaitHandle.WaitOne((int)Math.Min(remaining.TotalMilliseconds, 500));
			now = DateTime.Now;
		}
	}
	finally {
		SetCursorVisible(true);
	}
	ctrlCStopsCleanly = false;
	countdownShowing = false;
	Console.WriteLineEx("");
	if (!stop.IsCancellationRequested && opensAt > DateTime.Now)
		Console.WriteLineEx($"Starting now, {(opensAt - DateTime.Now).TotalSeconds:0} s before the show opens (mode {runConfig.ModeName}).");

	return !stop.IsCancellationRequested;
}

// A check that prints while the countdown is showing starts a new line first: the countdown is rewritten in place, so its line is left alone.
void LeaveCountdownLine() { if (countdownShowing) { countdownShowing = false; Console.WriteLineEx(""); } }

// Cosmetic: never throws (it fails when the output is redirected to a file or a pipe).
void SetCursorVisible(bool visible) {
	try { Console.CursorVisible = visible; }
	catch (Exception) { }
}

// Fetches the events list and says whether the chosen show (the same selector Step 3 will use) is in it. Prints only when the answer changes, so a
// check every minute stays quiet. A failure to check is reported but never stops the run: Step 3 asks again at the run time.
// The step line ("2. check the show name: GET ... -> 200") is printed by the first check, and later only when the request failed or the check
// found a problem that is new (the show is not in the list, the list is empty, the list could not be read).
async Task CheckShowNameAsync() {
	const int stepNumber = 2;
	const string stepName = "check the show name";
	void OwnLine() => LeaveCountdownLine();
	bool first = firstShowCheck;
	firstShowCheck = false;
	bool stepPrinted = false;
	ConsoleColor color;
	string message;
	Reply? reply = null;
	try {
		reply = await SendAsync(stepNumber, stepName, EventsListRequest(), TimeSpan.FromMilliseconds(PollTimeoutMs), quiet: true);
		if (first || !reply.Ok) { OwnLine(); WriteStepLn(stepNumber, stepName, reply.Details); stepPrinted = true; }
		List<VowEvent> events = ParseEvents(Require(reply).Body);
		// the shows found, one per line with " - " in front, with their status and start (local time): a show that has already started does not
		// match even when the name does
		string list = string.Concat(events.Select(e => $"\r\n - \"{e.Name}\" ({e.Status}, starts {DateTimeOffset.Parse(e.StartsAt).LocalDateTime:ddd MMM d HH:mm})"));
		List<VowEvent> matches = events.Where(selector).ToList();
		if (events.Count == 0) {
			color = ConsoleColor.Yellow;
			message = "Show check: the events list is empty (the shows are not posted yet). Will check again.";
		}
		else if (matches.Count == 0) {
			color = ConsoleColor.Red;
			message = $"Show check: NO EVENT MATCHES {selectorText}. Fix the profile's Show (or use --title) before the opening. The list has:{list}";
		}
		else {
			color = ConsoleColor.Green;
			message = $"Show check OK: \"{matches[0].Name}\" ({matches[0].Status}) will be used"
				+ (matches.Count > 1 ? $"; {matches.Count} events match, the first is taken." : ".") + $" The list has:{list}";
		}
	}
	catch (Exception ex) {
		color = ConsoleColor.Yellow;
		message = $"Show check: could not read the events list ({Excerpt(ex.Message, 120)}). Will try again.";
	}
	if (message == lastShowCheck) return;
	lastShowCheck = message;
	OwnLine();
	if (color != ConsoleColor.Green && reply != null && !stepPrinted) WriteStepLn(stepNumber, stepName, reply.Details);   // a new problem: show the request that found it
	Console.WriteLineEx($"[{color}]{message}[Restore]");
	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}");
}

// Compares the vow.app builds with the baseline that scripts/VowProbe.cs saved (scripts/VowProbe.baseline.json, its "Builds" lines): go.vow.app's
// build id (/_nuxt/builds/latest.json) and the script names of pro.vow.app/public/nbc. A difference means new code was deployed since the last probe
// run, and this script may no longer copy the site correctly: it says so in red, but it never stops the run (what changed may not matter).
// Prints only when the answer changes. Never throws.
async Task CheckSiteBuildAsync() {
	const int stepNumber = 2;
	ConsoleColor color;
	string message;
	string baselineFile = Path.Combine(ScriptsFolder(), "VowProbe.baseline.json");
	try {
		if (!File.Exists(baselineFile)) {
			color = ConsoleColor.Yellow;
			message = $"Build check: no VowProbe baseline ({baselineFile}); run \"dotnet run scripts/VowProbe.cs\" once to make one.";
		}
		else {
			using JsonDocument baseline = JsonDocument.Parse(File.ReadAllText(baselineFile));
			string takenAt = baseline.RootElement.GetProperty("TakenAt").GetString() ?? "?";
			string builds = string.Join("\n", baseline.RootElement.GetProperty("Facts").GetProperty("Builds").EnumerateArray().Select(e => e.GetString()));
			string knownGo = Regex.Match(builds, @"go\.vow\.app build (\S+)").Groups[1].Value;
			string knownPro = Regex.Match(builds, @"pro\.vow\.app scripts (.+)").Groups[1].Value.Trim();

			using JsonDocument latest = JsonDocument.Parse(Require(await SendAsync(stepNumber, "check the go.vow.app build",
				ApiRequest(HttpMethod.Get, $"{Vow.GoOrigin}/_nuxt/builds/latest.json", Vow.GoOrigin), TimeSpan.FromMilliseconds(OptionalTimeoutMs), quiet: true)).Body);
			string goBuild = latest.RootElement.GetProperty("id").GetString() ?? "";
			DateTime builtAt = DateTimeOffset.FromUnixTimeMilliseconds(latest.RootElement.GetProperty("timestamp").GetInt64()).LocalDateTime;
			string proPage = Require(await SendAsync(stepNumber, "check the pro.vow.app scripts", PageRequest($"{Vow.ProOrigin}/public/nbc"),
				TimeSpan.FromMilliseconds(OptionalTimeoutMs), quiet: true)).Body;
			string proScripts = string.Join(" ", Regex.Matches(proPage, "<script[^>]*src=\"/_nuxt/([^\"]+)\"").Select(m => m.Groups[1].Value));

			var changed = new List<string>();
			if (goBuild != knownGo) changed.Add($"go.vow.app (the registration page) has build {goBuild}, built {builtAt:ddd MMM d HH:mm}; the baseline has {knownGo}");
			if (proScripts != knownPro) changed.Add($"pro.vow.app (the show list) has scripts {proScripts}; the baseline has {knownPro}");
			if (changed.Count == 0) {
				color = ConsoleColor.Green;
				message = $"Build check OK: vow.app has the same code as in the VowProbe baseline of {takenAt} (go.vow.app build {goBuild[..Math.Min(8, goBuild.Length)]}).";
			}
			else {
				color = ConsoleColor.Red;
				message = $"Build check: VOW.APP HAS NEW CODE since the VowProbe baseline of {takenAt}. This script may not copy the site correctly any more."
					+ string.Concat(changed.Select(c => $"\r\n    {c}"))
					+ "\r\n    Run \"dotnet run scripts/VowProbe.cs\" to see what changed, and watch this run closely.";
			}
		}
	}
	catch (Exception ex) {
		color = ConsoleColor.Yellow;
		message = $"Build check: could not compare the builds ({Excerpt(ex.Message, 120)}). Will try again.";
	}
	if (message == lastBuildCheck) return;
	lastBuildCheck = message;
	LeaveCountdownLine();
	Console.WriteLineEx($"[{color}]{message}[Restore]");
	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}");
}

// The folder this script is in (scripts/), wherever it is run from: the compiler fills in the source file's path.
string ScriptsFolder([CallerFilePath] string sourceFile = "") => Path.GetDirectoryName(sourceFile)!;


// ================================
// ======== Required Steps ========
// ================================
// The step number is the order of execution. Numbers missing from this section are in the browser-mimicking section.

async Task Step3_GetEventsList(Context context) {
	// ---- Step 3: the events list. ----
	// GET /api/v2/public/by-url/{slug}/events   (docs/VOW_SNL_FLOW.md sections 4 and 11.2)
	// - uuid identifies the event in every later call; the journey id comes from register_url (see ParseEvents)
	// - status is "coming_soon" -> "open" -> "closed" (the front end shows a Register button only for "open")
	// The browser also sends X-Socket-ID here, but it has no socket yet on the first call ("undefined" was sent and accepted).
	// Read-only, so it is retried on a 5xx or network failure.
	string json = await SendWithRetryAsync(3, "get events list", EventsListRequest, TimeSpan.FromMilliseconds(PollTimeoutMs));
	context.Events = ParseEvents(json);
}

HttpRequestMessage EventsListRequest() =>
	ApiRequest(HttpMethod.Get, $"{Vow.ApiBase}/api/v2/public/by-url/{Vow.SnlSlug}/events", Vow.ProOrigin, accept: "application/json, text/plain, */*");

List<VowEvent> ParseEvents(string json) {
	EventsResponse response = JsonSerializer.Deserialize<EventsResponse>(json, JsonOptions)
		?? throw new InvalidOperationException("Events response was empty.");
	var events = response.Events
		.OrderBy(e => DateTimeOffset.Parse(e.StartsAt))
		.ToList();
	// Seen 2026-10-01 (saz/vow/snl_oct_01): once open, the list has status and register_url but NO journey_id,
	// so take the journey id from the end of register_url's PATH (.../journeys/{journey_id}).
	// Since 2026-12-03 register_url also has an access key: .../journeys/1594?key=Fsmv9M5q. The id is read from the path only (the query
	// string broke the old parse, and every run that day polled until the show closed), and the key is kept: every registration call sends it.
	foreach (var e in events) {
		if (e.RegisterUrl == null || !Uri.TryCreate(e.RegisterUrl, UriKind.Absolute, out Uri? url)) continue;
		if (e.JourneyId == 0 && int.TryParse(url.AbsolutePath.TrimEnd('/').Split('/')[^1], out int journeyId))
			e.JourneyId = journeyId;
		e.AccessKey = AccessKeyOf(url);
	}
	return events;
}

// The access key in a register_url (?key=Fsmv9M5q), or null if it has none. As the registration page does (PDifMX3y.js, 2026-12-03), anything after
// a "?" inside the value is not part of the key (the page accepts key=X?attendee=N).
string? AccessKeyOf(Uri url) {
	foreach (string part in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
		int eq = part.IndexOf('=');
		if (eq < 0 || Uri.UnescapeDataString(part[..eq]) != "key") continue;
		string key = Uri.UnescapeDataString(part[(eq + 1)..]).Split('?')[0];
		return key == "" ? null : key;
	}
	return null;
}

// The key as an extra query parameter ("&key=..." or "?key=..."), or "" when the event has no key (the replay server, or before 2026-12-03).
string KeyParam(VowEvent e, char separator) => e.AccessKey == null ? "" : $"{separator}key={Uri.EscapeDataString(e.AccessKey)}";

async Task Step4_PollUntilOpen(Context context, int intervalMs = 250, int maxInFlight = 4, int timeLimitMinutes = 15) {
	// ---- Step 4: wait for the selected event to open. ----
	// Seen 2026-10-01 at 09:46: while "coming_soon", each event has only uuid, name, starts_at, theme and status.
	// journey_id is needed for every later call, so re-read the list until the selected event has one (taken from register_url; see ParseEvents).
	// In the 2026-10-01 log the show was already open at 10:00:00.5, and the Dress Rehearsal was full by about 10:00:41.
	//
	// Polls OVERLAP: a new one starts every intervalMs even if earlier ones have not answered, up to maxInFlight at once.
	// So one slow response (the browser saw 2.2 s on this call at 10:00:12 on 2026-10-01) cannot hide the opening; the first
	// response that shows the event open wins. The list endpoint showed no rate limit (2,619 polls at ~3/s on 2026-10-01).
	// Each poll is a single attempt (no retry): a failure is logged and the next poll is already on its way.
	string uuid = context.SelectedEvent!.Uuid;
	var deadline = DateTime.Now.AddMinutes(timeLimitMinutes);
	int polls = 0;
	WriteWarning($"\"{context.SelectedEvent.Name}\" is {context.SelectedEvent.Status}. Polling every {intervalMs} ms "
		+ $"(up to {maxInFlight} at once) for up to {timeLimitMinutes} minutes (Control-C to exit).");
	LeaveCountdownLine();   // the status line starts on a line of its own

	// Each poll gives up after PollTimeoutMs (so a hung one frees its slot), and all polls still out are called off when this method ends (a winner, an error or Control-C).
	using var pollStop = new CancellationTokenSource();

	async Task<(int Number, List<VowEvent>? Events)> PollOnceAsync(int number) {
		try {
			// quiet: no line per poll on the console (the status line below says how it goes); every poll is still in the log
			string json = Require(await SendAsync(4, $"poll {number}", EventsListRequest(), TimeSpan.FromMilliseconds(PollTimeoutMs), pollStop.Token, quiet: true)).Body;
			return (number, ParseEvents(json));
		}
		catch (OperationCanceledException) when (pollStop.IsCancellationRequested) {
			return (number, null);	// called off because the polling is over
		}
		catch (Exception ex) {
			LeaveCountdownLine();
			Console.WriteLineEx($"   poll {number} failed ({Excerpt(ex.Message, 200)}); the others continue");
			return (number, null);
		}
	}

	// The polling's one status line, rewritten in place (like the countdown before it): the latest answer, the polls out, and the time to the
	// show's opening (or since it, if the list has not said "open" yet). Anything else printed meanwhile starts its own line (LeaveCountdownLine).
	void ShowPollStatus(int number, string status, int outNow) {
		string open = "";
		if (showOpenTime is DateTime opensAt) {
			TimeSpan toOpen = opensAt - DateTime.Now;
			open = toOpen >= TimeSpan.Zero
				? $"   Show Open In: [Bg::DarkBlue][{(toOpen < TimeSpan.FromMinutes(5) ? "Red" : "Green")}]{toOpen:hh\\:mm\\:ss}[Restore][Bg::Restore]"
				: $"   the show opened {(-toOpen).TotalSeconds:0.0} s ago";
		}
		countdownShowing = true;
		Console.WriteEx($"\r4. [Blue]poll[Restore] {number}: {status}, {outNow} out{open}        ");
	}

	// Control-C stops the polling with an OperationCanceledException (caught in the main block, which writes the log).
	// Polls still in flight when this returns are called off (pollStop in the finally below); the call-off is logged as "canceled".
	ctrlCStopsCleanly = true;
	var cancelled = Task.Delay(Timeout.Infinite, stop.Token);
	var inFlight = new List<Task<(int Number, List<VowEvent>? Events)>>();
	var nextStart = DateTime.Now.AddMilliseconds(intervalMs);
	try {
		while (true) {
			if (DateTime.Now > deadline)
				throw new InvalidOperationException($"The event did not open within {timeLimitMinutes} minutes ({polls} polls).");

			if (inFlight.Count < maxInFlight && DateTime.Now >= nextStart) {
				inFlight.Add(PollOnceAsync(++polls));
				nextStart = DateTime.Now.AddMilliseconds(intervalMs);
			}

			// Wake for whichever comes first: a poll answering, the time to start the next poll (only if there is room), or Control-C.
			var waitFor = new List<Task>(inFlight) { cancelled };
			if (inFlight.Count < maxInFlight)
				waitFor.Add(Task.Delay(Math.Max(1, (int)(nextStart - DateTime.Now).TotalMilliseconds)));
			await Task.WhenAny(waitFor);
			stop.Token.ThrowIfCancellationRequested();

			foreach (var done in inFlight.Where(t => t.IsCompleted).ToList()) {
				inFlight.Remove(done);
				var (number, events) = done.Result;
				if (events == null) continue;	// failed; already reported
				VowEvent? current = events.FirstOrDefault(e => e.Uuid == uuid);
				if (current == null)
					throw new InvalidOperationException($"The selected event {uuid} is no longer in the list.");
				// After registration ends (seen 2026-10-01 at 10:02:29) the status is "closed" and register_url is gone again; it does not reopen.
				if (current.Status == "closed")
					throw new InvalidOperationException($"\"{current.Name}\" is closed. Nothing to wait for.");
				if (current.JourneyId != 0) {
					context.Events = events;
					context.SelectedEvent = current;
					ShowPollStatus(number, current.Status, inFlight.Count);
					LeaveCountdownLine();
					Console.WriteLineEx($"   open in poll {number} (of {polls} started): status {current.Status}, journey {current.JourneyId}");
					return;
				}
				ShowPollStatus(number, current.Status, inFlight.Count);
			}
		}
	}
	finally {
		ctrlCStopsCleanly = false;
		pollStop.Cancel();
		LeaveCountdownLine();   // the status line ends here (a closed show, the time limit, Control-C)
	}
}

async Task Step7_LoadJourney(Context context) {
	// ---- Step 7: load the journey (what the registration page does on load). ----
	// GET /api/v2/events/{uuid}/journeys/{journey_id}/load-for-visitor   (docs/VOW_SNL_FLOW.md 5.2)
	// - Sets the Laravel cookies (XSRF-TOKEN, vow_session, ...) that later calls send back; the cookie jar keeps them.
	// - Gives the ids we need: landing step, RSVP step, the "Continue" action, and max_plus_ones (guest limit).
	// Step ids change every week (they belong to the journey), so they are read here and never hard-coded.
	VowEvent selected = context.SelectedEvent!;
	string json = await SendWithRetryAsync(7, "load journey",
		() => ApiRequest(HttpMethod.Get, $"{Vow.ApiBase}/api/v2/events/{selected.Uuid}/journeys/{selected.JourneyId}/load-for-visitor{KeyParam(selected, '?')}", Vow.GoOrigin),
		TimeSpan.FromMilliseconds(JourneyTimeoutMs), JourneyBudgetSeconds);
	context.Journey = JsonSerializer.Deserialize<JourneyResponse>(json, JsonOptions)
		?? throw new InvalidOperationException("Journey response was empty.");

	Journey journey = context.Journey.Journey;
	JourneyStep? landing = journey.Steps.FirstOrDefault(s => s.IsRoot);
	JourneyStep? rsvp = journey.Steps.FirstOrDefault(s => s.Type == "rsvp");
	Console.WriteLineEx($"   capacity {journey.Capacity}, signed up {journey.SignupCount}, over capacity: {context.Journey.IsOverCapacity}");
	Console.WriteLineEx($"   landing step {landing?.Id}, rsvp step {rsvp?.Id} (max plus-ones {rsvp?.Options?.MaxPlusOnes}), closed step {journey.CapacityStepId}");
	if (context.Journey.IsOverCapacity)
		WriteWarning("The server reports the event is over capacity; the RSVP will probably be refused.");
}

async Task Step11_SubmitRsvp(Context context) {
	// ---- Step 11: submit the registration. ----
	// PUT /api/v2/events/{uuid}/attendees/rsvp   (docs/VOW_SNL_FLOW.md 5.4)
	// - Never hedged (no duplicates in flight). Retried only after a 5xx or a network error, up to RsvpMaxAttempts tries RsvpRetryDelayMs apart, and
	//   not when x-ratelimit-remaining is below RsvpMinRateRemaining: the endpoint is rate limited (x-ratelimit-limit: 10 per window, window and key
	//   unknown), every try counts against it, and a retry of a request that may have succeeded could double-register (the site says only the
	//   latest request counts for a date, but that is not proven here). 4xx answers (422 full, 429 rate limited, ...) are never retried.
	// - 422 {"error":"This event is full.","capacity_full":true,"capacity_step_id":N} means sold out (seen in the capture).
	// - 429 would mean the rate limit was hit (not seen). Do not retry immediately; wait for Retry-After.
	// - Success (2xx, captured 2026-10-08): the booking reference, the show and the place(s) in line are printed from the body.
	VowEvent selected = context.SelectedEvent!;
	Reply reply;
	for (int attempt = 1; ; attempt++) {
		// a request can only be sent once, so each try builds a new one
		var request = ApiRequest(HttpMethod.Put, $"{Vow.ApiBase}/api/v2/events/{selected.Uuid}/attendees/rsvp", Vow.GoOrigin,
			json: context.GetRsvpJson(), useSocketId: true);
		try {
			reply = await SendAsync(11, "submit RSVP", request);
		}
		catch (Exception ex) when (attempt < RsvpMaxAttempts && IsRetryable(ex)) {
			Console.WriteLineEx($"   RSVP try {attempt} of {RsvpMaxAttempts} got no answer ({ex.Message}); it may or may not have reached the server. Trying again in {RsvpRetryDelayMs} ms");
			await Task.Delay(RsvpRetryDelayMs);
			continue;
		}
		if ((int)reply.Status < 500 || attempt >= RsvpMaxAttempts)
			break;
		if (int.TryParse(reply.RateRemaining, out int left) && left < RsvpMinRateRemaining) {
			Console.WriteLineEx($"   RSVP try {attempt} returned {(int)reply.Status}, but only {left} requests are left in the rate limit (less than {RsvpMinRateRemaining}): not trying again.");
			break;
		}
		Console.WriteLineEx($"   RSVP try {attempt} of {RsvpMaxAttempts} returned {(int)reply.Status}; trying again in {RsvpRetryDelayMs} ms");
		await Task.Delay(RsvpRetryDelayMs);
	}

	if (reply.Ok) {
		context.RsvpAccepted = true;
		context.RsvpAcceptedAt = DateTime.Now;
		// {"attendees":{"created":[{"id":398341,"is_primary":true,"registration_reference":"YQSIESJLKTI",...},{guest...}]},...}  (2026-10-08)
		List<RsvpAttendee>? created = null;
		try {
			created = JsonSerializer.Deserialize<RsvpResponse>(reply.Body, JsonOptions)?.Attendees?.Created;
			context.AttendeeId = (created?.FirstOrDefault(a => a.IsPrimary) ?? created?.FirstOrDefault())?.Id;
		}
		catch (JsonException) { }
		var primary = created?.FirstOrDefault(a => a.IsPrimary) ?? created?.FirstOrDefault();
		// The place in line, one number per person (registrant first, then plus-ones).
		var places = (created ?? []).Where(a => a.RegistrationSequenceNumber != null)
			.OrderByDescending(a => a.IsPrimary).Select(a => a.RegistrationSequenceNumber!.Value).ToList();
		if (primary == null) {   // not the shape seen on 2026-10-08: show what came back
			Console.WriteLineEx($"[Yellow]   registered (2xx), but the answer has no attendees. Body: {Excerpt(reply.Body, 1000)}[Restore]");
			return;
		}
		Console.WriteLine();   // blank lines around the result so a success stands out
		Console.WriteLineEx($"[Green]   REGISTERED for {selected.Name}[Restore]");
		// The values themselves are black on light blue so they stand out; the rest of the line is light blue.
		const string Hi = "[Black][Bg::Cyan]", HiEnd = "[Cyan][Bg::Restore]";
		string reference = primary.RegistrationReference is string r ? $"{Hi}{r}{HiEnd}" : "(not found in the response)";
		string numbers = places.Count > 0 ? $"{Hi}{string.Join(", ", places)}{HiEnd}" : "(not found in the response)";
		Console.WriteLineEx($"[Cyan]   Booking reference: {reference}[Restore]");
		Console.WriteLineEx($"[Cyan]   In our standby reservation line, your number(s) are: {numbers}.[Restore]");
		Console.WriteLine();
		return;
	}

	if ((int)reply.Status == 429)
		throw new HttpRequestException($"11. submit RSVP was rate limited (429). Retry-After: {reply.RetryAfter ?? "(not given)"}. Not retrying.", null, reply.Status);

	if ((int)reply.Status == 422 && reply.Body.Contains("capacity_full", StringComparison.Ordinal))
		throw new InvalidOperationException($"The event is full: {Excerpt(reply.Body, 300)}");

	throw new HttpRequestException($"11. submit RSVP returned {(int)reply.Status} {reply.Status}: {Excerpt(reply.Body, 300)}", null, reply.Status);
}


// =======================================
// ==  Browser-mimicking steps (not proven required)  ==
// =======================================
// Calls the browser makes that no captured call is known to depend on. That does NOT mean they are unnecessary: on 2026-09-24 the RSVP gave
// the same "event is full" answer with or without them, but only a full event was available to test against.
// Sent only in full mode, except step 8 (Pusher, for X-Socket-ID) and steps 12 and 13 (the second appears to trigger the confirmation email), which are also sent in partial mode. A failure is logged and ignored.

async Task Step5_OpenRegistrationPage(Context context) {
	// ---- Step 5: open the registration page (the register_url the Register button links to). ----
	// GET https://go.vow.app/event/{uuid}/journeys/{journey_id}  -> the Nuxt single-page-app shell. Only load balancer cookies are set.
	VowEvent selected = context.SelectedEvent!;
	await RunOptionalAsync(5, "open registration page", async () => {
		var request = PageRequest($"{Vow.GoOrigin}/event/{selected.Uuid}/journeys/{selected.JourneyId}{KeyParam(selected, '?')}");
		Require(await SendAsync(5, "open registration page", request, TimeSpan.FromMilliseconds(OptionalTimeoutMs)));
	});
}

// A page opened in the browser's address bar (a navigation), as opposed to the API calls (ApiRequest).
HttpRequestMessage PageRequest(string url) {
	var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
	AddBrowserHeaders(request);
	request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/apng,*/*;q=0.8");
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
	request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
	return request;
}

// Reads the Pusher app key and cluster from go.vow.app's page settings (window.__NUXT__.config: VUE_APP_PUSHER_APP_KEY and VUE_APP_PUSHER_APP_CLUSTER).
// Every go.vow.app page has them, so the home page is read: the show's own page is not known before the open. With this the run follows vow.app if it
// moves to another Pusher account. Never throws: on any failure the built-in values (Vow.BuiltInPusherKey and Vow.BuiltInPusherCluster) are used.
async Task ReadPusherSettingsAsync() {
	const int stepNumber = 2;
	const string stepName = "read the Pusher settings";
	ConsoleColor color = ConsoleColor.Yellow;
	string message;
	try {
		var reply = await SendAsync(stepNumber, stepName, PageRequest($"{Vow.GoOrigin}/"), TimeSpan.FromMilliseconds(PusherSettingsTimeoutMs), quiet: true);
		string page = Require(reply).Body;
		string key = Regex.Match(page, "VUE_APP_PUSHER_APP_KEY:\"([^\"]+)\"").Groups[1].Value;
		string cluster = Regex.Match(page, "VUE_APP_PUSHER_APP_CLUSTER:\"([^\"]+)\"").Groups[1].Value;
		if (key == "" || cluster == "")
			throw new InvalidOperationException("the page has no VUE_APP_PUSHER_APP_KEY or VUE_APP_PUSHER_APP_CLUSTER");
		Vow.PusherKey = key;
		Vow.PusherCluster = cluster;
		bool same = key == Vow.BuiltInPusherKey && cluster == Vow.BuiltInPusherCluster;
		if (same) color = ConsoleColor.Green;
		message = same
			? $"Pusher settings from {Vow.GoOrigin}: key {key}, cluster {cluster} (the same as the built-in ones)."
			: $"Pusher settings from {Vow.GoOrigin}: key {key}, cluster {cluster}: CHANGED (built in: key {Vow.BuiltInPusherKey}, cluster {Vow.BuiltInPusherCluster}). The new ones are used; update Vow.BuiltInPusherKey/Cluster.";
	}
	catch (Exception ex) {
		message = $"Pusher settings: could not read them from {Vow.GoOrigin} ({Excerpt(ex.Message, 120)}); the built-in ones are used (key {Vow.PusherKey}, cluster {Vow.PusherCluster}).";
	}
	LeaveCountdownLine();
	Console.WriteLineEx($"[{color}]{message}[Restore]");
	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}");
}

async Task Step6_CheckAuthUser(Context context) {
	// ---- Step 6: ask who is logged in. ----
	// GET /api/auth/user -> 401 {"message":"Unauthenticated."} for an anonymous visitor. That is the expected answer here.
	// POSSIBLE EARLY CALL: the URL has no event or journey and an anonymous visitor always gets 401, so this could be sent before the
	// event opens (during the polling). Its only side effect is setting the Laravel cookies, which last 15 days. Kept after the opening
	// for now because that is the browser's order (a server comparing timestamps could notice the difference). Untested either way.
	await RunOptionalAsync(6, "check auth user", async () => {
		await SendAsync(6, "check auth user (401 expected)", ApiRequest(HttpMethod.Get, $"{Vow.ApiBase}/api/auth/user", Vow.GoOrigin), TimeSpan.FromMilliseconds(OptionalTimeoutMs));
	});
}

// keepAlive (fast mode, which connects before the open): keep reading the socket and answer Pusher's pings, so it is not closed as idle.
async Task Step8_ConnectPusher(Context context, bool keepAlive = false) {
	// ---- Step 8: open the Pusher WebSocket and read the socket id. ----
	// POSSIBLE EARLY CALL: the socket id comes from Pusher, not vow.app, and has nothing to do with the event, so this could be sent
	// before the event opens. Catch: Pusher closes the socket after activity_timeout (120 s) without traffic, and this method never
	// answers keep-alives, so an early connection must be made less than ~2 minutes before the RSVP, or must send {"event":"pusher:ping"}
	// (and answer pings). Whether the server checks that the id belongs to a live socket is unknown (a made-up id was accepted on a full event).
	// Kept after the opening for now, in the browser's order.
	// docs/VOW_SNL_FLOW.md 5.6. The first message from the server is
	//   {"event":"pusher:connection_established","data":"{\"socket_id\":\"1677674.4468990\",\"activity_timeout\":120}"}
	// The socket id is sent as X-Socket-ID on the log-interaction and RSVP calls (Laravel uses it to skip the sender when it broadcasts).
	// No channel is subscribed to in the capture, so the socket only needs to stay open; it is disposed when the script ends.
	if (Vow.IsReplay) { WriteStepLn(8, "connect pusher", "skipped (the replay server has no Pusher; no X-Socket-ID is sent)"); return; }
	if (pusherSettings != null) await pusherSettings;	// the key and cluster read from the site; normally done long before (it never throws)
	await RunOptionalAsync(8, "connect pusher", async () => {
		var socket = new ClientWebSocket();
		socket.Options.SetRequestHeader("Origin", Vow.GoOrigin);
		socket.Options.SetRequestHeader("User-Agent", Vow.UserAgent);
		context.Pusher = socket;

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		await socket.ConnectAsync(new Uri(Vow.PusherUrl), timeout.Token);
		var buffer = new byte[4096];
		WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, timeout.Token);
		string message = Encoding.UTF8.GetString(buffer, 0, result.Count);

		using JsonDocument outer = JsonDocument.Parse(message);
		string? eventName = outer.RootElement.GetProperty("event").GetString();
		if (eventName != "pusher:connection_established")
			throw new InvalidOperationException($"Unexpected first Pusher message: {Excerpt(message, 200)}");
		using JsonDocument inner = JsonDocument.Parse(outer.RootElement.GetProperty("data").GetString()!);
		context.SocketId = inner.RootElement.GetProperty("socket_id").GetString();
		WriteStepLn(8, "connect pusher", $"connected, socket id {context.SocketId}{(keepAlive ? " (kept alive)" : "")}");
		if (keepAlive)
			_ = KeepPusherAliveAsync(socket);
	});
}

// Reads the Pusher socket until it closes and answers each {"event":"pusher:ping"} with pusher:pong, as pusher-js does. Pusher pings a socket that
// has been quiet for activity_timeout (120 s) and closes it if no pong comes. This is the only reader of the socket, and the only sender after the
// connection is made, so reads and writes never overlap. Ends quietly when the socket closes or is disposed at the end of the run.
async Task KeepPusherAliveAsync(ClientWebSocket socket) {
	var buffer = new byte[4096];
	byte[] pong = Encoding.UTF8.GetBytes("{\"event\":\"pusher:pong\",\"data\":{}}");
	try {
		while (socket.State == WebSocketState.Open) {
			WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, CancellationToken.None);
			if (result.MessageType == WebSocketMessageType.Close) return;
			string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
			lock (logItems) LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} PUSHER received: {Excerpt(message, 300)}");
			if (message.Contains("\"pusher:ping\"", StringComparison.Ordinal)) {
				await socket.SendAsync(pong, WebSocketMessageType.Text, true, CancellationToken.None);
				lock (logItems) LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} PUSHER sent pusher:pong");
			}
		}
	}
	catch (Exception) { }   // closed or disposed
}

async Task Step9_LogLandingView(Context context) {
	// ---- Step 9: report the landing page as the visitor's current step. ----
	JourneyStep? landing = context.Journey?.Journey.Steps.FirstOrDefault(s => s.IsRoot);
	if (landing == null) return;
	await LogInteractionAsync(9, "log landing view", landing.Id, actionId: null);
}

async Task Step10_LogContinueClick(Context context) {
	// ---- Step 10: report the click on "Continue" (landing -> RSVP form). ----
	// The action id is the journey action that goes from the landing step to the RSVP step (function "to", label "Continue").
	Journey? journey = context.Journey?.Journey;
	JourneyStep? landing = journey?.Steps.FirstOrDefault(s => s.IsRoot);
	JourneyStep? rsvp = journey?.Steps.FirstOrDefault(s => s.Type == "rsvp");
	JourneyAction? cont = journey?.Actions.FirstOrDefault(a => a.From == landing?.Id && a.To == rsvp?.Id);
	if (rsvp == null) return;
	await LogInteractionAsync(10, "log continue click", rsvp.Id, cont?.Id.ToString());
}

// Steps 12 and 13 together, one after the other: what the page does after the RSVP answer (partial, full and fast modes).
// --separate=SECONDS puts a wait between them after a successful RSVP, to find which one triggers the confirmation email: the times printed
// here are compared with the time the email arrives.
async Task ReportRsvpResult(Context context) {
	await Step12_LoadJourneyForAttendee(context);
	if (separateSeconds > 0 && context.RsvpAccepted) {
		string note = $"--separate: step 12 done at {DateTime.Now:HH:mm:ss}. Waiting {separateSeconds} s before step 13 (at about {DateTime.Now.AddSeconds(separateSeconds):HH:mm:ss}). "
			+ "Note when the confirmation email arrives. Do NOT stop the run: step 13 may be what sends the email.";
		Console.WriteLineEx($"[Yellow]   {note}[Restore]");
		lock (logItems) LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {note}");
		await Task.Delay(TimeSpan.FromSeconds(separateSeconds));
		string sending = $"--separate: sending step 13 at {DateTime.Now:HH:mm:ss}.";
		Console.WriteLineEx($"[Yellow]   {sending}[Restore]");
		lock (logItems) LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {sending}");
	}
	await Step13_LogRsvpResult(context);
}

async Task Step12_LoadJourneyForAttendee(Context context) {
	// ---- Step 12: the journey again, now with the new attendee in "attendees". ----
	// GET load-for-visitor?attendee={id}. After a success (saz/vow/snl_oct_08/snl_oct_08.saz, 2026-10-08) the page sends this, then step 13.
	// Whether it is needed for the confirmation email is not known (the script sent both when the email came).
	if (!context.RsvpAccepted || context.AttendeeId == null) return;
	VowEvent selected = context.SelectedEvent!;
	await RunOptionalAsync(12, "load journey for attendee", async () => {
		Require(await SendAsync(12, "load journey for attendee", ApiRequest(HttpMethod.Get,
			$"{Vow.ApiBase}/api/v2/events/{selected.Uuid}/journeys/{selected.JourneyId}/load-for-visitor?attendee={context.AttendeeId}{KeyParam(selected, '&')}", Vow.GoOrigin),
			TimeSpan.FromMilliseconds(OptionalTimeoutMs)));
	});
}

async Task Step13_LogRsvpResult(Context context) {
	// ---- Step 13: report the result of the RSVP (log-interaction). ----
	// After a full-event 422 the browser logged the closed step (journey.capacity_step_id) with a null action (2026-09-24).
	// After a success (2026-10-08) it logs {"attendee_id":N,"step_id":<rsvp_yes target>,"action_id":<rsvp_yes id, a NUMBER>,"session":...}.
	// This step MATTERS: on 2026-10-08 the script sent it with no attendee_id and a null action_id, and no confirmation email came. Sending
	// steps 12 and 13 by hand afterwards (same session and socket id) produced the email.
	Journey? journey = context.Journey?.Journey;
	JourneyStep? rsvp = journey?.Steps.FirstOrDefault(s => s.Type == "rsvp");
	JourneyAction? yes = journey?.Actions.FirstOrDefault(a => a.From == rsvp?.Id && a.Function == "rsvp_yes");
	if (!context.RsvpAccepted) {
		if (journey != null)
			await LogInteractionAsync(13, "log rsvp result", journey.CapacityStepId, actionId: null);
		return;
	}
	if (yes == null) { WriteWarning("13. log rsvp result: the journey has no rsvp_yes action; not sent (the confirmation email may not be sent)."); return; }
	if (context.AttendeeId == null) WriteWarning("13. the RSVP response had no attendee id; this report is sent without it (the confirmation email may not be sent).");
	await LogInteractionAsync(13, "log rsvp result", yes.To, actionId: yes.Id, attendeeId: context.AttendeeId);
}


// =======================================
// ========  Helpers  ====================
// =======================================

// The next Thursday (today if it is Thursday) at 10:00 local time plus msOffset, which may be negative (start before 10:00).
DateTime GetNextThursday10Am(int msOffset) {
	DateTime now = DateTime.Now;
	int daysFromNow = ((7 + (int)DayOfWeek.Thursday - (int)now.DayOfWeek) % 7);
	DateTime targetDate = now.Date.AddDays(daysFromNow);
	return targetDate.AddHours(10).AddMilliseconds(msOffset);
}

// The one status line of a numbered step ("11. submit RSVP: PUT ... -> 200"): the number, the step name in blue, then the details. Called once per step; the
// extra lines a step prints (results, retries, warnings) are not step lines.
// Both start a new line first if the countdown or the polling status line is showing (they can come from calls running alongside it).
void WriteStepLn(int stepNum, string stepName, string details) { LeaveCountdownLine(); Console.WriteLineEx($"{stepNum}. [Blue]{stepName}[Restore]: {details}"); }

void WriteWarning(string message) {
	LeaveCountdownLine();
	Console.WriteLineEx($"[Red]   WARNING: [Restore]{message}");
}

// Replay server only (--open-in): GET /__replay/open-in/N. The reply says when the show opens and the new ids.
async Task OpenShowInAsync(double seconds) {
	string path = $"/__replay/open-in/{seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
	string label = $"open the replay server's show in {seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} s";
	using var request = new HttpRequestMessage(HttpMethod.Get, Vow.ApiBase + path);
	DateTime opensAt = DateTime.Now.AddSeconds(seconds);   // when the server will open the show (it counts from the moment it gets the request)
	using var response = await http.SendAsync(request);
	string body = await response.Content.ReadAsStringAsync();
	WriteStepLn(1, label, $"GET {path} -> {(int)response.StatusCode}");
	foreach (string line in body.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).Take(10))   // the server puts each show's ids on a line of its own
		Console.WriteLineEx($"   {Excerpt(line, 300)}");
	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} 1. {label}: {(int)response.StatusCode} {body}");
	if (!response.IsSuccessStatusCode)
		throw new InvalidOperationException($"The replay server did not accept {path}: {(int)response.StatusCode} {Excerpt(body, 200)}");
	// the run time becomes this open time, less the usual lead, so the wait for the run time ends just before it (the "Show Open In:" countdown counts to the open time itself)
	runTime = opensAt.AddMilliseconds(-StartLeadMs());
	showOpenTime = opensAt;
	Console.WriteLineEx($"   run time set to {runTime:HH:mm:ss.fff}; the show opens at {opensAt:HH:mm:ss.fff}");
	LogLn($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} run time set to {runTime:HH:mm:ss.fff}; the show opens at {opensAt:HH:mm:ss.fff}");
}

string Excerpt(string text, int max) => text.Length > max ? text[..max] + "..." : text;

// Headers a Chrome browser adds to every request.
void AddBrowserHeaders(HttpRequestMessage request) {
	request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
	request.Headers.TryAddWithoutValidation("sec-ch-ua", Vow.SecChUa);
	request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
	request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
	request.Headers.TryAddWithoutValidation("User-Agent", Vow.UserAgent);
}

// A cross-origin XHR/fetch to api.vow.app, as the vow.app front ends send it.
// origin is the front end that makes the call: https://go.vow.app (registration) or https://pro.vow.app (listing).
HttpRequestMessage ApiRequest(HttpMethod method, string url, string origin, string? json = null, string accept = "application/json", bool useSocketId = false) {
	// HTTP/2 (falls back to HTTP/1.1 if the server refuses); see the HttpClientHandler setup.
	var request = new HttpRequestMessage(method, url) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
	AddBrowserHeaders(request);
	request.Headers.Referrer = new Uri(origin + "/");
	request.Headers.TryAddWithoutValidation("Origin", origin);
	request.Headers.TryAddWithoutValidation("Accept", accept);
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
	request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
	if (useSocketId && context.SocketId != null)
		request.Headers.TryAddWithoutValidation("X-Socket-ID", context.SocketId);
	if (json != null)
		request.Content = new StringContent(json, Encoding.UTF8, "application/json");
	return request;
}

// Logs the request (timestamp, id, step, method, url, headers, cookies, body) as one entry.
// The caller creates the id so it can also log the response under the same id.
async Task LogRequestAsync(Guid requestId, string label, HttpRequestMessage request) {
	string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
	var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
		.Select(h => $"{h.Key}: {string.Join(", ", h.Value)}");
	string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync();

	var entry = new StringBuilder();
	entry.AppendLine($"{timestamp} REQUEST {requestId} [{label}]");
	entry.AppendLine($"{request.Method} {request.RequestUri}");
	foreach (string header in headers)
		entry.AppendLine(header);
	// The handler adds the Cookie header after this point, so read what it will send from the jar.
	string cookies = context.CookieJar.GetCookieHeader(request.RequestUri!);
	entry.AppendLine($"Cookie: {(cookies == "" ? "(none)" : cookies)}");
	entry.AppendLine();
	entry.Append(body);
	lock (logItems)
		LogLn(entry.ToString());
}

// Logs the response (timestamp, id, elapsed, status, headers, body) as one entry, under the id its request was logged with.
void LogResponse(Guid requestId, TimeSpan elapsed, HttpResponseMessage response, string body) {
	string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
	var headers = response.Headers.Concat(response.Content.Headers)
		.Select(h => $"{h.Key}: {string.Join(", ", h.Value)}");

	var entry = new StringBuilder();
	entry.AppendLine($"{timestamp} RESPONSE {requestId} after {elapsed.TotalMilliseconds:N0} ms");
	entry.AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.StatusCode}");
	foreach (string header in headers)
		entry.AppendLine(header);
	entry.AppendLine();
	entry.Append(body);
	lock (logItems)
		LogLn(entry.ToString());
}

// Logs a request that got no response (timeout or network error), under the id its request was logged with.
void LogNoResponse(Guid requestId, TimeSpan elapsed, Exception ex) {
	string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
	string reason = ex switch {
		TaskCanceledException { InnerException: TimeoutException } => "timed out",
		OperationCanceledException => "canceled",
		_ => "failed",
	};

	var entry = new StringBuilder();
	entry.AppendLine($"{timestamp} NO RESPONSE {requestId} after {elapsed.TotalMilliseconds:N0} ms");
	entry.AppendLine(reason);
	for (Exception? e = ex; e != null; e = e.InnerException)
		entry.AppendLine($"{e.GetType().Name}: {e.Message}");
	lock (logItems)
		LogLn(entry.ToString());
}

// Sends the request, prints one line, and returns the reply. Never throws on a status code (the caller decides).
// timeout: give up if there is no complete answer (headers and body) within this time; the failure is a TaskCanceledException with a TimeoutException
//          inside, which IsRetryable counts as retryable. null = HttpClient's own 100 s.
// cancel:  lets the caller call the request off (a poll that is no longer needed); that is an OperationCanceledException, not a timeout.
// quiet: do not print the step line; the caller prints it (reply.Details) when it wants to. The request and the answer are logged as always.
async Task<Reply> SendAsync(int stepNumber, string label, HttpRequestMessage request, TimeSpan? timeout = null, CancellationToken cancel = default, bool quiet = false) {
	Guid requestId = Guid.NewGuid();
	await LogRequestAsync(requestId, $"{stepNumber}. {label}", request);   // the log keeps the numbered name
	var stopwatch = System.Diagnostics.Stopwatch.StartNew();
	HttpResponseMessage response;
	string body;
	using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
	if (timeout != null) limit.CancelAfter(timeout.Value);
	try {
		response = await http.SendAsync(request, limit.Token);
		body = await response.Content.ReadAsStringAsync(limit.Token);
	}
	catch (OperationCanceledException) when (timeout != null && limit.IsCancellationRequested && !cancel.IsCancellationRequested) {
		var timedOut = new TaskCanceledException($"no answer within {timeout.Value.TotalSeconds:0.#} s", new TimeoutException());
		LogNoResponse(requestId, stopwatch.Elapsed, timedOut);
		throw timedOut;
	}
	catch (Exception ex) {
		LogNoResponse(requestId, stopwatch.Elapsed, ex);
		throw;
	}
	using var _ = response;
	LogResponse(requestId, stopwatch.Elapsed, response, body);
	string? rateRemaining = response.Headers.TryGetValues("x-ratelimit-remaining", out var rem) ? rem.First() : null;
	string? rateLimit = response.Headers.TryGetValues("x-ratelimit-limit", out var lim) ? lim.First() : null;
	string? retryAfter = response.Headers.TryGetValues("Retry-After", out var retry) ? retry.First() : null;
	string rate = rateLimit != null ? $"  [rate limit {rateRemaining ?? "?"}/{rateLimit} left]" : "";
	string details = $"{request.Method} {request.RequestUri!.AbsolutePath} -> {(int)response.StatusCode}{rate}";
	if (!quiet) WriteStepLn(stepNumber, label, details);
	return new Reply(response.StatusCode, body, rateRemaining, retryAfter, details);
}

// Any non-2xx throws (with the status attached so retries can tell a 5xx from a 4xx).
Reply Require(Reply reply) {
	if (reply.Ok)
		return reply;
	string hint = (int)reply.Status >= 500 && reply.RetryAfter != null ? $" (server asks to retry after {reply.RetryAfter} seconds)" : "";
	throw new HttpRequestException($"returned {(int)reply.Status} {reply.Status}{hint}: {Excerpt(reply.Body, 300)}", null, reply.Status);
}

// For READ-ONLY steps only: retries after a 5xx or a network error, one at a time (no duplicates in flight), RetryDelayMs apart, for up to
// RetryBudgetSeconds from the first try. Never use this for the RSVP: it has its own, stricter retry in Step11_SubmitRsvp (rate limit,
// docs/VOW_SNL_FLOW.md 5.4).
async Task<string> SendWithRetryAsync(int stepNumber, string label, Func<HttpRequestMessage> makeRequest, TimeSpan? timeout = null, int budgetSeconds = RetryBudgetSeconds) {
	var budget = System.Diagnostics.Stopwatch.StartNew();
	for (int attempt = 1; ; attempt++) {
		try {
			return Require(await SendAsync(stepNumber, label, makeRequest(), timeout)).Body;
		}
		catch (Exception ex) when (IsRetryable(ex) && budget.Elapsed < TimeSpan.FromSeconds(budgetSeconds)) {
			Console.WriteLineEx($"   attempt {attempt} failed ({ex.Message}); trying again in {RetryDelayMs} ms ({budget.Elapsed.TotalSeconds:0.0} of {budgetSeconds} s used)");
			await Task.Delay(RetryDelayMs);
		}
	}
}

bool IsRetryable(Exception ex) => ex is HttpRequestException { StatusCode: null } or TaskCanceledException
	|| ex is HttpRequestException { StatusCode: { } code } && (int)code >= 500;

async Task RunOptionalAsync(int stepNumber, string label, Func<Task> action) {
	try {
		await action();
	}
	catch (Exception ex) {
		LeaveCountdownLine();
		Console.Error.WriteLine($"{stepNumber}. {label}: browser-mimicking step failed and was skipped: {Excerpt(ex.Message, 300)}");
	}
}

async Task LogInteractionAsync(int stepNumber, string label, int stepId, object? actionId, int? attendeeId = null) {
	// POST /api/v2/events/{uuid}/journeys/{journey_id}/log-interaction  {["attendee_id":N,]"step_id":N,"action_id":"N"|N|null,"session":<ms epoch>[,"key":"..."]}
	// "key" (since 2026-12-03) is the access key from register_url; left out when the event has none.
	// The response is not JSON (HTML content type) and is ignored. `session` is a client-generated millisecond epoch, constant for the visit.
	// The page sends the Continue action id as a string and the rsvp_yes action id as a number; callers pass whichever the page sends.
	VowEvent selected = context.SelectedEvent!;
	string body = JsonSerializer.Serialize(new LogInteractionRequest { AttendeeId = attendeeId, StepId = stepId, ActionId = actionId, Session = context.SessionMs, Key = selected.AccessKey }, new JsonSerializerOptions());
	await RunOptionalAsync(stepNumber, label, async () => {
		Require(await SendAsync(stepNumber, label, ApiRequest(HttpMethod.Post,
			$"{Vow.ApiBase}/api/v2/events/{selected.Uuid}/journeys/{selected.JourneyId}/log-interaction", Vow.GoOrigin,
			json: body, useSocketId: true), TimeSpan.FromMilliseconds(OptionalTimeoutMs)));
	});
}


// ================================
// ======== Known constants =======
// ================================
// Values observed in the captures (saz/snl_sep_24). They are fixed by the vow.app deployment or by our browser impersonation.
// If vow.app is redeployed, some of these can change; see the comments.
public static class Vow {

	// ---- Site ----
	/// <summary>The API host, used by both front ends (docs/VOW_SNL_FLOW.md section 2).</summary>
	public static string ApiBase { get; private set; } = "https://api.vow.app";
	/// <summary>The registration single-page app. Sent as Origin/Referer on registration calls.</summary>
	public static string GoOrigin { get; private set; } = "https://go.vow.app";
	/// <summary>The listing single-page app (iframed by snlstandby.nbcuni.com). Sent as Origin/Referer on the events-list call.</summary>
	public static string ProOrigin { get; private set; } = "https://pro.vow.app";
	/// <summary>True after UseReplayServer: the calls go to the local replay server (snl-replay/SnlReplay.cs) instead of the real site.</summary>
	public static bool IsReplay { get; private set; }
	/// <summary>The replay server serves the API, the registration page and the listing page from one origin.</summary>
	public static void UseReplayServer(string baseUrl) { ApiBase = GoOrigin = ProOrigin = baseUrl; IsReplay = true; }
	/// <summary>The "by-url" name NBC's SNL Standby page uses in /api/v2/public/by-url/{slug}/events.</summary>
	public const string SnlSlug = "nbc";

	// ---- Pusher ----
	/// <summary>Public Pusher app key and cluster, as go.vow.app's page settings had them from September to December 2026. Each run reads the current
	/// ones from the page (ReadPusherSettingsAsync), in case vow.app changes Pusher accounts; these are used when that fails.</summary>
	public const string BuiltInPusherKey = "a7fadfa6cfe13872810f", BuiltInPusherCluster = "us2";
	public static string PusherKey { get; set; } = BuiltInPusherKey;
	public static string PusherCluster { get; set; } = BuiltInPusherCluster;
	/// <summary>WebSocket URL; protocol 7, pusher-js 8.4.0 as go.vow.app sent it.</summary>
	public static string PusherUrl => $"wss://ws-{PusherCluster}.pusher.com/app/{PusherKey}?protocol=7&client=js&version=8.4.0&flash=false";

	// ---- Rate limit (docs/VOW_SNL_FLOW.md 5.4) ----
	/// <summary>x-ratelimit-limit seen on the RSVP response: requests allowed per window. The window length is unknown. The counter was shared by separate runs
	/// with separate cookie jars (10 -> 9 -> 8 -> 7 ...), so it is not per cookie/session; most likely per client IP. A Cloudflare 403 did not count.
	/// log-interaction has its own, much larger limit (2000 seen).</summary>
	public const int RsvpRateLimit = 10;

	// ---- Browser impersonation (the captured browser was Chrome 158 on Windows, saz/vow/snl_dec_03, 2026-12-03; it was 153 in October) ----
	// A browser User-Agent is REQUIRED: Cloudflare in front of api.vow.app answers a script's default User-Agent (e.g. Python's)
	// with 403 "Error 1010: Access denied", on every endpoint including the events list. Tested 2026-09-24. HttpClient sends no User-Agent
	// unless we set one, so never drop it from AddBrowserHeaders.
	public const string ChromeVersion = "158";
	public static string UserAgent => $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{ChromeVersion}.0.0.0 Safari/537.36";
	// Chrome changes the made-up brand ("Not.A/Brand" v24 in 158, "Not_A Brand" v8 in 153) and the order with each version, so this is copied from the capture.
	public static string SecChUa => $"\"Chromium\";v=\"{ChromeVersion}\", \"Not.A/Brand\";v=\"24\", \"Google Chrome\";v=\"{ChromeVersion}\"";
}


// ==================================
// ======== Unknown variables =======
// ==================================
// Everything here is discovered or chosen at run time. Nothing in this class is safe to hard-code:
// event uuids, journey ids, step ids and action ids change every week, and cookies and the socket id are per visit.
public sealed class Context {
	// HTTP objects
	public HttpClient Http { get; set; } = null!;
	public CookieContainer CookieJar { get; set; } = new();

	// ------- config / options to select the desired event ------
	public string Show { get; set; } = "";

	// User Properties (the RSVP form has only these fields; there is no phone number)
	public string FirstName { get; set; } = "Test";
	public string LastName { get; set; } = "Dummy";
	public string Email { get; set; } = "test.dummy@example.com";
	public int GroupSize { get; set; } = 1;

	// ---- Discovered by step 3 ----
	public List<VowEvent> Events { get; set; } = [];
	public VowEvent? SelectedEvent { get; set; }

	// ---- Discovered by step 7 ----
	public JourneyResponse? Journey { get; set; }

	// ---- Discovered by step 8 (browser-mimicking, partial and full modes) ----
	public ClientWebSocket? Pusher { get; set; }
	/// <summary>Pusher socket id, e.g. "1677674.4468990". Null when step 8 was skipped or failed, in which case no X-Socket-ID header is sent.</summary>
	public string? SocketId { get; set; }

	// ---- Per-visit ----
	/// <summary>The "session" value the page puts in log-interaction bodies: a client-generated millisecond epoch, constant for the visit.</summary>
	public long SessionMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	// ---- Result of step 11 ----
	public bool RsvpAccepted { get; set; }
	public DateTime? RsvpAcceptedAt { get; set; }
	/// <summary>The registrant's attendee id from the RSVP response (attendees.created, the primary one). Sent in step 13.</summary>
	public int? AttendeeId { get; set; }

	public void InitializeFrom(UserConfig config) {
		Console.WriteLineEx($"Using config:\r\n\tshow: [Cyan]{config.Show}[Restore],\r\n\tattendee: [Cyan]{config.FirstName} {config.LastName}[Restore],\r\n\temail: [Cyan]{config.Email}[Restore],\r\n\tgroup size: [Cyan]{config.GroupSize}[Restore]\r\n");
		Show = config.Show;
		FirstName = config.FirstName;
		LastName = config.LastName;
		Email = config.Email;
		GroupSize = config.GroupSize;
	}

	// helper methods

	/// <summary>
	/// The RSVP form's "plus_ones" is the number of guests BEYOND the registrant. INFERRED: our GroupSize counts everyone,
	/// so plus_ones = GroupSize - 1, limited by the RSVP step's options.max_plus_ones. Not confirmed by a success capture.
	/// In min mode the journey is never loaded, so the limit is assumed to be 1 (its value on 2026-09-24 and 2026-10-01). In fast mode the same is
	/// assumed if the journey (loaded alongside, not waited for) has not answered yet.
	/// </summary>
	public int GetPlusOnesToRequest() {
		const int AssumedMaxPlusOnes = 1;
		int maxPlusOnes = Journey == null
			? AssumedMaxPlusOnes
			: Journey.Journey.Steps.FirstOrDefault(s => s.Type == "rsvp")?.Options?.MaxPlusOnes ?? 0;
		int wanted = Math.Max(GroupSize - 1, 0);
		if (wanted > maxPlusOnes)
			Console.WriteLineEx($"   WARNING: group size {GroupSize} needs {wanted} plus-one(s) but this journey allows {maxPlusOnes}; reduced to fit.");
		return Math.Min(wanted, maxPlusOnes);
	}

	public string GetRsvpJson() {
		VowEvent selected = SelectedEvent ?? throw new InvalidOperationException("No event has been selected.");
		var body = new RsvpRequest {
			PlusOnes = GetPlusOnesToRequest(),
			JourneyId = selected.JourneyId,
			FirstName = FirstName,
			LastName = LastName,
			Email = Email,
			Key = selected.AccessKey,
		};
		// Null "me" and "group_id" are sent explicitly, as the browser does, so no ignore-null option here.
		return JsonSerializer.Serialize(body, new JsonSerializerOptions());
	}
}


// ==================================
// ======== Config / DTOs ===========
// ==================================
public sealed class UserConfig {
	public string Show { get; set; } = "";		// event selector (part of the event name)
	public string FirstName { get; set; } = "";
	public string LastName { get; set; } = "";
	public string Email { get; set; } = "";
	public int GroupSize { get; set; } = 1;
	/// <summary>"forSNL" = wait until the next Thursday 09:59:59 local time, then poll until the show opens; anything else (or missing) = start at once.</summary>
	public string? RunAt { get; set; }
}

public sealed class RunConfig {
	/// <summary>1 = just the RSVP, 2 = load the journey then the RSVP, 3 = copy the browser, 4 = partial without waiting for the journey. See the header.</summary>
	public int Mode { get; set; } = 3;
	public bool ModeGiven { get; set; }		// --mode was on the command line (otherwise Mode is the default)
	public string ModeName => Mode switch { 1 => "min", 2 => "partial", 4 => "fast", _ => "full" };
	public string ModeDescription => Mode switch {
		1 => "just the RSVP",
		2 => "load the journey, the RSVP, then report it for the confirmation email",
		4 => "cookies and Pusher early; RSVP doesn't wait for the journey; then report for the email",
		_ => "copy the browser",
	};
	/// <summary>The mode name in a colour that stands out (nothing else uses magenta), for the console; the description stays normal.</summary>
	public string ModeNameColored => $"[Magenta]{ModeName}[Restore]";
	public bool Submit { get; set; } = true;	// --no-submit turns it off (dry run)
	public bool ListOnly { get; set; }
	public bool Wait { get; set; } = true;
}

/// <summary>Details = the text of the step line: "GET /path -> 200  [rate limit ...]".</summary>
public sealed record Reply(HttpStatusCode Status, string Body, string? RateRemaining, string? RetryAfter, string Details = "") {
	public bool Ok => (int)Status is >= 200 and < 300;
}

// ---- Step 3 response ----
public sealed class EventsResponse {
	[JsonPropertyName("events")]
	public List<VowEvent> Events { get; set; } = [];
}

public sealed class VowEvent {
	[JsonPropertyName("uuid")]
	public string Uuid { get; set; } = "";

	[JsonPropertyName("name")]
	public string Name { get; set; } = "";

	[JsonPropertyName("starts_at")]
	public string StartsAt { get; set; } = "";

	[JsonPropertyName("journey_id")]
	public int JourneyId { get; set; }

	[JsonPropertyName("register_url")]
	public string? RegisterUrl { get; set; }

	/// <summary>The access key from register_url's ?key= (since 2026-12-03), sent on every registration call; null if there is none. Set by ParseEvents.</summary>
	[JsonIgnore] public string? AccessKey { get; set; }

	[JsonPropertyName("capacity")]
	public int Capacity { get; set; }

	[JsonPropertyName("attending_count")]
	public int AttendingCount { get; set; }

	/// <summary>"open" | "coming_soon" | "closed". Only "closed" was seen in data; "open" and "coming_soon" come from the front-end code.</summary>
	[JsonPropertyName("status")]
	public string Status { get; set; } = "";

	[JsonIgnore] public bool IsOpen => Status == "open";
	[JsonIgnore] public int SlotsAvailable => Math.Max(Capacity - AttendingCount, 0);
	// Not checked with --replay: the replay server's shows are the ones from the 2026-10-01 capture, whose start times are in the past.
	[JsonIgnore] public bool HasPassed => !Vow.IsReplay && DateTimeOffset.Parse(StartsAt) < DateTimeOffset.UtcNow;

	// Other properties not used: timezone, location{...}, opens_at, closes_at, theme{...}
}

// ---- Step 7 response ----
public sealed class JourneyResponse {
	[JsonPropertyName("journey")]
	public Journey Journey { get; set; } = new();

	[JsonPropertyName("is_over_capacity")]
	public bool IsOverCapacity { get; set; }

	// Other top-level properties not used: attendees, event, me
}

public sealed class Journey {
	[JsonPropertyName("id")]
	public int Id { get; set; }

	[JsonPropertyName("capacity")]
	public int Capacity { get; set; }

	[JsonPropertyName("signup_count")]
	public int SignupCount { get; set; }

	/// <summary>The id of the "Closed" step the page shows when the RSVP is refused because the event is full.</summary>
	[JsonPropertyName("capacity_step_id")]
	public int CapacityStepId { get; set; }

	[JsonPropertyName("steps")]
	public List<JourneyStep> Steps { get; set; } = [];

	[JsonPropertyName("actions")]
	public List<JourneyAction> Actions { get; set; } = [];
}

public sealed class JourneyStep {
	[JsonPropertyName("id")]
	public int Id { get; set; }

	[JsonPropertyName("name")]
	public string Name { get; set; } = "";

	/// <summary>"page" (landing, confirmation, closed) or "rsvp" (the form).</summary>
	[JsonPropertyName("type")]
	public string Type { get; set; } = "";

	[JsonPropertyName("is_root")]
	public bool IsRoot { get; set; }

	[JsonPropertyName("options")]
	public StepOptions? Options { get; set; }
}

public sealed class StepOptions {
	/// <summary>Guests allowed beyond the registrant (1 for the SNL RSVP step).</summary>
	[JsonPropertyName("max_plus_ones")]
	public int MaxPlusOnes { get; set; }
}

public sealed class JourneyAction {
	[JsonPropertyName("id")]
	public int Id { get; set; }

	[JsonPropertyName("from")]
	public int From { get; set; }

	[JsonPropertyName("to")]
	public int To { get; set; }

	/// <summary>"to" (plain navigation), "rsvp_yes" (the submit button) or "condition".</summary>
	[JsonPropertyName("function")]
	public string Function { get; set; } = "";
}

// ---- Step 11 request ----
public sealed class RsvpRequest {
	[JsonPropertyName("rsvp")]
	public bool Rsvp { get; set; } = true;
	[JsonPropertyName("plus_ones")]
	public int PlusOnes { get; set; }
	[JsonPropertyName("me")]
	public object? Me { get; set; }
	[JsonPropertyName("journey")]
	public int JourneyId { get; set; }
	[JsonPropertyName("group_id")]
	public object? GroupId { get; set; }
	[JsonPropertyName("first_name")]
	public string FirstName { get; set; } = "";
	[JsonPropertyName("last_name")]
	public string LastName { get; set; } = "";
	[JsonPropertyName("email")]
	public string Email { get; set; } = "";
	/// <summary>The access key from register_url, last in the body as the page sends it (2026-12-03). Left out when the event has none.</summary>
	[JsonPropertyName("key")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Key { get; set; }
}

// ---- Step 11 response (only what is used) ----
public sealed class RsvpResponse {
	[JsonPropertyName("attendees")]
	public RsvpAttendees? Attendees { get; set; }
}

public sealed class RsvpAttendees {
	[JsonPropertyName("created")]
	public List<RsvpAttendee> Created { get; set; } = [];
}

public sealed class RsvpAttendee {
	[JsonPropertyName("id")]
	public int Id { get; set; }
	/// <summary>True for the registrant; false for a "Guest Of ..." plus-one.</summary>
	[JsonPropertyName("is_primary")]
	public bool IsPrimary { get; set; }
	/// <summary>Place in line: one number per PERSON (a plus-one gets the next number). Repeated unchanged by load-for-visitor?attendee=.</summary>
	[JsonPropertyName("registration_sequence_number")]
	public int? RegistrationSequenceNumber { get; set; }
	/// <summary>The booking reference (11 capital letters) of this person's registration.</summary>
	[JsonPropertyName("registration_reference")]
	public string? RegistrationReference { get; set; }
}

// ---- log-interaction request ----
public sealed class LogInteractionRequest {
	/// <summary>Only on the report after a successful RSVP (step 13); left out otherwise, as the page does.</summary>
	[JsonPropertyName("attendee_id")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? AttendeeId { get; set; }
	[JsonPropertyName("step_id")]
	public int StepId { get; set; }
	[JsonPropertyName("action_id")]
	public object? ActionId { get; set; }
	[JsonPropertyName("session")]
	public long Session { get; set; }
	/// <summary>The access key from register_url (since 2026-12-03). Left out when the event has none.</summary>
	[JsonPropertyName("key")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? Key { get; set; }
}

// ---- Console output with inline colours ----
// Console.WriteLineEx(text) / Console.WriteEx(text) (C# 14 extension members on Console): [Red] changes the colour of the text that follows; [Bg::Yellow] changes the
// background ([Fg::Red] is the long form of [Red]); [Restore] / [Bg::Restore] go back to the colours the console had when the call started (they are also put back
// when it returns). Colour names are ConsoleColor names, any case. Anything in brackets that is not a colour (a word like [options], or [Bg::Purple]) is printed as is.
// One message at a time, so threads do not mix colours.
public static class ConsoleExtensions {
	static readonly object Lock = new();
	extension(Console) {
		public static void WriteEx(string text) => Print(text, false);
		public static void WriteLineEx(string text) => Print(text, true);
	}
	static void Print(string text, bool newLine) {
		lock (Lock) {
			ConsoleColor fg = Console.ForegroundColor, bg = Console.BackgroundColor;
			int pos = 0;
			foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\[(?:(Fg|Bg)::)?([A-Za-z]+)\]")) {
				string name = m.Groups[2].Value;
				bool restore = name.Equals("Restore", StringComparison.OrdinalIgnoreCase);
				ConsoleColor c = default;
				if (!restore && !Enum.TryParse(name, true, out c)) continue;   // not a colour: stays in the text
				Console.Write(text[pos..m.Index]);
				pos = m.Index + m.Length;
				if (m.Groups[1].Value == "Bg") Console.BackgroundColor = restore ? bg : c;
				else Console.ForegroundColor = restore ? fg : c;
			}
			Console.Write(text[pos..]);
			if (newLine) Console.WriteLine();
			Console.ForegroundColor = fg; Console.BackgroundColor = bg;
		}
	}
}
