"""Proposes recommended breaks in the watch orders: 'break: 1 week' lines in the built-in lists
(src/Jellyfin.Plugin.WatchOrder/Lists/*.txt) and 'after ...: 1 week' lines for the playlists that
come from guide sites (src/Jellyfin.Plugin.WatchOrder/Breaks/*.txt).

Where a break goes (never one right after another: enough has to have been watched since the last):
  - Release orders: where nothing came out for a long time, compared with the pace around it. So
    Iron Man and the films two years later are kept apart, but yearly Harry Potter films aren't.
  - Every order: where a season that plays straight through ends.
How long: a gap of 3 to 6 months is 3 days, 6 to 12 months 1 week, over a year 1 month;
the end of a season is 3 days in a release order and 1 week in a story order (which has no gaps to go by).

Each file's 'breaks: YYYY-MM-DD' line says how far this has looked. Breaks are only added after
titles that came out later than that, so anything changed or removed by hand stays that way. To
start a file again, delete that line and its breaks. A list with 'breaks: 9999-12-31' is left alone.

Never prints titles: only counts, show names and SxxEyy codes.

Usage: python3 -I tools/lists/breaks.py [--entries entries.json] [--lists] [--dry-run] [--today D] [--show]
  --entries  the guide playlists, from 'dotnet run --project tools/GuideDataUpdater -- --entries <data folder>'
  --lists    the built-in lists, with air dates from TheTVDB
"""
import argparse
import json
import os
import re
import statistics
import sys
from datetime import date, datetime

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import tvdb  # noqa: E402

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
PLUGIN = os.path.join(ROOT, "src", "Jellyfin.Plugin.WatchOrder")
LISTS = os.path.join(PLUGIN, "Lists")
BREAKS = os.path.join(PLUGIN, "Breaks")

FILM = 3            # a film counts as three episodes
LONG_GAP = 90       # days without a release before it can be a break
YEAR_ONLY_GAP = 270  # the same where only a film's year is known
PACE = 1.5          # and this much longer than the gaps around it
ROUGH_PACE = 2.5    # or this much, where only years are known (they can be most of a year out)
AFTER_LONG = 6      # how much has to be watched since the last break, in episodes: before a gap of ten months or more,
AFTER_GAP = 8       # a shorter gap,
AFTER_SEASON = 20   # the end of a season that played straight through,
AFTER_MIXED = 50    # or the end of any season, where shows that aired side by side take turns
CODE = re.compile(r"^S(\d+)E(\d+)(?:-(?:S(\d+))?E(\d+))?$", re.I)


TVDB_PART = re.compile(r"\|\s*tvdb:\s*(?:(.+?)\s+)?(S\d+E\d+)\S*\s*$", re.I)  # where TheTVDB numbers it differently


def length(days):
    return "3 days" if days < 180 else "1 week" if days < 365 else "1 month"


def propose(entries, story, checked=None):
    """{index: length} of breaks after entries[index]. Entries are dicts: show, season, episode, aired
    (a date or None), rough (only the year is known), short, and has (there's a break after it already)."""
    n = len(entries)
    gaps = [None] * n
    for i in range(n - 1):
        a, b = entries[i]["aired"], entries[i + 1]["aired"]
        gaps[i] = (b - a).days if a and b else None
    last = {}
    for i, e in enumerate(entries):
        if e["show"]:
            last[(e["show"], e["season"])] = i

    def season_ends(i, watched):
        e = entries[i]
        key = (e["show"], e["season"])
        straight = i >= 3 and all((entries[j]["show"], entries[j]["season"]) == key for j in range(i - 3, i))
        return e["show"] and e["season"] and last[key] == i and watched >= (AFTER_SEASON if straight else AFTER_MIXED)

    def long_gap(i):
        g = gaps[i]
        rough = entries[i].get("rough") or entries[i + 1].get("rough")
        if g is None or g < (YEAR_ONLY_GAP if rough else LONG_GAP):
            return False
        around = [abs(gaps[j]) for j in range(max(0, i - 4), min(n - 1, i + 5)) if j != i and gaps[j]]
        return not around or g >= (ROUGH_PACE if rough else PACE) * statistics.median(around)

    out, watched = {}, 0
    for i, e in enumerate(entries[:-1]):
        watched += 0 if e.get("short") else 1 if e["show"] else FILM
        if e.get("has"):
            watched = 0
            continue
        after = max((x for x in (e["aired"], entries[i + 1]["aired"]) if x), default=None)
        if checked and (after is None or after <= checked):
            continue
        found = None
        if not story and long_gap(i) and watched >= (AFTER_LONG if gaps[i] >= 300 else AFTER_GAP):
            found = length(gaps[i])
        elif season_ends(i, watched):
            found = "1 week" if story else "3 days"
        if found:
            out[i] = found
            watched = 0
    return out


def checked_line(lines):
    """(index, date) of the 'breaks:' line, or (None, None)."""
    for i, line in enumerate(lines):
        if line.startswith("breaks:"):
            return i, date.fromisoformat(line.split(":", 1)[1].strip())
    return None, None


def guide_file(key, raw, today):
    """The new text of one guide playlist's break file, and how many breaks were added."""
    path = os.path.join(BREAKS, key + ".txt")
    lines = open(path, encoding="utf-8").read().rstrip("\n").split("\n") if os.path.exists(path) else [
        f"# Breaks of the playlist '{key}'. See tools/lists/breaks.py and Sources/GuideBreaks.cs.",
        "# Movies are named by a hash, so this file holds no titles.", ""]
    at, checked = checked_line(lines)
    have = {m[1].lower() for m in (re.match(r"after\s+(.+?)\s*:", l) for l in lines) if m}
    entries = [dict(e, aired=e["aired"] and date.fromisoformat(e["aired"]), short=e["isShort"],
                    has=(e["name"] or "").lower() in have) for e in raw]
    story = "chronological" in key or "sacred" in key
    new = propose(entries, story, checked)
    added = [f"after {entries[i]['name']}: {b}" for i, b in new.items() if entries[i]["name"]]
    if at is None:
        lines.insert(3, f"breaks: {today}")
    elif added:
        lines[at] = f"breaks: {today}"
    return path, "\n".join(lines + added) + "\n", entries, new


def list_entries(lines, slugs):
    """A built-in list's entries, each with the line it's on."""
    out, show, dates, specials = [], None, {}, {}
    for at, raw in enumerate(lines):
        line = raw.strip()
        if line.startswith("@"):
            show = line[1:].strip()
        elif line.startswith("movie:"):
            m = re.match(r"movie:\s*.+?\s*\((\d{4})\)", line)
            out.append({"show": None, "season": None, "episode": None, "rough": True, "line": at,
                        "aired": date(int(m[1]), 7, 1) if m else None})
        elif line.startswith("break:") and out:
            out[-1]["has"] = True
        elif m := CODE.match(line.split("|")[0].strip()):
            other = TVDB_PART.search(line)
            slug = slugs.get(other[1] if other and other[1] else show)
            if slug and slug not in dates:
                dates[slug] = {c: datetime.strptime(d, "%B %d, %Y").date() for c, d in tvdb.episodes(slug) if d}
            season, first = int(m[1]), int(m[2])
            there = CODE.match(other[2]) if other else m
            for e in range(first, int(m[4] or first) + 1):
                at_tvdb = (int(there[1]), int(there[2]) + e - first)
                if at_tvdb[0] == 0 and slug and slug not in specials:
                    specials[slug] = {c: datetime.strptime(d, "%B %d, %Y").date() for c, d, _ in tvdb.specials(slug) if d}
                known = (specials if at_tvdb[0] == 0 else dates).get(slug, {})
                out.append({"show": show, "season": season, "episode": e, "line": at,
                            "aired": known.get("S{:02}E{:02}".format(*at_tvdb))})
    return out


def list_file(name, slugs, today):
    """The new text of a built-in list. A break can only follow a whole line."""
    path = os.path.join(LISTS, name)
    lines = open(path, encoding="utf-8").read().rstrip("\n").split("\n")
    at, checked = checked_line(lines)
    entries = list_entries(lines, slugs)
    playlist = next(l for l in lines if l.startswith("playlist:"))
    story = not playlist.endswith("Release")
    new = {i: b for i, b in propose(entries, story, checked).items() if entries[i]["line"] != entries[i + 1]["line"]}
    for i in sorted(new, reverse=True):
        lines.insert(entries[i]["line"] + 1, f"break: {new[i]}")
    if at is None:
        lines.insert(next(i for i, l in enumerate(lines) if l.startswith("updates:")) + 1, f"breaks: {today}")
    elif new:
        lines[at] = f"breaks: {today}"
    return path, "\n".join(lines) + "\n", entries, new


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--entries")
    ap.add_argument("--lists", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--show", action="store_true", help="print each new break: show and code, or 'movie'")
    ap.add_argument("--today", default=date.today().isoformat())
    args = ap.parse_args()
    results = []
    if args.entries:
        os.makedirs(BREAKS, exist_ok=True)
        with open(args.entries, encoding="utf-8") as f:
            results += [(k, *guide_file(k, v, args.today)) for k, v in json.load(f).items()]
    if args.lists:
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "shows.json"), encoding="utf-8") as f:
            shows = json.load(f)
        slugs = {**shows["finished"], **shows["slugs"]}
        results += [(n[:-4], *list_file(n, slugs, args.today)) for n in sorted(os.listdir(LISTS)) if n.endswith(".txt")]
    for key, path, text, entries, new in results:
        if not args.dry_run and not (os.path.exists(path) and open(path, encoding="utf-8").read() == text):
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                f.write(text)
        if new or args.show:
            runs = [b - a for a, b in zip([-1, *new], [*new, len(entries) - 1])]
            print(f"{key}: {len(new)} new breaks in {len(entries)} entries; longest stretch {max(runs, default=0)}")
        if args.show:
            for i, b in new.items():
                e, nxt = entries[i], entries[i + 1]
                name = lambda x: f"{x['show']} S{x['season']:02}E{x['episode']:02}" if x["show"] else "movie"
                print(f"  {i + 1:4} {name(e)} ({e['aired']}) -> {name(nxt)} ({nxt['aired']}): {b}")


if __name__ == "__main__":
    main()
