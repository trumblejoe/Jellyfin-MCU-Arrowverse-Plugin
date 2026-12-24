"""Read TheTVDB aired-order episode numbering, air dates, franchise lists and ids
(public web pages, no API key)."""
import hashlib
import html
import json
import os
import re
import time
import urllib.error
import urllib.request

UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36"
_cache = {}


def _get(url):
    if url not in _cache:
        # Local development only: reuse pages between runs instead of asking the site again.
        folder = os.environ.get("TVDB_CACHE")
        saved = folder and os.path.join(folder, hashlib.sha256(url.encode()).hexdigest())
        if saved and os.path.exists(saved):
            _cache[url] = open(saved, encoding="utf-8").read()
            return _cache[url]
        req = urllib.request.Request(url, headers={"User-Agent": UA})
        with urllib.request.urlopen(req, timeout=60) as r:
            _cache[url] = r.read().decode("utf-8", errors="replace")
        if saved:
            open(saved, "w", encoding="utf-8").write(_cache[url])
        time.sleep(1)  # be polite
    return _cache[url]


def episodes(slug):
    """[(code 'SxxEyy', airdate 'Month D, YYYY' or None)] in TheTVDB aired order.
    Titles are deliberately not returned (spoiler-free)."""
    h = _get(f"https://thetvdb.com/series/{slug}/allseasons/official")
    if "<title>404" in h:
        raise RuntimeError(f"TheTVDB page not found for '{slug}'")
    out = []
    for m in re.finditer(r'(S\d\dE\d\d)</span>(.{0,1500}?)<a href="/series/[^"]*/episodes/\d+"[^>]*>', h, re.S):
        tail = re.split(r"S\d\dE\d\d</span>", h[m.end():], maxsplit=1)[0]  # up to the next episode
        d = re.search(r"([A-Z][a-z]+ \d{1,2}, \d{4})", tail)
        out.append((m.group(1), d.group(1) if d else None))
    return out


def specials(slug):
    """[(code 'S00Eyy', airdate or None, episode page path)] from the Season 0 table."""
    h = _get(f"https://thetvdb.com/series/{slug}/seasons/official/0")
    out = []
    for m in re.finditer(r'<td>\s*(S00E\d+)\s*</td>\s*<td>\s*<a href="(/series/[^"]+/episodes/\d+)"', h):
        tail = h[m.end():].split("</tr>", 1)[0]  # the rest of its row
        d = re.search(r"([A-Z][a-z]+ \d{1,2}, \d{4})", tail)
        out.append((m.group(1), d.group(1) if d else None, m.group(2)))
    return out


NOT_A_STORY = re.compile(r"prom|concert|confidential|behind the|making of|documentary|recap|"
                         r"unleashed|extra|special look|first look|trailer|tribute|outtake|interview", re.I)


def is_full_special(path, min_minutes=40):
    """True if a Season 0 entry looks like a full story: long enough, and its title doesn't mark
    it as a concert, documentary, behind-the-scenes, etc. (The title is only checked here,
    never returned or printed.)"""
    h = _get("https://thetvdb.com" + path)
    m = re.search(r"Runtime</strong>\s*<span>\s*(\d+)\s*minutes?", h, re.I) or re.search(r"(\d+)\s*minutes", h)
    title = re.search(r"<title>([^<]*)", h)
    if not m or int(m.group(1)) < min_minutes:
        return False
    return not (title and NOT_A_STORY.search(html.unescape(title.group(1))))


def series_id(slug):
    """TheTVDB numeric series id (used to look the show up on TVmaze for air times)."""
    h = _get(f"https://thetvdb.com/series/{slug}")
    m = re.search(r"TheTVDB\.com Series ID</strong>\s*<span>\s*(\d+)", h) or re.search(r'/series/(\d+)/', h)
    return int(m.group(1)) if m else None


NO_TIME = "~"   # sorts after every air time: streaming releases and unknown times go last on their day
_tvmaze = {}


def airstamps(slug):
    """{(season, episode): 'ISO airstamp'} from TVmaze, to order same-day episodes. Optional."""
    if slug not in _tvmaze:
        _tvmaze[slug] = {}
        try:
            sid = series_id(slug)
            if sid:
                req = urllib.request.Request(f"https://api.tvmaze.com/lookup/shows?thetvdb={sid}", headers={"User-Agent": UA})
                with urllib.request.urlopen(req, timeout=60) as r:
                    show = json.load(r)
                with urllib.request.urlopen(f"https://api.tvmaze.com/shows/{show['id']}/episodes", timeout=60) as r:
                    for e in json.load(r):
                        if e.get("season") and e.get("number") and e.get("airstamp") and e.get("airtime"):  # without an airtime the stamp is just noon
                            _tvmaze[slug][(e["season"], e["number"])] = e["airstamp"]
        except Exception:  # air times are only a tie-breaker; dates still order correctly
            pass
    return _tvmaze[slug]


def catalogue_page(page):
    """One page of TheTVDB's official franchise lists: [{slug, name, titles, favorites}], or []."""
    out = []
    for block in _get(f"https://thetvdb.com/lists?page={page}").split('<div class="row mb-3">')[1:]:
        m = re.search(r'<h3[^>]*><a href="/lists/([^"/]+)">([^<]+)</a>', block)
        if not m:
            continue

        def count(icon):
            n = re.search(rf'{icon}"[^>]*></i>\s*(\d+)', block)
            return int(n.group(1)) if n else 0
        out.append({"slug": m.group(1), "name": html.unescape(m.group(2)).strip(),
                    "titles": count("fa-film"), "favorites": count("fa-star")})
    return out


def franchise(slug):
    """A franchise list's titles: [(kind 'movies' or 'series', slug, title, year or None)]."""
    h = _get(f"https://thetvdb.com/lists/{slug}")
    out = []
    for m in re.finditer(r'<h3[^>]*><a href="/(movies|series)/([^"/]+)">([^<]+)</a></h3>(.{0,900})', h, re.S):
        year = re.search(r"\b(19\d\d|20\d\d)\b", re.sub(r"<[^>]+>|<!--.*?-->", " ", m.group(4).split("<p>")[0]))
        item = (m.group(1), m.group(2), html.unescape(m.group(3)).strip(), int(year.group(1)) if year else None)
        if item not in out:
            out.append(item)
    return out


def _field(h, name):
    """The '<li><strong>Name</strong> ...</li>' block of a movie or series page."""
    m = re.search(rf"<strong>\s*{name}\s*</strong>(.*?)</li>", h, re.S)
    return m.group(1) if m else ""


def details(kind, slug):
    """(slug, or a series' numeric id) A movie's or series' English title, release date (ISO; US first, else worldwide, else the
    earliest), runtime, genres and database ids. None if there's no such page."""
    try:
        h = _get(f"https://thetvdb.com/dereferrer/{kind}/{slug}" if isinstance(slug, int) else f"https://thetvdb.com/{kind}/{slug}")
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None
        raise
    if "<title>404" in h:
        return None
    name = re.search(r'<h1[^>]*id="series_title"[^>]*>\s*([^<]+)', h) or re.search(r"<title>([^<]+?) - (?:TheTVDB|The TVDB)", h)
    english = re.search(r'data-language="eng"[^>]*data-title="([^"]*)"', h)
    dates = {}
    for m in re.finditer(r"<small[^>]*>([^<]*)</small>\s*([A-Z][a-z]+ \d{1,2}, \d{4})", _field(h, "Released")):
        dates.setdefault(m.group(1).strip(), time.strftime("%Y-%m-%d", time.strptime(m.group(2), "%B %d, %Y")))
    first = re.search(r"[A-Z][a-z]+ \d{1,2}, \d{4}", _field(h, "First Aired"))
    if first:
        dates["first"] = time.strftime("%Y-%m-%d", time.strptime(first.group(0), "%B %d, %Y"))
    released = dates.get("United States of America") or dates.get("Worldwide") or min(dates.values(), default=None)
    runtime = re.search(r"(\d+)\s*minutes", _field(h, "Runtime"))
    number = re.search(r"TheTVDB\.com (?:Movie|Series) ID</strong>\s*<span>\s*(\d+)", h)
    imdb = re.search(r"imdb\.com/title/(tt\d+)", h)
    tmdb = re.search(r"themoviedb\.org/(?:movie|tv)/(\d+)", h)
    return {
        "title": html.unescape((english or name).group(1)).strip() if (english or name) else None,
        "released": released,
        "dates": sorted(dates.values()),
        "runtime": int(runtime.group(1)) if runtime else None,
        "genres": [html.unescape(g) for g in re.findall(r'href="/genres/[^"]*">([^<]+)', h)],
        "ids": {k: v for k, v in (("tmdb", tmdb and int(tmdb.group(1))), ("imdb", imdb and imdb.group(1)),
                                  ("tvdb", number and int(number.group(1)))) if v},
    }


def norm(t):
    return re.sub(r"[^a-z0-9]", "", html.unescape(t).lower().replace("&", "and"))
