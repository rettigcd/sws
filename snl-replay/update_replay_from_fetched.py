"""Dev-time only: puts the pages and files the real servers served on 2026-12-03 into replay-data/, in place of the October capture's.
Run it from any folder:  python snl-replay/update_replay_from_fetched.py [--fetched DIR] [--out DIR]   (running it again changes nothing)
Input: saz/vow/snl_dec_03/fetched/ (git-ignored), fetched by hand with curl on 2026-12-03, because no capture of a whole registration with the
new code exists (snl_12_03.saz starts after the open). Layout: one folder per host, the files under their own names:
  snlstandby.nbcuni.com/index.html             the page with the iframe                       -> /
  pro.vow.app/public_nbc.html                  the show list page                             -> /public/nbc
  pro.vow.app/*.js                             its scripts                                    -> /_nuxt/<name>
  pro.vow.app/img/...                          its images                                     -> /img/...
  go.vow.app/registration_page.html            the registration page (the same for every show)  -> /event/{uuid}/journeys/{id}
  go.vow.app/*.js, *.css, *.woff2              its scripts, styles and fonts (build 6ffdaf02, 2026-12-01)  -> /_nuxt/<name>
  go.vow.app/builds_latest.json, builds_meta_<id>.json                                        -> /_nuxt/builds/latest.json, /_nuxt/builds/meta/<id>.json
What it changes: the three pages' bodies (same files, same index entries), and ALL /_nuxt/ files of go.vow.app and the scripts of pro.vow.app
(the old build's files are deleted, the new ones added). It keeps the API answers (api.vow.app: still the October ones; SnlReplay.cs adds the
access key), pro.vow.app's font (the same URL is still served), and the images. Text bodies get the same treatment as in extract_saz_replay.py:
absolute URLs of the four app hosts -> the replay origin placeholder."""
import argparse, json, pathlib, re

HERE = pathlib.Path(__file__).resolve().parent     # the snl-replay folder
# --fetched / --out: another input folder (laid out as above, e.g. a download of scripts/VowProbe.cs) and another replay-data folder (VowProbe
# tests a new build on a copy). The defaults are the 2026-12-03 files and this folder's replay-data.
_args = argparse.ArgumentParser(description='Puts fetched site files into a replay-data folder (see the top of this file).')
_args.add_argument('--fetched', type=pathlib.Path, default=HERE.parent / 'saz' / 'vow' / 'snl_dec_03' / 'fetched')
_args.add_argument('--out', type=pathlib.Path, default=HERE / 'replay-data')
_args = _args.parse_args()
FETCHED = _args.fetched.resolve()
OUT = _args.out.resolve()
PLACEHOLDER = '__REPLAY_ORIGIN__'
ORIGIN = re.compile(r'https?:(?:\\?/){2}(?:snlstandby\.nbcuni\.com|pro\.vow\.app|go\.vow\.app|api\.vow\.app)')
# content types as the real servers send them (go.vow.app's in the October capture)
CTYPE = {
    ('go.vow.app', '.js'): 'text/javascript; charset=utf-8', ('go.vow.app', '.css'): 'text/css; charset=utf-8',
    ('go.vow.app', '.woff2'): 'font/woff2', ('go.vow.app', '.ttf'): 'font/ttf', ('go.vow.app', '.json'): 'application/json',
    ('go.vow.app', '.png'): 'image/png', ('go.vow.app', '.jpg'): 'image/jpeg', ('go.vow.app', '.svg'): 'image/svg+xml',
    ('pro.vow.app', '.js'): 'application/javascript; charset=UTF-8', ('pro.vow.app', '.png'): 'image/png', ('pro.vow.app', '.jpg'): 'image/jpeg',
}
PAGES = {('snlstandby.nbcuni.com', 'index.html'), ('pro.vow.app', 'public_nbc.html'), ('go.vow.app', 'registration_page.html')}


def served_path(host, rel):
    """The path a fetched file is served at (rel: its path below the host's folder)."""
    if host == 'go.vow.app' and rel == 'builds_latest.json': return '/_nuxt/builds/latest.json'
    if host == 'go.vow.app' and rel.startswith('builds_meta_'): return '/_nuxt/builds/meta/' + rel[len('builds_meta_'):]
    if rel.startswith('img/'): return '/' + rel
    return '/_nuxt/' + rel


def body_name(host, path):
    """bodies/<host>/<path with / as _>, as extract_saz_replay.py names them."""
    return f"bodies/{host}/{re.sub(r'[^A-Za-z0-9._-]+', '_', path.strip('/'))}"


def to_replay(data, ctype):
    if not ctype.startswith(('text/', 'application/json', 'application/javascript')): return data
    return ORIGIN.sub(PLACEHOLDER, data.decode('utf-8')).encode('utf-8')


def is_page(e):
    return (e['host'], e['path']) in {('snlstandby.nbcuni.com', '/'), ('pro.vow.app', '/public/nbc')} \
        or (e['host'] == 'go.vow.app' and re.fullmatch(r'/event/[0-9a-f-]{36}/journeys/\d+', e['path']))


def main():
    index_file = OUT / 'index.json'
    entries = json.loads(index_file.read_text('utf-8'))
    if not FETCHED.is_dir(): raise SystemExit(f'not found: {FETCHED}')

    # 1. the pages: new body, same entry
    page_body = {}
    for host, name in PAGES:
        f = FETCHED / host / name
        if not f.is_file(): raise SystemExit(f'not found: {f}')
        page_body[host] = f.read_bytes()
    pages = [e for e in entries if is_page(e)]
    assert {e['host'] for e in pages} == {h for h, _ in PAGES}, pages
    for e in pages:
        (OUT / e['file']).write_bytes(to_replay(page_body[e['host']], e['contentType']))
        print('page   ', e['host'] + e['path'])

    # 2. the old build's files go: go.vow.app's /_nuxt/ (scripts, styles, fonts, build info), pro.vow.app's scripts
    def old_build(e):
        return e['path'].startswith('/_nuxt/') and (e['host'] == 'go.vow.app' or (e['host'] == 'pro.vow.app' and e['path'].endswith('.js')))
    removed = [e for e in entries if old_build(e)]
    for e in removed: (OUT / e['file']).unlink(missing_ok=True)
    entries = [e for e in entries if not old_build(e)]

    # 3. the new build's files, and images that are not there yet
    have = {(e['host'], e['path']) for e in entries}
    next_id = max(e['id'] for e in entries) + 1
    added = []
    for host in ('go.vow.app', 'pro.vow.app'):
        for f in sorted((FETCHED / host).rglob('*')):
            rel = f.relative_to(FETCHED / host).as_posix()
            if not f.is_file() or (host, rel) in PAGES: continue
            ctype = CTYPE.get((host, f.suffix.lower()))
            if ctype is None: raise SystemExit(f'no content type for {f}')
            path = served_path(host, rel)
            if (host, path) in have: continue   # an image that is already there
            fn = body_name(host, path)
            (OUT / fn).parent.mkdir(parents=True, exist_ok=True)
            (OUT / fn).write_bytes(to_replay(f.read_bytes(), ctype))
            entries.append({'id': next_id, 'method': 'GET', 'host': host, 'path': path, 'query': '', 'status': 200, 'contentType': ctype,
                            'cookies': [], 'file': fn})
            next_id += 1
            added.append(host + path)
    index_file.write_text(json.dumps(entries, indent=1), encoding='utf-8')
    kept_old = {e['host'] + e['path'] for e in removed} & set(added)
    print(f'{len(removed)} old build files removed, {len(added)} files added ({len(kept_old)} of them with the same name as before), {len(entries)} entries now')


main()
