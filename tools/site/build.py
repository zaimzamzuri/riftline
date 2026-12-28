# Builds the website's home page (site/index.html) from tools/site/template.html,
# README.md and relay/README.md (the feature index, as lines and their stops),
# CHANGELOG.md (the version), relay/relay.py (the relay's version) and the page's
# own FAQ (for the FAQPage data).
# Usage: python tools/site/build.py        (from anywhere; standard library only)
import hashlib, html, json, pathlib, re

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parent.parent
GH = 'https://github.com/zaimzamzuri/riftline/blob/main/'

# Things the Windows app does that the READMEs don't list one by one, in the
# app's own words (windows/Riftline.cs). Keep them true when the app changes.
APP = [
    ('A busy-line test', 'Optional (it uses up to 300 MB, in about 15 seconds): it fills the line and measures how far your ping rises, the lag known as bufferbloat.'),
    ('It names what\'s hogging the line', 'When another program is downloading or uploading, Riftline names it (even "A Windows service (often Windows Update)") and says to pause it while you play.'),
    ('Plain verdicts', '"Your Wi-Fi is the weak spot.", "Faster through your relay: about N less.", "Steadier through your relay." or "Your normal path is already the fastest.", each with what to do next.'),
    ('Steady switching', 'The first choice is instant; after that, a new path has to win by a clear margin twice in a row, so new matches don\'t flip between two close paths.'),
    ('Ping, jitter and loss in one score', 'Jitter makes the game buffer and a lost packet shows up as a hitch, so both count against a path, not only its ping.'),
    ('A broken relay is left out', 'A relay path that loses half its packets or more is never chosen.'),
    ('Servers that ignore pings', "If a game server doesn't answer pings, the router just before it is timed instead; if nothing answers, Riftline says so instead of guessing."),
    ('A warning before you drop a match', 'Closing Riftline while a match is going through a relay asks first, because it would probably disconnect you.'),
    ('Add any UDP game', 'Start the game, get into a match or a lobby, and pick it from the programs sending game-style traffic; or type its program name.'),
    ('A friend\'s relay, in the app', 'Share my connection runs the same relay inside Riftline: 16 sessions at most, 4 from one player, idle ones closed after two minutes, and it shows who\'s playing through you.'),
    ('One window', 'Opening Riftline again brings back the window that\'s already open.'),
]


# Titles for the stops that come from plain sentences in the READMEs, matched on
# how the sentence starts (markdown left out). A sentence with no title here gets
# its first words, and the build says so: add one.
TITLES = [
    ('A relay is a small program', 'Small'),
    ('Where it is matters more', 'Where beats how big'),
    ("A relay in the same city as the game's", 'A millisecond or two'),
    ('Share my connection..., Start sharing', 'Two clicks for your friend'),
    ('Riftline lets itself through Windows Firewall', 'Firewall, router and address, done for them'),
    ("If the router won't", "Plain about what can't work"),
    ('Sharing stops when they close', 'Nothing left open'),
    ('On Mac or Linux, a friend', 'Friends on a Mac or Linux'),
    ('On a Project OWN', 'On Project OWN'),
    ('On Project OWN', 'On Project OWN'),
    ('Riftline adds a relay from its code', 'One line of text'),
    ('The host is a name', "What's in a code"),
    ('Riftline also reads gr1:', 'Older codes still work'),
    ("It installs Python 3 if it's missing", 'Locked down by itself'),
    ('Run it again to update', 'Updates keep your code'),
    ('Options for the one line', 'Options for the one line'),
    ('Options: --port', 'Relay options'),
    ('The key can also come from', 'A key from the environment'),
    ('It answers only apps that send its key', 'Its key, or nothing'),
    ("Each session carries one game's packets", 'One game server a session'),
    ('It refuses private addresses', 'Nothing private, no low ports'),
    ('Each session is limited to', 'Rate-limited'),
    ('It can measure a path for Riftline', 'It helps time the path'),
    ('It logs when sessions open and close', 'Logs that leave your packets alone'),
    ("Riftline isn't code-signed yet", 'Not code-signed yet'),
    ('Every release is built by GitHub Actions', 'Built in the open, checked on install'),
    ('Riftline asks for administrator rights', 'Why administrator rights'),
    ("Windows' network event log (ETW)", 'Detect'),
    ("Riftline routes the game's address ranges", 'Route'),
    ('For each game server, it times', 'Time'),
    ('A new connection takes the fastest path', 'Choose'),
    ('Through a relay, each packet gets', 'Carry'),
    ('The relay is one Python file', 'Two files'),
    ('build.bat uses the C# compiler', 'No SDK, no Visual Studio'),
    ('It fetches wintun.dll', 'Wintun, pinned and checked'),
    ('test_relay.py starts the relay', "The relay's protocol test"),
    ('../install/test-relay-install.sh', "The installer's own test"),
]
UNTITLED = []


def slug(s):
    s = re.sub(r'<[^>]+>', '', s)
    s = re.sub(r'[`*()]', '', s.lower())
    return re.sub(r'[^a-z0-9]+', '-', s).strip('-')


def link_url(url, base=''):
    if url.startswith('http'):
        return url
    if url.startswith('#'):
        return 'https://github.com/zaimzamzuri/riftline' + ('/blob/main/' + base if base else '') + url
    if url.startswith('../'):
        return GH + url[3:]
    return GH + base.rsplit('/', 1)[0] + '/' + url if '/' in base else GH + url


def inline(t, base=''):
    t = html.escape(t, quote=False)
    codes = []

    def keep(m):
        codes.append(m.group(1))
        return f'\u0000{len(codes) - 1}\u0000'
    t = re.sub(r'`([^`]+)`', keep, t)
    t = re.sub(r'\[([^\]]+)\]\(([^)]+)\)', lambda m: f'<a href="{link_url(m.group(2), base)}">{m.group(1)}</a>', t)
    t = re.sub(r'\*\*(.+?)\*\*', r'<b>\1</b>', t)
    t = re.sub('\u0000(\\d+)\u0000', lambda m: '<code>' + codes[int(m.group(1))] + '</code>', t)
    return t


def section(src, title, level='##'):
    """The text under a heading, up to the next heading of the same or a higher
    level, without its <details> blocks."""
    m = re.search(r'^' + level + r' ' + re.escape(title) + r'\s*$', src, re.M)
    assert m, title
    rest = src[m.end():]
    stop = re.search(r'^#{1,%d} ' % len(level), rest, re.M)
    rest = rest[:stop.start()] if stop else rest
    return re.sub(r'<details>.*?</details>', '', rest, flags=re.S)


def details(src, title):
    """The text of a <details> block whose summary is title."""
    m = re.search(r'<summary><b>' + re.escape(title) + r'</b></summary>(.*?)</details>', src, re.S)
    assert m, title
    return m.group(1)


def table(text):
    rows = [ln for ln in text.splitlines() if ln.startswith('|')]
    return [[c.strip() for c in re.split(r'(?<!\\)\|', ln.strip().strip('|'))] for ln in rows[2:]]


def bullets(text):
    return [re.sub(r'\s+', ' ', b).strip() for b in re.findall(r'^- (.+(?:\n(?!- |\n).+)*)', text, re.M)]


def numbered(text):
    return [re.sub(r'\s+', ' ', b).strip() for b in re.findall(r'^\d+\. (.+(?:\n(?!\d+\. |\n).+)*)', text, re.M)]


def paras(text):
    text = re.sub(r'```.*?```', '', text, flags=re.S)
    out = []
    for p in re.split(r'\n\s*\n', text):
        p = p.strip()
        if not p or p == '<br>' or p.startswith(('|', '- ', '<', '#')) or re.match(r'\d+\. ', p):
            continue
        out.append(re.sub(r'\s+', ' ', p))
    return out


def sentences(p):
    """A paragraph's sentences (a stop each), keeping a parenthesis whole."""
    out, depth, start = [], 0, 0
    for i, c in enumerate(p):
        depth += (c == '(') - (c == ')')
        if depth == 0 and c in '.?' and p[i + 1:i + 2] == ' ' and re.match(r'[A-Z`*\[]', p[i + 2:i + 3] or ''):
            out.append(p[start:i + 1].strip())
            start = i + 2
    out.append(p[start:].strip())
    return [s for s in out if s]


STOP = {'a', 'an', 'the', 'to', 'of', 'and', 'in', 'on', 'for', 'with', 'its', 'it', 'from', 'by', 'as',
        'or', 'at', 'is', 'are', 'only', 'that', 'can', 'be', 'your', 'their', 'than', 'so', 'when'}


def split_title(t):
    """A bold lead-in becomes a stop's title and the rest its text; otherwise the
    sentence's first words (and the build lists it, to be given a title)."""
    m = re.match(r'\*\*([^*]+?)\*\*[:.]?\s+(.+)', t)
    if m and not m.group(1)[0].isdigit():
        rest = m.group(2)
        return m.group(1).rstrip(':.'), rest[0].upper() + rest[1:]
    UNTITLED.append(t[:70])
    words, title = t.split(' '), []
    for w in words:
        if len(' '.join(title + [w])) > 40 or any(c in w for c in '`[(*'):
            break
        title.append(w)
    while len(title) > 2 and (title[-1].lower().strip(',;:') in STOP or title[-1][-1] in ',;:'):
        title.pop()
    if not title:
        return t, ''
    return ' '.join(title).rstrip(',;:'), ' '.join(words[len(title):])


class Index:
    def __init__(self):
        self.lines = []

    def line(self, name, sell, stops):
        self.lines.append((name, sell, [s for s in stops if s and s[0]]))

    def html(self):
        out = []
        for i, (name, sell, stops) in enumerate(self.lines, 1):
            seen, lis = set(), []
            for t, x in stops:
                sid = slug(t)[:48] or 'stop'
                while sid in seen:
                    sid += '-2'
                seen.add(sid)
                lis.append(f'<li><b>{t}</b> {x}</li>')
            out.append(f'<details class="tl" id="line-{slug(name)}"><summary><span class="tl-b" aria-hidden="true">R{i}</span>'
                       f'<span class="tl-n"><b>{html.escape(name)}</b><span>{html.escape(sell)}</span></span>'
                       f'<span class="tl-c">{len(stops)}<small>{"stop" if len(stops) == 1 else "stops"}</small></span></summary>'
                       f'<ol class="tl-s">{"".join(lis)}</ol></details>')
        return '\n'.join(out)

    def count(self):
        return sum(len(s) for _, _, s in self.lines)


def item(t, base=''):
    raw = re.sub(r'\]\([^)]*\)', '', re.sub(r'[*`\[]', '', t))
    for start, title in TITLES:
        if raw.startswith(start):
            return (html.escape(title), inline(t, base))
    title, rest = split_title(t)
    return (inline(title, base), inline(rest, base))


def build_index(readme, relay):
    R = 'relay/README.md'
    ix = Index()
    ix.line('In the app', 'Every route timed, only the game moved, and the truth when nothing helps.',
            [(inline(re.sub(r'\*\*', '', r[0])), inline(r[1])) for r in table(section(readme, 'What you get'))] +
            [(html.escape(t), html.escape(x)) for t, x in APP])
    two = section(readme, 'Two lines, then play')
    ix.line('Set up', 'One file on your PC, one line on a server, one code to paste.',
            [item(re.sub(r'^\*\*(\d+)\. (.+?)\*\*:?', r'**\2**', p)) for p in paras(two) if p.startswith('**')] +
            [('No server?', inline(p.split('? ', 1)[1])) for p in paras(two) if p.startswith('No server')])
    free = section(readme, 'Get a free relay').split("### On a friend's PC")[0]
    fp = paras(section(readme, "On a friend's PC", '###'))
    stops = [item(s) for p in paras(free) for s in sentences(p)]
    stops += [(f'On a free server, step {i}', inline(s)) for i, s in enumerate(numbered(free), 1)]
    stops += [("A friend's PC", inline(fp[0].split(': ', 1)[0] + ':'))]
    stops += [item(s) for s in sentences(fp[0].split(': ', 1)[1])] + [item(s) for p in fp[1:] for s in sentences(p)]
    code = paras(section(relay, 'The relay code'))
    stops += [item(s, R) for p in code for s in sentences(p)]
    ix.line('Relays', "Put a relay where the game is: a free cloud server, a friend's PC, or your own.", stops)
    run = section(relay, 'Running it')
    rp = paras(run)
    stops = [('One line', inline(rp[0], R))] + [item(s, R) for s in sentences(rp[1])]
    stops += [(inline(r[0], R), inline(r[1], R)) for r in table(run)]
    hand = re.search(r'By hand, anywhere:\s*```sh\n(.*?)```', run, re.S).group(1)
    cmds = [re.sub(r'\s+#.*', '', ln).strip() for ln in hand.strip().splitlines()]
    stops += [item(x, R) for p in rp[2:] if not p.startswith('By hand') for x in sentences(p)]
    stops.append(('By hand, anywhere', ', '.join(f'<code>{html.escape(c)}</code>' for c in cmds)))
    ix.line('Running a relay', 'A locked-down service from one line, and five commands to look after it.', stops)
    ix.line("What the relay will and won't carry", "Built so it can't be an open proxy: one key, one game server, public addresses only.",
            [item(b, R) for b in bullets(section(relay, "What it will and won't carry"))])
    safe = details(readme, 'Is it safe?')
    win = details(readme, 'Windows says "Windows protected your PC"')
    ix.line('Safety', 'Your PC, your server, your code and your account, each looked after.',
            [item(b) for b in bullets(safe)] + [item(s) for s in sentences(paras(win)[0])])
    how = details(readme, 'How it works')
    hp = paras(how)
    ix.line('How it works', 'Detect the server, time every path, move only the game.',
            [item(s) for n in numbered(how) for s in sentences(n)] + [item(s) for s in sentences(hp[-1])])
    proto = section(relay, 'The protocol')
    ix.line('The protocol', 'A 16-byte header and eight kinds of packet, all of it public.',
            [('The header', inline(paras(proto)[0].split(': ', 1)[1], R))] +
            [(inline(r[0].replace('`', '')), inline(r[1].capitalize() + '. ' + r[2], R)) for r in table(proto)])
    vs = table(section(readme, 'Riftline next to a paid booster'))
    ix.line('Next to a paid booster', 'The same idea as a subscription booster, on a server you own.',
            [(inline(r[0]), inline(r[1]) + ' <span class="vs">(a typical booster: ' + inline(r[2]) + ')</span>') for r in vs])
    build = details(readme, 'Build it yourself')
    ix.line('Build it yourself', 'No SDK and no Visual Studio: the compiler that ships with Windows.',
            [item(s) for s in sentences(paras(build)[0])])
    tested = details(readme, "What's been tested")
    ix.line('Tested', "Every part tested on every change, and plain about what isn't yet.",
            [item(b) for b in bullets(tested)] + [item(p) for p in paras(tested)] +
            [item(b, R) for b in bullets(section(relay, 'Tests'))])
    return ix


def faq_jsonld(page):
    qs = []
    for q, a in re.findall(r'<details><summary>(.*?)</summary>\s*<div>(.*?)</div></details>', page, re.S):
        def text(s):
            return html.unescape(re.sub(r'\s+', ' ', re.sub(r'<[^>]+>', '', s))).strip()
        qs.append({'@type': 'Question', 'name': text(q), 'acceptedAnswer': {'@type': 'Answer', 'text': text(a)}})
    assert qs, 'no FAQ found'
    return json.dumps({'@context': 'https://schema.org', '@type': 'FAQPage', 'mainEntity': qs}, ensure_ascii=False, indent=2)


def version(changelog):
    return re.search(r'^## v(\d+\.\d+\.\d+)', changelog, re.M).group(1)


def main():
    readme = (REPO / 'README.md').read_text(encoding='utf-8').replace('\r\n', '\n')
    relay = (REPO / 'relay/README.md').read_text(encoding='utf-8').replace('\r\n', '\n')
    ver = version((REPO / 'CHANGELOG.md').read_text(encoding='utf-8'))
    relay_ver = re.search(r'^VERSION = "(.+)"', (REPO / 'relay/relay.py').read_text(encoding='utf-8'), re.M).group(1)
    ix = build_index(readme, relay)
    page = (HERE / 'template.html').read_text(encoding='utf-8')
    page = page.replace('{{FEATURES}}', ix.html()).replace('{{FEATURE_COUNT}}', str(ix.count()))
    page = page.replace('{{LINE_COUNT}}', str(len(ix.lines))).replace('{{VERSION}}', ver).replace('{{RELAY_VERSION}}', relay_ver)
    page = page.replace('{{FAQ_JSONLD}}', faq_jsonld(page))
    earth = (HERE / 'earth.js').read_bytes().replace(b'\r\n', b'\n')  # the turning Earth in the first screen
    (REPO / 'site/earth.js').write_bytes(earth)
    page = page.replace('{{EARTH}}', './earth.js?' + hashlib.sha256(earth).hexdigest()[:8])
    left = re.findall(r'\{\{[A-Z_]+\}\}', page)
    assert not left, left
    (REPO / 'site/index.html').write_bytes(page.encode('utf-8'))
    print(f'site/index.html: {len(page.encode("utf-8")) // 1024} KB, v{ver}, {len(ix.lines)} lines, {ix.count()} features')
    for t in UNTITLED:
        print('  no title for a stop, add one to TITLES:', t)


if __name__ == '__main__':
    main()
