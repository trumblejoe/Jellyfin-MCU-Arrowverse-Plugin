# jellyfin-watch-order

Personal project: Jellyfin 12.4 plugin (.NET 10) that syncs playlists from arrowverse.info
and aaronperris.com/mcu (`mcu.json`). See README.md for layout.

## Hard rule: no spoilers
- Never print, log, commit, or quote episode titles, movie titles from the MCU feed, or
  synopses, including in chat output while debugging. Inspect source data by structure
  (field names, counts, show names, SxxEyy codes) only.
- Episodes are matched by show + season + episode number. Don't add title-based matching. (Shows and
  movies match by database id first, then name + year.)
- The Raven Metadata DB is the source of truth for numbering (a two-part episode is two episodes). Lists use its
  aired order; where TheTVDB differs, add its codes after `| tvdb:` (`S01E01-E15 | tvdb: S01E01-E13`). The weekly
  update compares the lists with Raven (`tools/lists/raven.py`) and reports differences: fix whichever is wrong,
  in Raven's own repo if it's Raven.
- Unreleased MCU items (future `release_date`) must stay excluded.
- Built-in lists (`src/.../Lists/*.txt`) hold show names, SxxEyy codes and movie title+year
  only: never episode titles or the curator's notes. To build one from a titled list, map
  titles to codes privately (scratch files, print codes/counts only) against the numbering
  the user's library uses (TheTVDB aired order for Batman), and verify counts per season.
- Don't commit downloaded copies of the guide pages/JSON as fixtures. The only copy of guide
  data in git is the stripped backup on the `data` branch, written by `update-data.yml`.
  It may hold movie titles (needed for matching) but never episode titles or synopses.

## Breaks
`break: 1 week` lines (built-in lists) and `Breaks/*.txt` (MCU/Arrowverse, movies by hash) are proposed by
`tools/lists/breaks.py`, which only adds after titles newer than the file's `breaks:` date; edit or delete lines freely
and leave that date. Raven reads them, Recommended and (admins only) the missing count from `GET /WatchOrder/Guides` (keep its shape in step
with Raven's `PlaylistGuide`). A new list needs a `breaks.py --lists` run (cache pages with `TVDB_CACHE`).
Every list has a `# id: <uuid>` line, which Raven keeps its followers and playlists by: give a new list a fresh one, never change or
copy one. A list (and its file) can be renamed; the id stays. It is a comment because released versions refuse lines they don't know.
Better breaks are chosen by reading the stories (`tools/lists/story_breaks.py`, brief and steps in `tools/lists/story-breaks.md`):
`story_breaks.json` records how many titles of each list have been read, `story_breaks.py due` names new and grown lists, and a
monthly scheduled task reads those and pushes. Only helper agents read summaries; they report positions, never story.
Own lists (`Sources/OwnLists.cs`) are the same format, in the server's data folder.

## Names
Raven (the app, its Companion and its metadata database) was called Nitrate until December 2026. The lists' `nitrate:` ids and
`ids.json`'s `nitrate` stay: installed plugins download these files and know them only by that. This plugin's own code still
has the first name, in `NitrateDb` and `NitrateGroup` too, which Raven's plugins changed to `RavenDb` and `RavenGroup`:
the Companion keeps the watch orders itself now, from these same lists.

## Build
`dotnet` is installed per-user at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe` (not on PATH).
`& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" test -c Release` (tests), then `build src/Jellyfin.Plugin.WatchOrder -c Release`.
Tests use made-up sample data only, never real guide content.
List upkeep: `.github/workflows/update-lists.yml` (weekly) runs `tools/lists/update_lists.py`, which ADDS
(never just reports) wherever a safe rule exists: `auto` lists append new episodes; `ongoing` lists insert
them after the show's last episode; due `upcoming: movie: ... | after: X` lines become movie entries;
new 40+-minute specials for shows whose specials a list uses. Then it tests, commits to main, and publishes
the lists to the data branch (lists/*.txt + index.json); servers with a Backup data URL download them daily,
so list changes need NO release or restart (pushing hand edits to Lists/ also republishes them).
Only things with no rule (plain `upcoming:` reminders such as brand-new series) go to the `list-updates`
issue. When asked to handle that issue: if a new series now has a TVDB page, pre-register it (add just its
`@ Show (year)` line where it belongs + its slug in tools/lists/shows.json; episodes then flow in on their
own); add new movies as `upcoming: movie:` lines with placement; remove or re-date the reminder; run tests, commit. The user won't edit lists by hand.
Franchises: `tools/lists/franchises.json` maps TheTVDB franchise slugs to our lists (`ignore` = left out on
purpose); `update_lists.py` checks them weekly for new titles. `.github/workflows/franchises.yml` ("Find
franchises") keeps the catalogue on the data branch and can search for or add one (`tools/lists/franchises.py`).
An issue line "... needs a place in this order" means: add the title to that hand-ordered list where it
belongs, then run `ids.py`; or add its slug to `ignore`.
After adding a list or movie by hand run `python3 -I tools/lists/ids.py` (database ids; `Lists/ids.json` keys MCU
films by hash, never titles; Raven ids, provider `RavenDb`, come from the latest release of
`trumblejoe/raven-metadata-db`) and `python3 tools/lists/covers.py` (needs Pillow; makes missing covers).
Don't scrape TMDB: its robots.txt disallows it.
Tests for `auto`/`ongoing` lists use "at least" counts (those lists grow on their own).
CI: `.github/workflows/build.yml` builds and tests on push. Pushing a `v*` tag publishes a GitHub Release zip.
A push to main does too when `build.yaml`'s version has no release yet, so raise it (with a changelog entry) only
when plugin code changed and it should go out; list changes need no release.

## Repo
Public personal repo `trumblejoe/Jellyfin-MCU-Arrowverse-Plugin`. Repo-local git identity is trumblejoe.

Jellyfin APIs change between majors. Check the source at the matching tag
(e.g. github.com/jellyfin/jellyfin/tree/v12.4) rather than relying on memory.
