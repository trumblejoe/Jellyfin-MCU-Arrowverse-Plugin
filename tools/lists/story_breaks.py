"""Breaks chosen by reading the stories, not only dates (breaks.py): hands each watch order to a
reader (story-breaks.md is its brief), puts what it chose into the files, and remembers how much of
each list has been read, so a new or grown list is never missed.

  due     which lists have never been read, or have grown by NEW_ENTRIES since
  export  <folder>/<list>.tsv for the reader. It holds film titles: scratch only, never print or commit it
  apply   puts <folder>/<list>.json ({"breaks": [{"after": 23, "length": "3 days"}]}) in, replacing the list's breaks

Usage: TVDB_CACHE=... python3 -I tools/lists/story_breaks.py due|export|apply [--folder F] [--only a,b]
       [--entries entries.json] [--snapshot mcu.snapshot.json]
  --entries   the guide playlists, as for breaks.py; without it only the built-in lists
  --snapshot  the data branch's mcu.snapshot.json, for the films' titles
"""
import argparse
import collections
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import breaks  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
READ = os.path.join(HERE, "story_breaks.json")  # {list: how many entries it had when it was read}
NEW_ENTRIES = 20  # that many new ones are worth reading again; fewer get a break by rule meanwhile
LENGTH = re.compile(r"^[1-9]\d* (day|week|month)s?$")


def read_lines(path):
    return open(path, encoding="utf-8").read().rstrip("\n").split("\n")


def write_lines(path, lines):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")


def code(e):
    return f"S{e['season']:02}E{e['episode']:02}"


class BuiltIn:
    """A list in Lists/*.txt: a break is a line of its own after a title's."""
    def __init__(self, key, slugs):
        self.path = os.path.join(breaks.LISTS, key + ".txt")
        self.lines = read_lines(self.path)
        self.entries = breaks.list_entries(self.lines, slugs)

    def rows(self):
        for i, e in enumerate(self.entries):
            line = self.lines[e["line"]].strip()
            title = f"{e['show']} {code(e)}" if e["show"] else "FILM " + line.split(":", 1)[1].split("|")[0].strip()
            last = i + 1 == len(self.entries) or self.entries[i + 1]["line"] != e["line"]
            after = self.lines[e["line"] + 1:e["line"] + 2]
            now = after[0].split(":", 1)[1].strip() if last and after and after[0].startswith("break:") else ""
            yield title, "" if e.get("rough") else e["aired"] or "", "", now, last or "|" not in line

    def apply(self, chosen):
        by_line = collections.defaultdict(list)
        for i, e in enumerate(self.entries, 1):
            by_line[e["line"]].append((i, e))
        out = []
        for at, line in enumerate(self.lines):
            if line.startswith("break:"):
                continue
            run = by_line.get(at, [])
            inside = [i for i, _ in run[:-1] if i in chosen]
            if not inside:
                out.append(line)
            else:  # a break inside a range: the range becomes two
                assert "|" not in line, "a line with other numbering can't be split"
                start = 0
                for n, (i, _) in enumerate(run):
                    if i in chosen or n == len(run) - 1:
                        a, b = run[start][1], run[n][1]
                        out.append(code(a) if a is b else f"{code(a)}-E{b['episode']:02}")
                        start = n + 1
                        if i in chosen and n < len(run) - 1:
                            out.append(f"break: {chosen[i]}")
            if run and run[-1][0] in chosen:
                out.append(f"break: {chosen[run[-1][0]]}")
        write_lines(self.path, out)


class Guide:
    """A playlist from a guide site: its breaks are in Breaks/*.txt, by name."""
    def __init__(self, key, entries, films):
        self.path = os.path.join(breaks.BREAKS, key + ".txt")
        self.lines, self.entries, self.films = read_lines(self.path), entries, films

    def rows(self):
        now = {m[1].lower(): m[2] for l in self.lines if (m := re.match(r"after\s+(.+):\s*(.+)$", l))}
        for e in self.entries:
            title = f"{e['show']} {code(e)}" if e["show"] else "FILM " + " / ".join(self.films.get(e["aired"], ["?"]))
            yield title, e["aired"] or "", "short" if e["isShort"] else "", now.get((e["name"] or "").lower(), ""), bool(e["name"])

    def apply(self, chosen):
        names = [(e["name"] or "").lower() for e in self.entries]
        assert all(names.count(names[i - 1]) == 1 for i in chosen), "a break's title has to be in the list once"
        write_lines(self.path, [l for l in self.lines if not l.startswith("after ")]
                    + [f"after {self.entries[i - 1]['name']}: {chosen[i]}" for i in sorted(chosen)])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("what", choices=["due", "export", "apply"])
    ap.add_argument("--folder")
    ap.add_argument("--only")
    ap.add_argument("--entries")
    ap.add_argument("--snapshot")
    args = ap.parse_args()
    shows = json.load(open(os.path.join(HERE, "shows.json"), encoding="utf-8"))
    slugs = {**shows["finished"], **shows["slugs"]}
    read = json.load(open(READ, encoding="utf-8")) if os.path.exists(READ) else {}
    only = set(args.only.split(",")) if args.only else None
    films = collections.defaultdict(list)
    if args.snapshot:
        for x in json.load(open(args.snapshot, encoding="utf-8"))["Items"]:
            if not x.get("show") and x.get("title"):
                films[(x["release_date"] or "")[:10]].append(x["title"])
    lists = {k: Guide(k, v, films) for k, v in (json.load(open(args.entries, encoding="utf-8")) if args.entries else {}).items()
             if not only or k in only}
    for name in sorted(os.listdir(breaks.LISTS)):
        if name.endswith(".txt") and (not only or name[:-4] in only):
            lists[name[:-4]] = BuiltIn(name[:-4], slugs)
    if only and (missing := only - set(lists)):
        sys.exit(f"No such list: {', '.join(sorted(missing))}")
    for key, l in lists.items():
        n = len(l.entries)
        if args.what == "due":
            if key not in read:
                print(f"{key}: never read ({n} titles)")
            elif n - read[key] >= NEW_ENTRIES:
                print(f"{key}: {n - read[key]} new titles")
        elif args.what == "export":
            with open(os.path.join(args.folder, key + ".tsv"), "w", encoding="utf-8") as f:
                f.write("position\ttitle\taired\tshort\tcurrent_break_after\tno_break_here\n")
                for i, (title, aired, short, now, allowed) in enumerate(l.rows(), 1):
                    f.write(f"{i}\t{title}\t{aired}\t{short}\t{now}\t{'' if allowed else 'x'}\n")
            print(f"{key}: {n} titles")
        else:
            path = os.path.join(args.folder, key + ".json")
            chosen = {b["after"]: b["length"] for b in json.load(open(path, encoding="utf-8"))["breaks"]}
            assert all(1 <= i < n and LENGTH.match(b) for i, b in chosen.items()), f"{key}: a break that can't be"
            l.apply(chosen)
            read[key] = n
            print(f"{key}: {len(chosen)} breaks")
    if args.what == "apply":
        with open(READ, "w", encoding="utf-8", newline="\n") as f:
            f.write(json.dumps(read, indent=2, sort_keys=True) + "\n")


if __name__ == "__main__":
    main()
