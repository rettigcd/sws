"""Dev-time only: replaces the API answers in replay-data/ (captured in October) with the real ones of 2026-12-03, taken from the request log a
SnlStandby.user.js run wrote that day while it registered for the Live Show (whole bodies of every fetch / XHR). Run it from any folder:
    python snl-replay/update_replay_answers_from_log.py      (running it again changes nothing)
Input: saz/vow/snl_dec_03/snl_2026-12-03_10-00-29.log (git-ignored: it has the registrant's name and email).
What it changes, all on api.vow.app:
  GET  /api/auth/user (401), load-for-visitor, the three log-interaction answers, the RSVP success and the journey reloaded after it (the two
       templates), and the coming-soon show list           -> the 2026-12-03 answers
  the open show list (not in the log: the page left as the show opened) -> the coming-soon list with status "open" and each show's register_url
  the "event is full" 422 (not in the log)                  -> kept, moved onto the 2026-12-03 Live Show (path and capacity_step_id)
  every path with the October Live Show's event id / journey id (also the registration page's) -> the 2026-12-03 ones.
SnlReplay.cs has the matching ids (shows, step and action ids, the template's attendee id and registration reference).
Scrubbed: the registrant's name and email -> Test User / test@example.com, the pass codes and registration references -> made-up ones, the event
owner -> placeholders (as extract_saz_replay.py does). The real access key -> __REPLAY_KEY__, which SnlReplay.cs fills with each show's key.
Absolute URLs of the app hosts -> the replay origin placeholder."""
import json, pathlib, re

HERE = pathlib.Path(__file__).resolve().parent     # the snl-replay folder
LOG = HERE.parent / 'saz' / 'vow' / 'snl_dec_03' / 'snl_2026-12-03_10-00-29.log'
OUT = HERE / 'replay-data'
PLACEHOLDER = '__REPLAY_ORIGIN__'
KEY_PLACEHOLDER = '__REPLAY_KEY__'
ORIGIN = re.compile(r'https?:(?:\\?/){2}(?:snlstandby\.nbcuni\.com|pro\.vow\.app|go\.vow\.app|api\.vow\.app)')

OLD_EVENT, OLD_JOURNEY = '43f0d714-9761-430e-8685-dca1bd0b8490', 1406     # the October Live Show
LIVE_EVENT, LIVE_JOURNEY = 'c577647a-e721-427c-b76d-e35ce8be1ab6', 1596
DRESS_EVENT, DRESS_JOURNEY = '9becd4d4-c41e-45f9-8b6e-ff188ea52628', 1594
CLOSED_STEP = 7014   # the 2026-12-03 Live Show journey's "Closed" step (its capacity_step_id)
# The event owner (shown as the journey's owner / host) -> placeholders, as extract_saz_replay.py does
OWNER = [('Guarna, Gabby (NBCUniversal)', 'Owner, Event (Example)'), ('guarna,gabby(nbcuniversal)', 'owner,event(example)')]
OWNER_EMAIL = re.compile(r'[A-Za-z0-9._-]*guarna@nbcuni\.com')
# The registrant's values are NOT written here (this file is tracked by git): they are read from the RSVP answer in the log (see secrets()).
SCRUB = []   # real value -> made-up value, longest first; filled by main()


def secrets(answers):
    """The values to scrub, read from the log: the registrant's name and email, the pass codes and registration references of the attendees
    the RSVP created (primary first), and the access key the page sent."""
    rsvp = json.loads(one(answers, 'PUT', '/attendees/rsvp')[0][1][2])['attendees']['created']
    primary = rsvp[0]
    first, last, email = primary['first_name'], primary['last_name'], primary['email']
    key = re.search(r'[?&]key=([^&\s]+)', one(answers, 'GET', '/load-for-visitor?key=')[0][1][0])[1]
    pairs = [(email, 'test@example.com'), (f'{first} {last}', 'Test User'), (first, 'Test'), (last, 'User'), (key, KEY_PLACEHOLDER)]
    for i, a in enumerate(rsvp):
        pairs.append((a['registration_reference'], 'TESTREF' + 'ABCDEFGH'[i] * 4))
        pairs.append((a['pass_code'], ('TestPassCodePrimary1' if i == 0 else f'TestPassCodeGuest{i:03d}')))
    return sorted(pairs, key=lambda p: -len(p[0])), [first, last, last.lower(), key]


def responses():
    """request number -> (request line, status line, body) of every fetch / XHR in the log"""
    text = LOG.read_text('utf-8')
    reqs, resps = {}, {}
    for block in re.split(r'\n(?=\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} )', text):
        m = re.match(r'\S+ \S+ (REQUEST|RESPONSE) #(\d+)[^\n]*\n', block)
        if not m: continue
        head, _, body = block[m.end():].partition('\n\n')
        (reqs if m[1] == 'REQUEST' else resps)[int(m[2])] = (head.split('\n')[0], body.strip('\n'))
    return {n: (reqs[n][0], resps[n][0], resps[n][1]) for n in reqs if n in resps}


CHECK = []   # words that must not be left after scrubbing; filled by main()


def scrub(text):
    for real, fake in SCRUB + OWNER: text = text.replace(real, fake)
    text = OWNER_EMAIL.sub('owner@example.com', text)
    left = [w for w in CHECK + ['guarna', 'Guarna'] if w in text]
    assert not left, f'{len(left)} real value(s) still in the text'
    return ORIGIN.sub(PLACEHOLDER, text)


def one(answers, method, url_part, status='HTTP 200'):
    found = [(n, a) for n, a in answers.items() if a[0].startswith(method + ' ') and url_part in a[0] and a[1] == status]
    assert found, (method, url_part)
    return found


def main():
    if not LOG.is_file(): raise SystemExit(f'not found: {LOG}')
    answers = responses()
    pairs, check = secrets(answers)
    SCRUB[:] = pairs
    CHECK[:] = check
    entries = json.loads((OUT / 'index.json').read_text('utf-8'))

    # 1. the October Live Show's ids in paths (and body file names) -> the 2026-12-03 Live Show's
    for e in entries:
        new_path = e['path'].replace(OLD_EVENT, LIVE_EVENT).replace(f'journeys/{OLD_JOURNEY}', f'journeys/{LIVE_JOURNEY}')
        if new_path == e['path']: continue
        e['path'] = new_path
        new_file = e['file'].replace(OLD_EVENT, LIVE_EVENT).replace(f'journeys_{OLD_JOURNEY}', f'journeys_{LIVE_JOURNEY}')
        (OUT / e['file']).replace(OUT / new_file)
        e['file'] = new_file

    def entry(pred):
        found = [e for e in entries if pred(e)]
        assert len(found) == 1, found
        return found[0]

    def put(e, body):
        (OUT / e['file']).write_text(scrub(body), encoding='utf-8', newline='')
        print('answer ', e.get('role') or f"{e['method']} {e['path']}")

    events = f'/api/v2/events/{LIVE_EVENT}'
    journey = f'{events}/journeys/{LIVE_JOURNEY}'
    put(entry(lambda e: e['method'] == 'GET' and e['path'] == '/api/auth/user'), one(answers, 'GET', '/api/auth/user', 'HTTP 401')[0][1][2])
    put(entry(lambda e: e['method'] == 'GET' and e['path'] == f'{journey}/load-for-visitor' and e['query'] == ''),
        one(answers, 'GET', '/load-for-visitor?key=')[0][1][2])
    put(entry(lambda e: e.get('role') == 'rsvp-success'), one(answers, 'PUT', '/attendees/rsvp')[0][1][2])
    put(entry(lambda e: e.get('role') == 'registered-journey'), one(answers, 'GET', '/load-for-visitor?attendee=')[0][1][2])
    # log-interaction: the October capture had three, answered in order; the log has three too (all "1")
    logs = sorted(one(answers, 'POST', '/log-interaction'))
    old_logs = sorted((e for e in entries if e['method'] == 'POST' and e['path'] == f'{journey}/log-interaction'), key=lambda e: e['id'])
    assert len(logs) == len(old_logs) == 3, (len(logs), len(old_logs))
    for e, (_, a) in zip(old_logs, logs): put(e, a[2])

    # the show list: the last answer that listed the shows (all coming_soon: the page left as the show opened)
    lists = [a[2] for _, a in sorted(one(answers, 'GET', '/by-url/nbc/events')) if a[2].startswith('{"events":[{')]
    soon = json.loads(lists[-1])
    assert {e['status'] for e in soon['events']} == {'coming_soon'} and {e['uuid'] for e in soon['events']} == {LIVE_EVENT, DRESS_EVENT}
    put(entry(lambda e: e.get('role') == 'events-coming-soon'), json.dumps(soon, separators=(',', ':')))
    # open: as the real open list looked (2026-12-03 VowTickets logs): status "open" and register_url, which SnlReplay.cs gives the key
    journey_of = {LIVE_EVENT: LIVE_JOURNEY, DRESS_EVENT: DRESS_JOURNEY}
    opened = {'events': [{'uuid': e['uuid'], 'name': e['name'], 'starts_at': e['starts_at'], 'status': 'open',
                          'register_url': f"https://go.vow.app/event/{e['uuid']}/journeys/{journey_of[e['uuid']]}",
                          **{k: v for k, v in e.items() if k not in ('uuid', 'name', 'starts_at', 'status')}} for e in soon['events']]}
    put(entry(lambda e: e.get('role') == 'events-open'), json.dumps(opened, separators=(',', ':')))

    # the "event is full" 422: kept, with the new journey's Closed step
    full = entry(lambda e: e['method'] == 'PUT' and e['path'] == f'{events}/attendees/rsvp' and e['status'] == 422)
    doc = json.loads((OUT / full['file']).read_text('utf-8'))
    doc['capacity_step_id'] = CLOSED_STEP
    put(full, json.dumps(doc, separators=(',', ':')))

    (OUT / 'index.json').write_text(json.dumps(entries, indent=1), encoding='utf-8')
    print(len(entries), 'entries')


main()
