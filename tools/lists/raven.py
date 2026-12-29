"""Look up ids in our own Raven Metadata DB (github.com/trumblejoe/raven-metadata-db, CC BY-SA 4.0).
Its Jellyfin plugin identifies library items with a 'RavenDb' id (tv-xxxxxxxx, mv-xxxxxxxx). The lists and
ids.json call it 'nitrate', the database's name until December 2026: installed plugins read them by that.
Reads the database published with its latest release. Only ids leave this module, never titles."""
import gzip
import hashlib
import json
import os
import re
import shutil
import sqlite3
import tempfile
import urllib.request
from datetime import timedelta

RELEASE = "https://github.com/trumblejoe/raven-metadata-db/releases/latest/download/"
SOURCES = ("tmdb", "imdb", "tvdb")
GRACE_DAYS = 14   # Raven refreshes running shows weekly, so a new episode can take a while to get there


class Database:
    """Raises OSError if the database can't be downloaded or read."""

    def __init__(self):
        with urllib.request.urlopen(RELEASE + "raven-metadata.json", timeout=60) as r:
            manifest = json.load(r)
        self._folder = tempfile.TemporaryDirectory()
        packed = os.path.join(self._folder.name, "db.gz")
        with urllib.request.urlopen(RELEASE + manifest["file"], timeout=120) as r, open(packed, "wb") as f:
            shutil.copyfileobj(r, f, 1 << 20)
        with open(packed, "rb") as f:
            if hashlib.file_digest(f, "sha256").hexdigest() != manifest["sha256"]:
                raise OSError("the Raven database download is damaged")
        path = os.path.join(self._folder.name, "db.sqlite")
        with gzip.open(packed) as src, open(path, "wb") as f:
            shutil.copyfileobj(src, f, 1 << 20)
        os.remove(packed)
        try:
            db = sqlite3.connect(path)
            self._by_id, self._ids, self._by_title = {}, {}, {}
            for entry, source, value in db.execute("SELECT entity_id, source, value FROM external_ids"):
                if source in SOURCES and entry[:3] in ("tv-", "mv-"):
                    self._by_id[entry[:3], source, value.lower()] = entry
                    self._ids.setdefault(entry, {})[source] = value if source == "imdb" else int(value)
            years = dict(db.execute("SELECT id, year FROM movies UNION ALL SELECT id, year FROM series"))
            for entry, title in db.execute("SELECT entity_id, value FROM texts WHERE field = 'title'"):
                if entry in years:
                    self._by_title.setdefault((entry[:3], title.lower(), years[entry]), set()).add(entry)
            self._aired = {}
            for entry, season, number, aired in db.execute(
                    "SELECT n.series_id, n.season, n.number, e.aired FROM episode_numbers n JOIN episodes e ON e.id = n.episode_id WHERE n.ordering = 'aired'"):
                self._aired.setdefault(entry, {})[season, number] = aired
            db.close()
        except (sqlite3.Error, ValueError) as e:
            raise OSError(f"the Raven database can't be read: {e}") from e
        finally:
            self._folder.cleanup()

    def add(self, kind, ids, title=None, year=None):
        """ids plus the Raven id ('nitrate') of the same series ('tv-') or movie ('mv-'). It's found by
        the ids, which must all agree; only without any, by exact title and year, which then also
        gives the other ids. Unchanged if there's no such entry."""
        ids = dict(ids or {})
        if "nitrate" in ids:
            return ids
        if ids:
            found = {self._by_id.get((kind, s, str(ids[s]).lower())) for s in SOURCES if s in ids} - {None}
        else:
            found = self._by_title.get((kind, title.lower(), year), set()) if title and year else set()
        if len(found) != 1:
            return ids
        entry = found.pop()
        return {**(ids or self._ids.get(entry, {})), "nitrate": entry}

    def aired(self, entry):
        """{(season, number): air date or None} in a series' aired order."""
        return self._aired.get(entry, {})


def check(lists, today, partial=None, air_dates=None):
    """Notes on shows whose episode codes in the lists aren't the Raven database's, whose numbering
    the lists follow: codes it doesn't have, and aired episodes of a listed season the list lacks.
    'partial' ({playlist: [shows]}) names shows a list has only some episodes of.
    'air_dates' (show -> {(season, number): date}) lets episodes of the last GRACE_DAYS wait for Raven."""
    try:
        db = Database()
    except OSError as e:
        print(f"Couldn't read the Raven database ({e}); numbering not checked this week.")
        return []
    ids = json.load(open(os.path.join(lists, "ids.json"), encoding="utf-8"))["shows"]
    notes = {}
    for name in sorted(os.listdir(lists)):
        if not name.endswith(".txt"):
            continue
        playlist, show, codes = None, None, {}
        for line in open(os.path.join(lists, name), encoding="utf-8"):
            if line.startswith("playlist:"):
                playlist = line.split(":", 1)[1].strip()
            elif line.startswith("@"):
                show = line[1:].strip()
            elif show and (m := re.match(r"S(\d+)E(\d+)(?:-(?:S\d+)?E(\d+))?\s*(?:\||$)", line, re.I)):
                codes.setdefault(show, set()).update((int(m[1]), n) for n in range(int(m[2]), int(m[3] or m[2]) + 1))
        for show, listed in codes.items():
            keys = [show] if show in ids else [k for k in ids if k[:-7] == show]
            entry = ids[keys[0]].get("nitrate") if len(keys) == 1 else None
            theirs = db.aired(entry) if entry else None
            if not theirs:
                continue
            unknown = sorted(listed - theirs.keys())
            if unknown and air_dates:
                dates = air_dates(show)
                unknown = [c for c in unknown if c not in dates or dates[c] < today - timedelta(days=GRACE_DAYS)]
            seasons = {s for s, _ in listed if s > 0}
            lacking = sorted(c for c, aired in theirs.items() if c[0] in seasons and c not in listed and aired and aired <= today.isoformat())
            if show in (partial or {}).get(playlist, []):
                lacking = []
            for what, found in (("not in Raven", unknown), ("missing from the list", lacking)):
                if found:
                    text = ", ".join(f"S{s:02}E{n:02}" for s, n in found[:12]) + (f" and {len(found) - 12} more" if len(found) > 12 else "")
                    notes.setdefault(f"{show}: {text} {what}", []).append(playlist)
    return [f"{text} ({', '.join(where)})" for text, where in notes.items()]
