# Brief: place recommended breaks in watch orders, without spoiling anyone

For whoever (or whichever helper) reads the stories. The owner hasn't seen everything. NOTHING about any story may leave
you: your final message, file names, comments and command output you print on purpose must hold no film titles, episode
titles, synopses, plot, or reasons for a single break. Think and read as you need; report only what "Report" asks for.
Don't change any repository.

## Input
One tab-separated file per list (`story_breaks.py export`): position, title (show SxxEyy, or FILM name; two names with "/"
means one of them), air date, `short` (a few minutes long), the current break after it (mostly placed by rule from dates
and season ends; a hint, no more), and `x` where no break can go.

## Task
Choose the positions after which to recommend a pause before going on, from the summaries of the episodes and films: your
own knowledge, checked against Wikipedia season articles, TheTVDB or fandom wikis. Look up at least each chosen break's
title and what follows it, and where crossovers and multi-parters start and end. Where shows run side by side, look at ALL
shows running at that point. One look at a season's article serves every list that season is in.

Rules, most important first:
1. Never inside a two-parter, a multi-part story, a crossover event (whatever show it moves to), or a film directly
   continuing into the next title. Never straight after a cliffhanger that the next few entries pick up. A season
   that ends on a cliffhanger can still have a break after it when the next one starts later in the story.
2. Prefer the point where most of the running shows' stories have settled: ends of seasons, of chapters inside a season,
   mid-season finales that close something, right after a crossover ends. If one show's season ends while another is in the
   last stretch of its own arc, wait for that one too when it's near.
3. The story decides, in this order (the owner's rule; they don't want too many breaks):
   - it calls for a pause (a chapter, an event or a crossover is done, an era changes): a break, as long as that deserves;
   - it carries on: no break, not even at a season's end. That includes a next season that picks up right where this one
     stopped, and a season that ends while another running show is in the middle of something;
   - it doesn't say either way, or no source settles it: at a season's end a short one ("3 days"), anywhere else none.
   So a break inside a season always has a reason in the story. Spacing isn't one, nor that a break was there already.
4. Spacing only helps choose between equally good points: about 20 to 40 is comfortable (an episode 1, a film 3, a short 0).
   A longer stretch is fine. Never two breaks within 6 titles: keep the better one. Films-only lists follow their own phases
   or eras, and one short continuing story may need no break at all.
5. Length: "3 days" after a chapter closes (most of them); "1 week" after a major one (the end of a big season, or an event
   the wider story has built to; not more than about a third); "1 month" only at a real change of era, or where a release
   order really waited well over a year and the story pauses there too. Few in any list.
6. No break after the last entry, nor within the last 8, unless the last ones are a separate, much later work.
7. The orders of one franchise agree: the same pause after the same title has the same length.
Keep a current break where rule 3 supports it.

## Check yourself
Go over every chosen break again against the summary of the title before it and the next two of each running show, and move
or drop any that breaks rule 1. Compute the stretches, and that no break has an `x`, with a script.

## Output
For each list `<folder>/<list>.json`, sorted, nothing else in it: {"breaks":[{"after":<position>,"length":"3 days"}...]}
(an empty list when it needs none).

## Report
Per list one line: how many breaks, longest stretch, how many breaks checked against a source, and the position NUMBERS
you're unsure of (no why). Nothing else.

## Running it
For whoever hands out the lists (the reader stops at "Report"). In a scratch folder `$S`, from the repository's root:

    mkdir -p $S/guides $S/pages $S/lists; export TVDB_CACHE=$S/pages
    git fetch -q --depth=1 origin data
    for f in mcu arrowverse; do git show FETCH_HEAD:$f.snapshot.json > $S/guides/$f.snapshot.json; done
    dotnet run -c Release --project tools/GuideDataUpdater -- --entries $S/guides > $S/entries.json
    G="--entries $S/entries.json --snapshot $S/guides/mcu.snapshot.json"
    python3 -I tools/lists/story_breaks.py due $G
    python3 -I tools/lists/story_breaks.py export $G --folder $S/lists --only <the lists that are due>
    # the reader writes $S/lists/<list>.json; then, once checked:
    python3 -I tools/lists/story_breaks.py apply $G --folder $S/lists --only <those lists>

Then `dotnet test -c Release`, commit the lists with `story_breaks.json` (what has been read), and push. A monthly
scheduled task on the owner's account does this for whatever is due, and the owner lets it push breaks by itself.
Never commit or print the exported files: they hold film titles.
