"""Database ids (TheTVDB, TMDB, IMDb) for the shows and guide movies, in Lists/ids.json, so the plugin
can match a library by id and not only by name. Movies in our own lists carry their ids on the
'movie:' line instead ('| tmdb:123 | imdb:tt456').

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
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import date, timedelta

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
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


def lookup(kind, title, year):
    """Ids of the TheTVDB page with this exact title and (within a year) this release year, or None."""
    bare = re.sub(r"^(?:marvel's|marvel\u2019s|dc's|dc\u2019s)\s+", "", title, flags=re.I)
    for slug in dict.fromkeys([slugify(title), slugify(bare), f"{slugify(title)}-{year}", f"{slugify(bare)}-{year}"]):
        d = tvdb.details(kind, slug)
        if d and d["released"] and d["title"] and abs(int(d["released"][:4]) - year) <= 1 \
                and normalize(d["title"]) == normalize(title) and d["ids"]:
            return d
    return None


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
    return shows


def refresh(today, slugs, save=True, everything=False):
    """Fills in missing ids. Returns True if anything was added. Ids are a bonus (names still match
    without them), so a site being down never fails the weekly run."""
    data = json.load(open(IDS, encoding="utf-8")) if os.path.exists(IDS) else {"shows": {}, "movies": {}}
    before = json.dumps(data, sort_keys=True)
    unresolved = []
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
            d = tvdb.details("series", slug) if slug else lookup("series", name, year) if year else None
            return (name, year, d)

        with ThreadPoolExecutor(3) as pool:
            for r in filter(None, pool.map(resolve, wanted_shows().items())):
                name, year, d = r
                if d and d["ids"] and d["released"]:
                    data["shows"][f"{name} ({d['released'][:4]})"] = d["ids"]
                else:
                    unresolved.append(name)

            since = "" if everything else (today - timedelta(days=LOOKBACK_DAYS)).isoformat()
            films = [(e["title"], int(e["release_date"][:4])) for e in fetch_json(MCU)
                     if not e.get("show") and e.get("title") and since <= (e.get("release_date") or "") <= today.isoformat()
                     and (e.get("release_date") or "")[:4].isdigit()]
            films = [f for f in films if movie_key(*f) not in data["movies"]]
            found = 0
            for f, d in zip(films, pool.map(lambda f: lookup("movies", *f), films)):
                if d:
                    data["movies"][movie_key(*f)] = d["ids"]
                    found += 1
            print(f"Database ids: {len(data['shows'])} shows; {found} of {len(films)} guide movies newly matched.")
    except OSError as e:
        print(f"Couldn't look up some database ids ({e}); trying again next week.")
    if unresolved:
        print("No ids found (matched by name only): " + ", ".join(sorted(set(unresolved))))
    data = {k: dict(sorted(v.items())) for k, v in data.items()}
    changed = json.dumps(data, sort_keys=True) != before
    if changed and save:
        rows = {k: ",\n".join(f"    {json.dumps(n, ensure_ascii=False)}: {json.dumps(i)}" for n, i in v.items()) for k, v in data.items()}
        open(IDS, "w", encoding="utf-8", newline="\n").write(
            "{\n" + ",\n".join(f'  "{k}": {{\n{v}\n  }}' for k, v in rows.items()) + "\n}\n")
    return changed


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--all", action="store_true")
    a = ap.parse_args()
    refresh(date.today(), json.load(open(os.path.join(HERE, "shows.json"), encoding="utf-8"))["slugs"], everything=a.all)
