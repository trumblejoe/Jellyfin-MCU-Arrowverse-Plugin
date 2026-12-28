"""Franchise tracking, from TheTVDB's official franchise lists (thetvdb.com/lists, no API key).

  find TEXT                  search the catalogue (~1,000 franchises)
  add SLUG [--name NAME]     write a release-order list for a franchise, and track it
  catalogue OUT.json         refresh the catalogue kept on the data branch (franchises.json)

tools/lists/franchises.json holds the tracked franchises:
  "tracked": { "<TheTVDB list slug>": { "lists": [our list files], "ignore": [slugs left out on purpose] } }
The weekly updater calls new_titles() to put a franchise's new films and series into its lists.

Run as: python3 -I tools/lists/franchises.py find "star trek"
Never prints episode titles (only show names, codes, and movie titles as they appear in the lists).
"""
import argparse
import json
import os
import re
import sys
import urllib.error
import uuid
from datetime import date, datetime, timedelta

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import tvdb  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
LISTS = os.path.join(HERE, "..", "..", "src", "Jellyfin.Plugin.WatchOrder", "Lists")
TRACKED = os.path.join(HERE, "franchises.json")
SHOWS = os.path.join(HERE, "shows.json")
LOOKBACK_DAYS = 120   # an older title that turns up on TheTVDB is reported, not added at the end
NOTICE_DAYS = 60      # how early a dated title is reported for a hand-ordered list
MIN_MINUTES = 40
NOT_FICTION = {"Documentary", "Reality", "Talk Show", "News", "Game Show", "Podcast", "Awards Show"}
MOVIE = re.compile(r"^(?:movie|upcoming):\s*(?:movie:\s*)?(.+?)\s*\((\d{4})[^)]*\)(.*)$", re.I)


def load(path):
    return json.load(open(path, encoding="utf-8"))


def save(path, data):
    open(path, "w", encoding="utf-8", newline="\n").write(json.dumps(data, indent=2, ensure_ascii=False) + "\n")


def plain(title):
    """TheTVDB adds a year to some names ("The Continental (2023)"); the lists write it themselves."""
    return re.sub(r"\s*\(\d{4}\)$", "", title)


def id_text(ids):
    """' | tmdb:123 | imdb:tt456' for a movie line."""
    return "".join(f" | {k}:{ids[k]}" for k in ("tmdb", "imdb") if ids.get(k))


def is_story(kind, title, d):
    """Whether a franchise entry belongs in a watch order: not a documentary or a short clip."""
    if NOT_FICTION & set(d["genres"]) or tvdb.NOT_A_STORY.search(title):
        return False
    return kind == "series" or d["runtime"] is None or d["runtime"] >= MIN_MINUTES


def contents(lines):
    """What a list already has: ([(movie titles, year)], {show names, normalized, with and without year})."""
    movies, shows = [], set()
    for line in lines:
        if line.startswith("@"):
            shows |= {tvdb.norm(line[1:]), tvdb.norm(plain(line[1:].strip()))}
        elif m := MOVIE.match(line.strip()):
            titles = [m[1]] + [re.sub(r"^\s*alt:", "", a) for a in m[3].split("|")[1:] if not a.strip().startswith("tvdb:")]
            movies.append(({tvdb.norm(t) for t in titles}, int(m[2])))
    return movies, shows


def has(have, kind, title, year, slug, slugs):
    movies, shows = have
    name = tvdb.norm(plain(title))
    if kind == "movies":
        return any(name in titles and abs(y - year) <= 1 for titles, y in movies)
    return any(s == slug and tvdb.norm(show) in shows for show, s in slugs.items())


def new_titles(list_file, today, changes, notes):
    """Compares every tracked franchise with its lists. 'auto' (release-order) lists get new titles
    by themselves: a dated film as an 'upcoming: movie:' line, a series as its '@' line (episodes
    then flow in as they air). Hand-ordered lists get a note, since only a person knows the place.
    list_file(key) returns the updater's ListFile for a list."""
    tracked, shows = load(TRACKED)["tracked"], load(SHOWS)
    added_show = False
    for franchise, info in tracked.items():
        try:
            titles = tvdb.franchise(franchise)
        except OSError as e:
            print(f"Couldn't read the franchise list '{franchise}' ({e}); skipped this week.")
            continue
        for kind, slug, title, _ in titles:
            if slug in info.get("ignore", []):
                continue
            for key in info["lists"]:
                lf = list_file(key)
                if lf.field("updates") == "finished":
                    continue
                have = contents(lf.lines)
                if kind == "series" and has(have, kind, title, 0, slug, shows["slugs"]):
                    continue
                d = tvdb.details(kind, slug)
                if d is None or not d["released"] or not is_story(kind, title, d):
                    continue  # not dated yet: looked at again next week
                due = date.fromisoformat(d["released"])
                name = plain(title)
                if has(have, kind, title, due.year, slug, shows["slugs"]):
                    continue
                label = f"**{name}** ({d['released']})"
                if lf.field("updates") != "auto":
                    if due <= today + timedelta(days=NOTICE_DAYS):
                        notes.append(f"{lf.field('playlist')}: {label} needs a place in this order.")
                elif due < today - timedelta(days=LOOKBACK_DAYS):
                    notes.append(f"{lf.field('playlist')}: TheTVDB now includes {label}, an older title. "
                                 "Ask Claude to add it or leave it out.")
                elif kind == "movies":
                    if due > today:
                        lf.append([f"upcoming: movie: {name} ({d['released']}){id_text(d['ids'])}"])
                    else:
                        lf.append([f"movie: {name} ({due.year}){id_text(d['ids'])}"])
                    changes.append(f"- **{lf.field('playlist')}**: added movie {name} ({d['released']})")
                else:
                    show = f"{name} ({due.year})"
                    lf.append([f"@ {show}"])
                    shows["slugs"][show] = slug
                    added_show = True
                    changes.append(f"- **{lf.field('playlist')}**: now follows the series {show}")
    if added_show:
        shows["slugs"] = dict(sorted(shows["slugs"].items()))
    return shows if added_show else None


def compress(codes):
    out = []
    for s, e in codes:
        if out and out[-1][0] == s and out[-1][2] + 1 == e:
            out[-1][2] = e
        else:
            out.append([s, e, e])
    return [f"S{s:02}E{a:02}" + (f"-E{b:02}" if b != a else "") for s, a, b in out]


def release_lines(titles, today):
    """[(kind, slug, title, year or None)] -> (list lines in release order, {show line name: slug}, slugs left out)."""
    items, shows, left_out, later = [], {}, [], []
    for order, (kind, slug, title, listed) in enumerate(titles):
        d = tvdb.details(kind, slug)
        if d is None or not is_story(kind, title, d):
            left_out.append(slug)
            continue
        if not d["released"]:
            continue  # announced, no date: the weekly check picks it up
        # The franchise list has a film's original year; the US release can be a year later.
        name, year = plain(title), listed or d["released"][:4]
        released = d["released"]
        if kind == "movies" and not released.startswith(str(year)):   # e.g. only a re-release has a US date
            released = next((x for x in d["dates"] if x.startswith(str(year))), released)
        if kind == "movies":
            if d["released"] > today.isoformat():
                later.append(f"upcoming: movie: {name} ({d['released']}){id_text(d['ids'])}")
            else:
                items.append((released, "", order, 0, 0, f"movie: {name} ({year}){id_text(d['ids'])}"))
            continue
        show = f"{name} ({year})"
        shows[show] = slug
        aired = [(datetime.strptime(a, "%B %d, %Y").date().isoformat(), code) for code, a in tvdb.episodes(slug) if a]
        aired = [(a, int(c[1:3]), int(c[4:6])) for a, c in aired if int(c[1:3]) > 0 and a <= today.isoformat()]
        times = tvdb.airstamps(slug) if aired else {}   # shows on the same night: by time slot
        items += [(a, times.get((s, e), tvdb.NO_TIME), order, s, e, show) for a, s, e in aired]
        if not aired:
            later.append(f"@ {show}")

    lines, current, codes = [], None, []
    for _, _, _, season, episode, text in sorted(items):
        if text != current:
            lines += compress(codes)
            codes = []
            lines.append(text if season == 0 else f"@ {text}")
            current = text
        if season:
            codes.append((season, episode))
    return lines + compress(codes) + later, shows, left_out


def add(slug, name, today):
    try:
        titles = tvdb.franchise(slug)
    except urllib.error.HTTPError as e:
        if e.code != 404:
            raise
        titles = []
    if not titles:
        raise SystemExit(f"TheTVDB has no franchise list '{slug}' (or it's empty). Use 'find' to look it up.")
    tracked, shows = load(TRACKED), load(SHOWS)
    if slug in tracked["tracked"]:
        raise SystemExit(f"'{slug}' is already tracked: {', '.join(tracked['tracked'][slug]['lists'])}.")
    if not name:
        entry = next((f for f in catalogue() if f["slug"] == slug), None)
        name = re.sub(r"\s+Franchise$", "", entry["name"]) if entry else slug.replace("-", " ").title()
    key = re.sub(r"[^a-z0-9]+", "-", name.lower().replace("'", "")).strip("-") + "-release-order"
    path = os.path.join(LISTS, key + ".txt")
    if os.path.exists(path):
        raise SystemExit(f"{key}.txt already exists.")
    lines, new_shows, left_out = release_lines(titles, today)
    if not lines:
        raise SystemExit(f"Nothing in '{slug}' has been released yet.")
    movies = sum(l.startswith("movie:") for l in lines)
    parts = ([f"{movies} films"] if movies > 1 else ["1 film"] if movies else []) + (
        [f"{len(new_shows)} series"] if new_shows else [])
    header = [f"# {name} in release order, built from https://thetvdb.com/lists/{slug}",
              f"# id: {uuid.uuid4()}",
              f"playlist: {name} Release",
              f"description: The {name.removeprefix('The ')} franchise in release order ({' and '.join(parts)}). Good for a first watch.",
              "updates: auto", ""]
    open(path, "w", encoding="utf-8", newline="\n").write("\n".join(header + lines) + "\n")
    shows["slugs"] = dict(sorted({**shows["slugs"], **new_shows}.items()))
    save(SHOWS, shows)
    tracked["tracked"][slug] = {"lists": [key], "ignore": left_out}
    save(TRACKED, tracked)
    return key, name, parts


def with_guides(config):
    """Every franchise the plugin covers: tracked ones, and those that come from an online guide."""
    return {**config["tracked"], **{slug: {"lists": names} for slug, names in config["guides"].items()}}


def catalogue():
    out, page = [], 1
    while found := tvdb.catalogue_page(page):
        out += found
        page += 1
    return out


def refresh_catalogue(path, today):
    """Writes franchises.json; returns the franchises that weren't in the previous copy."""
    old = {f["slug"]: f for f in load(path)["franchises"]} if os.path.exists(path) else {}
    tracked = with_guides(load(TRACKED))
    fresh = catalogue()
    if len(fresh) < 0.8 * len(old):
        raise SystemExit(f"TheTVDB listed only {len(fresh)} franchises, was {len(old)}; kept the old catalogue.")
    for f in fresh:
        f["firstSeen"] = old.get(f["slug"], {}).get("firstSeen", today.isoformat())
        f["lists"] = tracked.get(f["slug"], {}).get("lists", [])
    fresh.sort(key=lambda f: (-f["favorites"], f["name"]))
    save(path, {"source": "https://thetvdb.com/lists", "franchises": fresh})
    return [f for f in fresh if old and f["slug"] not in old]


def table(franchises):
    return "\n".join(["| Franchise | Titles | Slug (for \"add\") | In the plugin |", "|---|---|---|---|"] + [
        f"| {f['name'].replace('|', '/')} | {f['titles']} | `{f['slug']}` | {'yes' if f['lists'] else ''} |" for f in franchises])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--today", default=date.today().isoformat())
    sub = ap.add_subparsers(dest="command", required=True)
    find = sub.add_parser("find")
    find.add_argument("text")
    find.add_argument("--catalogue", help="search this saved franchises.json instead of the site")
    new = sub.add_parser("add")
    new.add_argument("slug")
    new.add_argument("--name", default="")
    refresh = sub.add_parser("catalogue")
    refresh.add_argument("path")
    args = ap.parse_args()
    today = date.fromisoformat(args.today)

    if args.command == "find":
        tracked = with_guides(load(TRACKED))
        everything = load(args.catalogue)["franchises"] if args.catalogue else catalogue()
        hits = [f for f in everything if all(tvdb.norm(w) in tvdb.norm(f["name"] + f["slug"]) for w in args.text.split())]
        for f in hits:
            f["lists"] = tracked.get(f["slug"], {}).get("lists", [])
        print(table(hits) if hits else f"No franchise matches \"{args.text}\".")
    elif args.command == "add":
        key, name, parts = add(args.slug, args.name.strip(), today)
        print(f"Added **{name} Release** ({' and '.join(parts)}) as `{key}.txt`.")
    else:
        fresh = refresh_catalogue(args.path, today)
        popular = [f for f in load(args.path)["franchises"] if not f["lists"] and f["titles"] >= 3][:25]
        if fresh:
            print("## New on TheTVDB\n" + table(fresh) + "\n")
        print("## Most popular franchises without a list here\n" + table(popular))


if __name__ == "__main__":
    main()
