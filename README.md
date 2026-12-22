# Guide data backup

Maintained automatically by the "Update guide data" and "Update lists" workflows on
`main`. The Watch Order Playlists plugin falls back to the guide files if a guide site is
unavailable, and picks up updated built-in lists from `lists/` (servers with a Backup
data URL only), with their database ids and covers. `franchises.json` is the catalogue
of franchises on TheTVDB, kept by the "Find franchises" workflow.

Data comes from, and all credit goes to:
- https://arrowverse.info/
- https://aaronperris.com/mcu/ (by Aaron Perris)
- https://thetvdb.com/ (franchises, episode numbering and ids)

The files keep only what the plugin needs for ordering: show names, season and episode
numbers, dates, order positions, and movie titles. They contain no episode titles or
synopses.
