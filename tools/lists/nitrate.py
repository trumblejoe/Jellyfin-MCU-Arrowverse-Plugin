"""Look up ids in our own Nitrate Metadata DB (github.com/trumblejoe/nitrate-metadata-db, CC BY-SA 4.0).
Its Jellyfin plugin identifies library items with a 'NitrateDb' id (tv-xxxxxxxx, mv-xxxxxxxx).
Reads the database published with its latest release. Only ids leave this module, never titles."""
import gzip
import hashlib
import json
import os
import shutil
import sqlite3
import tempfile
import urllib.request

RELEASE = "https://github.com/trumblejoe/nitrate-metadata-db/releases/latest/download/"
SOURCES = ("tmdb", "imdb", "tvdb")


class Database:
    """Raises OSError if the database can't be downloaded or read."""

    def __init__(self):
        with urllib.request.urlopen(RELEASE + "nitrate-metadata.json", timeout=60) as r:
            manifest = json.load(r)
        self._folder = tempfile.TemporaryDirectory()
        packed = os.path.join(self._folder.name, "db.gz")
        with urllib.request.urlopen(RELEASE + manifest["file"], timeout=120) as r, open(packed, "wb") as f:
            shutil.copyfileobj(r, f, 1 << 20)
        with open(packed, "rb") as f:
            if hashlib.file_digest(f, "sha256").hexdigest() != manifest["sha256"]:
                raise OSError("the Nitrate database download is damaged")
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
            db.close()
        except (sqlite3.Error, ValueError) as e:
            raise OSError(f"the Nitrate database can't be read: {e}") from e
        finally:
            self._folder.cleanup()

    def add(self, kind, ids, title=None, year=None):
        """ids plus the Nitrate id ('nitrate') of the same series ('tv-') or movie ('mv-'). It's found by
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
