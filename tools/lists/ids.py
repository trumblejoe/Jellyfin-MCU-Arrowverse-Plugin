"""Database ids (TheTVDB, TMDB, IMDb, Nitrate) for the shows and guide movies, in Lists/ids.json, so the plugin
can match a library by id and not only by name. Movies in our own lists carry their ids on the
'movie:' line instead ('| tmdb:123 | imdb:tt456 | nitrate:mv-0a1b2c3d'); this adds the Nitrate ones.

  "shows":  "Show (premiere year)" -> ids, for every show in the lists and in the two guides.
  "movies": key -> ids, for the MCU guide's movies. The key is a hash of the title and year (see
            movie_key), so no title from the guide is ever written to git.

Usage: python3 -I tools/lists/ids.py [--all]   (--all also looks up guide movies older than LOOKBACK_DAYS)
Prints counts and show names only.
"""
import argparse
import hashlib
import html
import json
import os
import re
import sys
import unicodedata
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import date, timedelta

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import nitrate  # noqa: E402
import tvdb  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
LISTS = os.path.join(HERE, "..", "..", "src", "Jellyfin.Plugin.WatchOrder", "Lists")
IDS = os.path.join(LISTS, "ids.json")
MCU = "https://aaronperris.com/mcu/mcu.json"
ARROWVERSE = "https://raw.githubusercontent.com/trumblejoe/Jellyfin-MCU-Arrowverse-Plugin/data/arrowverse.snapshot.json"
LOOKBACK_DAYS = 200


def normalize(title):
    """The same folding as LibraryMatcher.Normalize in the plugin (IdStoreTests checks they agree)."""
    s = re.sub(r"\(\d{4}\)\s*$", "", html.unescape(title).strip().lower()).strip()
    s = s.replace("&", " and ").replace("\u2019", "'")
    for prefix in ("marvel's ", "marvel studios' ", "dc's "):
        s = s.removeprefix(prefix)
    return "".join(c for c in unicodedata.normalize("NFD", s) if c.isalnum())


def movie_key(title, year):
    return hashlib.sha256(f"{normalize(title)}|{year}".encode()).hexdigest()[:16]


def slugify(title):
    s = unicodedata.normalize("NFD", html.unescape(title).lower().replace("&", "and"))
    s = "".join(c for c in s if not unicodedata.combining(c))
    return re.sub(r"[^a-z0-9]+", "-", re.sub(r"['\u2019.]", "", s)).strip("-")


_known = {}   # (normalized title, year) -> TheTVDB slug, for movies whose slug isn't their title


def add_known_pages():
    for franchise in ("marvel-cinematic-universe", "x-men", "spider-man", "avengers", "iron-man"):
        for kind, slug, title, year in tvdb.franchise(franchise):
            if kind == "movies" and year:
                _known[(normalize(title), year)] = slug


def lookup(kind, title, year):
    """Ids of the TheTVDB page with this exact title and (within a year) this release year, or None."""
    bare = re.sub(r"^(?:marvel's|marvel\u2019s|dc's|dc\u2019s)\s+", "", title, flags=re.I)
    slugs = [] if year is None else dict.fromkeys([slugify(title), slugify(bare), f"{slugify(title)}-{year}", f"{slugify(bare)}-{year}"])
    known = [_known[(normalize(title), y)] for y in (year or 0, (year or 0) - 1, (year or 0) + 1)
             if kind == "movies" and (normalize(title), y) in _known]
    for slug in [*known, *slugs]:
        d = tvdb.details(kind, slug)
        if d and d["released"] and d["title"] and abs(int(d["released"][:4]) - year) <= 1 \
                and normalize(d["title"]) == normalize(title) and d["ids"]:
            return d
    return lookup_show(title, year) if kind == "series" else None


def lookup_show(title, year):
    """A show found by name on TVmaze, which knows its TheTVDB id. Without a year, only if the name
    belongs to a single show."""
    hits = [h["show"] for h in fetch_json("https://api.tvmaze.com/search/shows?q=" + urllib.parse.quote(title))]
    hits = [h for h in hits if normalize(h["name"]) == normalize(title) and h["externals"].get("thetvdb")
            and (year is None or abs(int((h["premiered"] or "0")[:4]) - year) <= 2)]
    exact = [h for h in hits if h["name"].lower() == title.lower()]   # "What If...?" is not "What If"
    hits = exact or hits
    return tvdb.details("series", hits[0]["externals"]["thetvdb"]) if len(hits) == 1 else None


def fetch_json(url):
    with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": tvdb.UA}), timeout=60) as r:
        return json.load(r)


def wanted_shows():
    """{(normalized name): (name, earliest year or None)} for shows named by the guides and lists."""
    shows = {}

    def want(name, year):
        old = shows.get((normalize(name), None))
        shows[(normalize(name), None)] = (name, min(filter(None, [year, old and old[1]]), default=None))
    for e in fetch_json(MCU):
        if e.get("show"):
            want(e["show"], int(e["release_date"][:4]) if (e.get("release_date") or "")[:4].isdigit() else None)
    for e in fetch_json(ARROWVERSE)["Items"]:
        if e.get("SeriesName"):
            want(e["SeriesName"], e.get("Year"))
    for f in sorted(os.listdir(LISTS)):
        if f.endswith(".txt"):
            for line in open(os.path.join(LISTS, f), encoding="utf-8"):
                if line.startswith("@"):
                    m = re.match(r"@\s*(.*?)(?:\s*\((\d{4})\))?\s*$", line)
                    if m[2]:
                        shows[(normalize(m[1]), int(m[2]))] = (m[1], int(m[2]))
                    else:
                        want(m[1], None)
                elif m := re.search(r"\| tvdb: (\S.*?) \((\d{4})\) S\d+E", line):
                    shows[(normalize(m[1]), int(m[2]))] = (m[1], int(m[2]))
    return shows


def add_nitrate_to_lines(db, save):
    """Puts Nitrate ids on the lists' movie lines (and all ids on lines without any). Returns how many."""
    count = 0
    for name in sorted(os.listdir(LISTS)):
        if not name.endswith(".txt"):
            continue
        path = os.path.join(LISTS, name)
        before = open(path, encoding="utf-8").read()
        lines = before.split("\n")
        for i, line in enumerate(lines):
            m = re.match(r"movie:\s*(.*?)\s*\((\d{4})\)", line)
            if not m or "nitrate:" in line:
                continue
            has = dict(re.findall(r"\|\s*(tmdb|imdb):(\S+)", line))
            found = db.add("mv-", has, m[1], int(m[2]))
            new = [f"{k}:{found[k]}" for k in ("tmdb", "imdb", "nitrate") if k in found and k not in has]
            if new:
                lines[i] = " | ".join([line.rstrip(), *new])
                count += 1
        if save and "\n".join(lines) != before:
            open(path, "w", encoding="utf-8", newline="\n").write("\n".join(lines))
    return count


def refresh(today, slugs, save=True, everything=False):
    """Fills in missing ids. Returns True if anything was added. Ids are a bonus (names still match
    without them), so a site being down never fails the weekly run."""
    data = json.load(open(IDS, encoding="utf-8")) if os.path.exists(IDS) else {"shows": {}, "movies": {}}
    before = json.dumps(data, sort_keys=True)
    unresolved = []
    lines = 0
    db = None
    try:
        db = nitrate.Database()
    except OSError as e:
        print(f"Couldn't read the Nitrate database ({e}); trying again next week.")
    try:
        have = {}
        for key in data["shows"]:
            have.setdefault(normalize(key), []).append(int(key[-5:-1]))
        by_name = {(normalize(n), int(n[-5:-1]) if n.endswith(")") else None): s for n, s in slugs.items()}

        def resolve(item):
            (norm, strict), (name, year) = item
            if any(strict is None or abs(y - strict) <= 1 for y in have.get(norm, [])):
                return None
            slug = by_name.get((norm, strict))
            d = tvdb.details("series", slug) if slug else lookup("series", name, year)
            return (name, strict, d)

        with ThreadPoolExecutor(3) as pool:
            for r in filter(None, pool.map(resolve, wanted_shows().items())):
                name, year, d = r
                own = db.add("tv-", None, name, year) if db and not d else None
                if d and d["ids"] and d["released"]:
                    data["shows"][f"{name} ({year or d['released'][:4]})"] = d["ids"]
                elif own:
                    data["shows"][f"{name} ({year})"] = own
                else:
                    unresolved.append(name)

            since = "" if everything else (today - timedelta(days=LOOKBACK_DAYS)).isoformat()
            films = [(e["title"], int(e["release_date"][:4]), e.get("type")) for e in fetch_json(MCU)
                     if not e.get("show") and e.get("title") and since <= (e.get("release_date") or "") <= today.isoformat()
                     and (e.get("release_date") or "")[:4].isdigit()]
            films = [f for f in films if movie_key(*f[:2]) not in data["movies"]]
            if films:
                add_known_pages()
            found = 0
            # The guide leaves "Marvel One-Shot: " off those shorts' titles.
            full = [("Marvel One-Shot: " if f[2] == "One Shot" else "") + f[0] for f in films]
            for f, d in zip(films, pool.map(lambda i: lookup("movies", full[i], films[i][1]), range(len(films)))):
                found_ids = d["ids"] if d else db.add("mv-", None, *f[:2]) if db else None
                if found_ids:
                    data["movies"][movie_key(*f[:2])] = found_ids
                    found += 1
            print(f"Database ids: {len(data['shows'])} shows; {found} of {len(films)} guide movies newly matched.")
    except OSError as e:
        print(f"Couldn't look up some database ids ({e}); trying again next week.")
    if db:
        # Every week, for all of them: the database keeps growing.
        for kind, group in (("tv-", "shows"), ("mv-", "movies")):
            data[group] = {k: db.add(kind, v) for k, v in data[group].items()}
        lines = add_nitrate_to_lines(db, save)
        print("Nitrate ids: " + ", ".join(f"{sum('nitrate' in i for i in data[g].values())} of {len(data[g])} {g}" for g in data)
              + f"; {lines} list lines updated.")
    if unresolved:
        print("No ids found (matched by name only): " + ", ".join(sorted(set(unresolved))))
    data = {k: dict(sorted(v.items())) for k, v in data.items()}
    changed = json.dumps(data, sort_keys=True) != before
    if changed and save:
        rows = {k: ",\n".join(f"    {json.dumps(n, ensure_ascii=False)}: {json.dumps(i)}" for n, i in v.items()) for k, v in data.items()}
        open(IDS, "w", encoding="utf-8", newline="\n").write(
            "{\n" + ",\n".join(f'  "{k}": {{\n{v}\n  }}' for k, v in rows.items()) + "\n}\n")
    return changed or lines > 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--all", action="store_true")
    a = ap.parse_args()
    refresh(date.today(), json.load(open(os.path.join(HERE, "shows.json"), encoding="utf-8"))["slugs"], everything=a.all)
