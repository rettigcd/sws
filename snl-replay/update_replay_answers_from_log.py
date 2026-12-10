"""Dev-time only: replaces the API answers in replay-data/ with the real ones from the log of a registration on the real site, and writes
replay-data/capture.json (the shows, journey step / action ids and template ids SnlReplay.cs needs to go with them).
    python snl-replay/update_replay_answers_from_log.py LOG        (from any folder; running it again with the same log changes nothing)
LOG: either
  - a VowTickets.cs log (vow_<date>_<time>.log) of a --mode=full run that registered (it makes every call the registration page makes), or
  - a SnlStandby.user.js request log (snl_<date>_<time>.log) of a run that registered THROUGH THE REGISTRATION PAGE (a direct RSVP log lacks the
    journey load and the log-interaction calls: the script stops and says what is missing).
Both logs have the registrant's name and email: keep them out of git (saz/ is git-ignored).
The show that was registered for becomes the CAPTURED show (its answers are served as they are; SnlReplay.cs makes the other show from them).
What it changes, all on api.vow.app unless said:
  GET  /api/auth/user (401), load-for-visitor, the three log-interaction answers (the log's, in order; the last repeats if it has fewer), the
       RSVP success and the journey reloaded after it (the two templates)          -> the log's answers
  the registration page on go.vow.app (if the log has it: VowTickets logs do)    -> the log's
  the coming-soon show list                                                      -> the last one in the log that listed the shows
  the open show list                                                             -> the first open one in the log (register_url without its
                                                                                    ?key=, which SnlReplay.cs adds); else made from the coming-soon one
  the "event is full" 422 (never in a successful log)                            -> kept, with the new journey's Closed step
  every path with the old captured show's event id / journey id                  -> the new one's
Scrubbed: the registrant's name and email -> Test User / test@example.com, the pass codes and registration references -> made-up ones, the
event owner -> placeholders (as extract_saz_replay.py does). The real access keys -> __REPLAY_KEY__ (SnlReplay.cs fills in each show's key).
Absolute URLs of the app hosts -> the replay origin placeholder. The script stops if a scrubbed value is still anywhere in what it writes."""
import datetime, json, pathlib, re, sys

HERE = pathlib.Path(__file__).resolve().parent     # the snl-replay folder
OUT = HERE / 'replay-data'
PLACEHOLDER = '__REPLAY_ORIGIN__'
KEY_PLACEHOLDER = '__REPLAY_KEY__'
ORIGIN = re.compile(r'https?:(?:\\?/){2}(?:snlstandby\.nbcuni\.com|pro\.vow\.app|go\.vow\.app|api\.vow\.app)')
STAMP = r'\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} '
# The event owner (shown as the journey's owner / host) -> placeholders, as extract_saz_replay.py does
OWNER = [('Guarna, Gabby (NBCUniversal)', 'Owner, Event (Example)'), ('guarna,gabby(nbcuniversal)', 'owner,event(example)')]
OWNER_EMAIL = re.compile(r'[A-Za-z0-9._-]*guarna@nbcuni\.com')
SCRUB, CHECK = [], []   # real value -> made-up value (longest first), and real values that must not be left; filled by main()


class Call:
    def __init__(self, method, url, status, body, request_body=''):
        self.method, self.url, self.status, self.body, self.request_body = method, url, status, body, request_body

    def __repr__(self): return f'{self.method} {self.url} -> {self.status}'


def read_log(path):
    """Every request that got an answer, in the order they were sent, from either kind of log."""
    text = path.read_text('utf-8')   # (universal newlines: CRLF and LF logs alike)
    if re.search(r'^' + STAMP + r'REQUEST [0-9a-f]{8}-', text, re.M): return vowtickets_log(text)
    if re.search(r'^' + STAMP + r'REQUEST #\d+', text, re.M): return userscript_log(text)
    raise SystemExit(f'{path}: neither a VowTickets.cs log nor a SnlStandby.user.js request log')


def blocks(text): return re.split(r'\n(?=' + STAMP + ')', text)


def status_of(line): return int(re.match(r'HTTP(?:/[\d.]+)? (\d{3})', line)[1])


def vowtickets_log(text):
    reqs, calls = {}, []
    for b in blocks(text):
        m = re.match(STAMP + r'(REQUEST|RESPONSE) ([0-9a-f-]{36})[^\n]*\n', b)
        if not m: continue
        head, _, body = b[m.end():].partition('\n\n')
        first = head.split('\n')[0]
        if m[1] == 'REQUEST': reqs[m[2]] = (first, body.rstrip('\n'))
        elif m[2] in reqs:
            (line, request_body) = reqs[m[2]]
            method, url = line.split(' ', 1)
            calls.append(Call(method, url, status_of(first), body.rstrip('\n'), request_body))
    return calls


def userscript_log(text):
    reqs, bodies, calls = {}, {}, []
    for b in blocks(text):
        m = re.match(STAMP + r'(REQUEST|RESPONSE) #(\d+)[^\n]*\n', b)
        if not m: continue
        head, _, body = b[m.end():].partition('\n\n')
        body = body.strip('\n')
        first = head.split('\n')[0]
        n = int(m[2])
        if m[1] == 'REQUEST': reqs[n] = (first, body)
        elif n in reqs:
            same = re.fullmatch(r'\[same body as RESPONSE #(\d+)\]', body)   # the log writes a repeated body once
            if same: body = bodies[int(same[1])]
            bodies[n] = body
            method, url = reqs[n][0].split(' ', 1)
            calls.append(Call(method, url, status_of(first), body, reqs[n][1]))
    return calls


def find(calls, method, pattern, status=200):
    return [c for c in calls if c.method == method and re.search(pattern, c.url) and c.status == status]


def word(value):
    """value as a whole word (a name must not change "Christmas" or "Fishers")"""
    return re.compile(r'(?<![A-Za-z0-9])' + re.escape(value) + r'(?![A-Za-z0-9])')


def scrub(text):
    for real, fake in SCRUB + OWNER: text = word(real).sub(lambda _: fake, text)
    text = OWNER_EMAIL.sub('owner@example.com', text)
    left = [w for w in CHECK if word(w).search(text)] + [w for w in ['guarna', 'Guarna'] if w in text]
    assert not left, f'{len(left)} real value(s) still in the text'
    return ORIGIN.sub(PLACEHOLDER, text)


def with_guest(rsvp_text):
    """SnlReplay.cs makes each plus-one from the template's second attendee. If the log's RSVP was for one person, that attendee is made here from
    the primary, changed as a real plus-one differs from its primary (the RSVP for a group of 2 on 2026-12-03): the next id and sequence number,
    "Guest Of <name>", no email, its own pass code and registration reference, type plus_one."""
    doc = json.loads(rsvp_text)
    created = doc['attendees']['created']
    if len(created) > 1: return rsvp_text
    p = created[0]
    g = json.loads(json.dumps(p).replace(p['pass_code'], 'TestPassCodeGuest001').replace(f"/attendees/{p['id']}/", f"/attendees/{p['id'] + 1}/"))
    name = f"Guest Of {p['full_name']}"
    g.update(id=p['id'] + 1, registration_sequence_number=p['registration_sequence_number'] + 1, first_name='Guest Of', last_name=p['full_name'],
             full_name=name, email=None, is_name_modified=False, type='plus_one', is_primary=False, registration_reference='TESTREFBBBB')
    g['user_details'].update(first_name='Guest Of', last_name=p['full_name'], full_name=name, email=None)
    created.append(g)
    print('        (the RSVP was for one person: its plus-one is made from the primary)')
    return json.dumps(doc, separators=(',', ':'), ensure_ascii=False)


def journey_time(s): return datetime.datetime.strptime(s, '%Y-%m-%d %H:%M:%S')


def main():
    if len(sys.argv) != 2: raise SystemExit(__doc__)
    log = pathlib.Path(sys.argv[1])
    if not log.is_file(): raise SystemExit(f'not found: {log}')
    calls = read_log(log)

    # ---- what the log must have: a registration through the page ----
    rsvps = find(calls, 'PUT', r'/api/v2/events/[0-9a-f-]{36}/attendees/rsvp$')
    loads = find(calls, 'GET', r'/load-for-visitor\?(?!.*attendee=)')
    reloads = find(calls, 'GET', r'/load-for-visitor\?.*attendee=')
    log_interactions = find(calls, 'POST', r'/log-interaction$')
    lists = [c for c in find(calls, 'GET', r'/api/v2/public/by-url/nbc/events$') if c.body.startswith('{"events":[{')]
    missing = [what for what, found in [('an accepted RSVP (PUT .../attendees/rsvp, 200)', rsvps), ('the journey load (load-for-visitor?key=)', loads),
                                         ('the journey reload after the RSVP (load-for-visitor?attendee=)', reloads),
                                         ('a log-interaction', log_interactions), ('a show list that lists the shows', lists)] if not found]
    if missing:
        raise SystemExit(f'{log.name} does not have: ' + '; '.join(missing) + '.\nUse the log of a registration through the page: VowTickets.cs '
                         '--mode=full, or the userscript when it went through the registration page (not a direct RSVP).')
    rsvp = rsvps[0]
    event = re.search(r'/events/([0-9a-f-]{36})/', rsvp.url)[1]
    journey_id = json.loads(rsvp.request_body)['journey']
    load = next(c for c in loads if f'/events/{event}/journeys/{journey_id}/' in c.url)
    reload = next(c for c in reloads if f'/events/{event}/journeys/{journey_id}/' in c.url)
    logs = [c for c in log_interactions if f'/events/{event}/journeys/{journey_id}/' in c.url]
    auth = find(calls, 'GET', r'/api/auth/user$', 401)
    page = find(calls, 'GET', rf'^https://go\.vow\.app/event/{event}/journeys/{journey_id}(\?|$)')

    # ---- the values to scrub (read from the log, never written in this file: it is tracked by git) ----
    created = json.loads(rsvp.body)['attendees']['created']
    primary = created[0]
    first, last, email = primary['first_name'], primary['last_name'], primary['email']
    keys = sorted(set(re.findall(r'[?&]key=([A-Za-z0-9]+)', ' '.join(c.url for c in calls) + ' '.join(c.body for c in lists))))
    pairs = [(email, 'test@example.com'), (f'{first} {last}', 'Test User'), (first, 'Test'), (last, 'User')] + [(k, KEY_PLACEHOLDER) for k in keys]
    for i, a in enumerate(created):
        pairs.append((a['registration_reference'], 'TESTREF' + 'ABCDEFGH'[i] * 4))
        pairs.append((a['pass_code'], 'TestPassCodePrimary1' if i == 0 else f'TestPassCodeGuest{i:03d}'))
    SCRUB[:] = sorted(pairs, key=lambda p: -len(p[0]))
    CHECK[:] = [first, last, last.lower(), email] + keys

    # ---- the shows and the journey ----
    soon = json.loads(lists[-1].body) if all(e['status'] == 'coming_soon' for e in json.loads(lists[-1].body)['events']) else \
        next(json.loads(c.body) for c in reversed(lists) if all(e['status'] == 'coming_soon' for e in json.loads(c.body)['events']))
    opened = next((json.loads(c.body) for c in lists if all(e['status'] == 'open' for e in json.loads(c.body)['events'])), None)
    journey = json.loads(load.body)['journey']
    steps = [s['id'] for s in journey['steps']]
    actions = [a['id'] for a in journey['actions']]
    rsvp_yes = next(a['id'] for a in journey['actions'] if a['function'] == 'rsvp_yes')
    closed_step = journey['capacity_step_id']
    starts = sorted(set(re.findall(r'"starts_at":"(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)"', load.body)))
    ends = sorted(set(re.findall(r'"ends_at":"(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)"', load.body)))
    assert len(starts) == 1 and len(ends) == 1, (starts, ends)
    length = journey_time(ends[0]) - journey_time(starts[0])
    journey_of = {event: journey_id}
    if opened:
        for e in opened['events']: journey_of[e['uuid']] = int(re.search(r'/journeys/(\d+)', e['register_url'])[1])
    shows = []
    for e in soon['events']:
        name = e['name'].split(': ', 1)[-1]   # "SNL Standby: Live Show" -> "Live Show" (what the page text says)
        if e['uuid'] == event: start, end = journey_time(starts[0]), journey_time(ends[0])
        else:   # the other show's journey was not loaded: its end is the same length after its start (only the page text shows it)
            start = datetime.datetime.strptime(e['starts_at'][:19], '%Y-%m-%dT%H:%M:%S')
            end = start + length
        if e['uuid'] not in journey_of: raise SystemExit(f'{log.name}: the journey id of "{name}" is not in the log (no open show list)')
        shows.append({'name': name, 'event': e['uuid'], 'journey': journey_of[e['uuid']],
                      'starts_at': f'{start:%Y-%m-%d %H:%M:%S}', 'ends_at': f'{end:%Y-%m-%d %H:%M:%S}'})
    captured_name = next(s['name'] for s in shows if s['event'] == event)

    # ---- the old captured show (whose ids are in replay-data's paths now) ----
    old = json.loads((OUT / 'capture.json').read_text('utf-8')) if (OUT / 'capture.json').is_file() else None
    entries = json.loads((OUT / 'index.json').read_text('utf-8'))
    if old: old_show = next(s for s in old['shows'] if s['name'] == old['captured_show']); old_event, old_journey = old_show['event'], old_show['journey']
    else:   # before capture.json: the registration page's path has them
        m = next(re.fullmatch(r'/event/([0-9a-f-]{36})/journeys/(\d+)', e['path']) for e in entries if re.fullmatch(r'/event/[0-9a-f-]{36}/journeys/\d+', e['path']))
        old_event, old_journey = m[1], int(m[2])

    def renamed(s, sep):
        return s.replace(old_event, event).replace(f'journeys{sep}{old_journey}', f'journeys{sep}{journey_id}')
    for e in entries:
        new_path = renamed(e['path'], '/')
        if new_path == e['path']: continue
        e['path'] = new_path
        new_file = renamed(e['file'], '_')
        if new_file != e['file']: (OUT / e['file']).replace(OUT / new_file); e['file'] = new_file

    def entry(pred):
        found = [e for e in entries if pred(e)]
        assert len(found) == 1, found
        return found[0]

    def put(e, body):
        (OUT / e['file']).write_text(scrub(body), encoding='utf-8', newline='')
        print('answer ', e.get('role') or f"{e['method']} {e['path']}")

    events = f'/api/v2/events/{event}'
    path_journey = f'{events}/journeys/{journey_id}'
    if auth: put(entry(lambda e: e['method'] == 'GET' and e['path'] == '/api/auth/user'), auth[0].body)
    else: print('kept    GET /api/auth/user (not in the log)')
    if page: put(entry(lambda e: e['method'] == 'GET' and e['path'] == f'/event/{event}/journeys/{journey_id}'), page[0].body)
    else: print('kept    the registration page (not in the log)')
    put(entry(lambda e: e['method'] == 'GET' and e['path'] == f'{path_journey}/load-for-visitor' and e['query'] == ''), load.body)
    put(entry(lambda e: e.get('role') == 'rsvp-success'), with_guest(scrub(rsvp.body)))
    put(entry(lambda e: e.get('role') == 'registered-journey'), reload.body)
    # log-interaction: the replay answers three in order (the page sends three); the log's in order, the last repeated if it has fewer
    old_logs = sorted((e for e in entries if e['method'] == 'POST' and e['path'] == f'{path_journey}/log-interaction'), key=lambda e: e['id'])
    for i, e in enumerate(old_logs): put(e, logs[min(i, len(logs) - 1)].body)

    put(entry(lambda e: e.get('role') == 'events-coming-soon'), json.dumps(soon, separators=(',', ':')))
    if opened:   # the real one; SnlReplay.cs adds each show's ?key= to register_url
        for e in opened['events']: e['register_url'] = e['register_url'].split('?', 1)[0]
    else:   # made from the coming-soon one, as the real open list looks: status "open" and register_url
        opened = {'events': [{'uuid': e['uuid'], 'name': e['name'], 'starts_at': e['starts_at'], 'status': 'open',
                              'register_url': f"https://go.vow.app/event/{e['uuid']}/journeys/{journey_of[e['uuid']]}",
                              **{k: v for k, v in e.items() if k not in ('uuid', 'name', 'starts_at', 'status')}} for e in soon['events']]}
    put(entry(lambda e: e.get('role') == 'events-open'), json.dumps(opened, separators=(',', ':')))

    # the "event is full" 422: kept, with the new journey's ids and its Closed step
    full = entry(lambda e: e['method'] == 'PUT' and e['path'] == f'{events}/attendees/rsvp' and e['status'] == 422)
    doc = json.loads(renamed((OUT / full['file']).read_text('utf-8'), '/'))
    doc['capacity_step_id'] = closed_step
    put(full, json.dumps(doc, separators=(',', ':')))

    (OUT / 'index.json').write_text(json.dumps(entries, indent=1), encoding='utf-8')
    capture = {'source': log.name, 'captured_show': captured_name, 'shows': shows, 'step_ids': steps, 'action_ids': actions,
               'rsvp_yes_action': rsvp_yes, 'template_attendee_id': str(primary['id'])}
    (OUT / 'capture.json').write_text(json.dumps(capture, indent=1) + '\n', encoding='utf-8')
    print(f'{len(entries)} entries; captured show: {captured_name} (event {event}, journey {journey_id}); capture.json written')


main()
