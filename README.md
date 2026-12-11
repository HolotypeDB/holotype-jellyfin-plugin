# Holotype for Jellyfin

<p align="center"><img src="images/holotype.jpg" alt="Holotype" width="560"></p>

Identify media files in Jellyfin by **what they are**, not by what they are called.

The plugin computes a fingerprint of each video file from its size and its first and
last 64 KiB, and asks the [Holotype](https://holotype.info) database what the file
is, so `clip_a.mkv` in `Untitled Folder` still becomes *Breaking Bad S02E01*. A file
of over 50 MiB that this does not find is asked about once more by a second
fingerprint, the SHA-1 of its first MiB. It asks the public database at
https://api.holotype.info unless it is given a server of its own.

Targets Jellyfin **12.4** (.NET 10).

## Install

**From the plugin repository.** In Jellyfin, open *Dashboard → Plugins → Repositories*
and add

```
https://raw.githubusercontent.com/HolotypeDB/holotype-jellyfin-plugin/main/manifest.json
```

then install *Holotype* from the catalog (category *Metadata*) and restart Jellyfin.

**By hand.**

```sh
dotnet build Jellyfin.Plugin.Holotype -c Release
```

Copy `Jellyfin.Plugin.Holotype/bin/Release/net10.0/Jellyfin.Plugin.Holotype.dll`
into a new folder `<jellyfin data dir>/plugins/Holotype/` and restart Jellyfin.

Either way, the plugin asks the public database at https://api.holotype.info. To ask a
Holotype server of your own, set its URL under *Dashboard → Plugins → Holotype*.

**From Hash Matcher.** Up to version 1.2 the plugin was called Hash Matcher; 1.3 is
the same plugin (the same id), so Jellyfin offers it as an update once this
repository is in its list. Its settings are kept, and its lookup logs move to
`holotype/` in Jellyfin's data folder. Jellyfin knows metadata readers by name,
though: check under each library's *Metadata readers* that *Holotype* is enabled and
where *Hash Matcher* was in the order. The scheduled task starts again from its
default, daily, if its schedule had been changed.

## How it works

- It registers a **metadata reader** named *Holotype* for movies, series and
  episodes. Readers run before the internet metadata providers, and the IMDb id a
  reader returns is what those providers then look up, in place of a search by name.
- **Movie:** fingerprint of the file → IMDb id.
- **Series:** fingerprints of the first few episode files in the folder → IMDb id of
  the series.
- Movies and series are identified this way only when Jellyfin has not identified
  them: when they have no IMDb, TMDb or TVDB id. One that has is never changed by the
  plugin on its own; it is compared with what Holotype has, and listed for you to
  decide on when they differ (see [Identified differently](#identified-differently)).
- **Episode:** fingerprint of the file → season and episode number. When the file
  name did not already carry those numbers, the plugin refreshes the episode once
  more as soon as the first refresh has been saved, because Jellyfin builds its
  provider query before readers run.
- A daily scheduled task, *Match unidentified items by hash, compare the identified
  ones*, identifies movies and series without an IMDb, TMDb or TVDB id and episodes
  without a number, and compares the identified movies and series with Holotype. This
  covers files the database learned about after they were scanned, and libraries that
  existed before the plugin was installed.

Notes:

- Keep an internet metadata provider (TMDb is built in) enabled: the plugin supplies
  only the identity (the IMDb id, and an episode's numbers), the provider supplies
  titles, years, artwork and descriptions.
- Jellyfin uses only the first metadata reader that returns something. The plugin
  sorts after NFO, so an existing `.nfo` file takes precedence; change the order under
  the library's *Metadata readers* if you prefer otherwise.
- Items locked in Jellyfin (*Lock this item to prevent future changes* in the metadata
  editor), and the episodes of a locked season or series, are left alone: their files
  are not looked up, and they are not compared, listed or changed, not even when you
  ask. Jellyfin runs metadata readers for locked items too, so the plugin checks.
- If the server is unreachable, lookups are simply skipped; scans are not blocked.
- Only the fingerprint is sent to the server, never the file's name, path or
  contents.

## Identified differently

Jellyfin may have identified a movie or series otherwise than Holotype has its files:
by a search for the folder's name, say, which found another show with a similar title.
The plugin does not overwrite that on its own. It lists the item at the top of its
page (*Dashboard → Plugins → Holotype*, also in the dashboard's menu) for you to decide.

- **What counts.** The item's IMDb id is not the one Holotype has, or its TMDb id is not
  the entry TMDb has for Holotype's IMDb id. Jellyfin's TMDb provider looks an item up
  by its TMDb id first, so a TMDb id from a title search wins over the right IMDb id. An
  id missing on either side counts for nothing, and TVDB ids are not compared.
- **Asking TMDb.** Which entry has an IMDb id is asked of TMDb through Jellyfin's own
  TMDb provider, the way *Identify* searches by IMDb id: no title search, so no guess.
  Answers are kept for a month (that TMDb has none, for a day) in `holotype/tmdb.json`
  in Jellyfin's data folder.
- **When.** The daily task compares each identified movie and series, and the metadata
  readers compare an item when they run for it. An item is compared again when its ids
  change, or after a month. *Compare the movies and series Jellyfin identified* in the
  plugin's settings turns this off. Locked items are never compared, and one locked
  after it was listed drops off the list.
- **Once.** Each difference is listed once, with both sides' ids, names and years and
  the file that matched. The daily task adds an entry to Jellyfin's activity
  (*Dashboard → Activity*) for those found since its last run, by it or by the metadata
  readers: *Holotype: 2 movies or series are identified differently from Holotype*.
- **Use Holotype's** identifies the item as *Identify* does with TMDb's entry for
  Holotype's IMDb id: it gets those ids in place of all it had, and is refreshed with
  its metadata and images replaced and nothing of the old identity kept. For a series
  this carries on to every season and episode, which are looked up again as episodes
  of that series. When TMDb has no entry for the IMDb id, the item gets the IMDb id
  alone, and the providers search by Holotype's title and year. *Use Holotype's for
  all to decide on* does this for every item still to decide on.
- **Keep Jellyfin's** leaves the item as it is. It is not raised again unless either
  side changes: you identify it otherwise, or Holotype's answer changes. *Decide again*
  puts it back on the list.

The list is kept in `holotype/differences.json` in Jellyfin's data folder, and served
to administrators at `GET /Holotype/Differences`; the buttons post to
`/Holotype/Differences/{itemId}/Apply`, `/Keep` and `/Reopen`.

## Dry run, and how every file would be identified

To see what the plugin would do before it touches the library:

- **Dry run** (*Dry run: change nothing in the library* in the plugin's settings).
  Files are still fingerprinted and looked up during scans and by the daily task, and
  every answer is recorded in Jellyfin's log and the lookup log, marked as a dry run,
  but nothing reaches the library: the metadata readers return nothing, no episode is
  refreshed a second time, and the daily task applies no match. Movies and series
  identified differently are still listed, and the buttons there still work: a click
  is a decision of your own.
- **Identify every file, changing nothing.** A scheduled task (under *Dashboard →
  Scheduled tasks → Library*, or the *Identify every file now* button on the plugin's
  settings page) looks every movie and episode file of the library up, with dry run on
  or off, and changes nothing. It runs only when started. The settings page then lists
  each file with what the library has for it, what Holotype says, and the result:
  `same`, `new` or `different` for a match (as `verdict` below), otherwise why there
  is none. The list can be filtered by result and downloaded as CSV, every field
  included; Jellyfin's log gets a summary line:

  ```
  Holotype identified the library's files, changing nothing: 1200 of 1200 files looked up: 950 known (870 as the library has them, 60 new to it, 20 different from it), 230 unknown, 20 not asked. The list is under Dashboard → Plugins → Holotype
  ```

  The latest list is kept in `holotype/report.json` in Jellyfin's data folder, next
  to the lookup logs, and served to administrators at `GET /Holotype/Report`. Its
  `entries` are lookup log entries, one per file, with `purpose` `report`. A lookup
  log entry is written for each file as well.

## The fingerprint

The fingerprint is the **OpenSubtitles hash**, the one players and subtitle tools
compute to find subtitles for a file:

```
version 2 ("oshash") = hex16( fileSize + Σ first 64 KiB + Σ last 64 KiB )
```

Σ adds the bytes up as 8,192 little-endian 64-bit words; everything wraps around at
64 bits and is written as 16 lower-case hex digits. Files shorter than 128 KiB have
no fingerprint. The implementation is checked against the file and the hash
OpenSubtitles publishes for implementers (`breakdance.avi` → `8e245d9679d31e12`).
Reading 128 KiB per file matters for libraries on slow or remote storage.

Some of the database's entries have a second fingerprint instead, made elsewhere for
files of over 50 MiB:

```
version 3 ("sha1-head") = hex40( SHA-1 of the first 1 MiB )
```

with nothing else in it, not even the size: two files that begin alike share it,
which version 2 tells apart. So the plugin computes it, reading 1 MiB more, only for
a file of over 50 MiB that version 2 does not find (`head -c 1048576 file | sha1sum`
gives the same).

Every stored fingerprint carries the version of the algorithm that produced it. The
plugin tries version 2 and then version 3, and stops at the first that finds the
file; it asks the server which versions have entries and does not read a file for a
version that has none. An algorithm is never edited in place: a new scheme is a new
version, in the plugin and on the server alike. Version 1 (SHA-256 over the size and
the first 5 MiB) was replaced before anything depended on it, and the plugin no
longer computes it since 1.1.

## The API it uses

```
GET  /v1/lookup/{hash}?v={version}  200 match | 404
GET  /v1/info                       algorithms, current version, versions that have entries
```

Below the server URL: `https://api.holotype.info/v1/lookup/…` for the public database.

```json
{
  "hash": "21daa19ab5bf…", "hashVersion": 2,
  "kind": "episode",
  "imdbId": "tt0903747", "title": "Breaking Bad", "year": 2008,
  "season": 2, "episode": 1, "episodeEnd": null,
  "extra": {}
}
```

`kind` is `movie` or `episode`. For an episode, `imdbId` and `title` are the
**series'**. `title` is empty when the server knows only the IMDb id. The plugin puts
only the IMDb id, and an episode's numbers, on the item; `title` and `year` appear in
its logs alone.

## Lookup log

Every file the plugin fingerprints is recorded, so that how much it matches, and how
its matches compare with what the library had, can be assessed:

- a line in Jellyfin's log (*Dashboard → Logs*), at warning level when the file could
  not be read or the server not asked:

  ```
  Hash lookup matched: /media/movies/clip_a.mkv (hash 6f77206f6cd3f1da v2, for the movie reader) | server: movie tt0111161 "The Shawshank Redemption" (1994) | library: movie "clip_a", no IMDb id | the match is new to the library
  ```

- a line of JSON in `holotype/lookups-YYYY-MM.jsonl` in Jellyfin's data folder
  (`/config/data` in the official Docker image), one file per month. Jellyfin's log
  cleanup does not touch it, and nothing deletes it. *Keep a lookup log* in the
  plugin's settings turns it off. It stays on the machine.

```json
{"time":"2026-12-06T10:46:47Z","path":"/media/movies/clip_a.mkv","size":204800,"purpose":"movie",
 "outcome":"matched","hash":"6f77206f6cd3f1da","hashVersion":2,"cached":false,
 "match":{"kind":"movie","imdbId":"tt0111161","title":"The Shawshank Redemption","year":1994,…},
 "library":{"itemId":"324d441d-…","type":"movie","name":"clip_a"},
 "verdict":"new"}
```

| Field | |
| --- | --- |
| `purpose` | Who asked: the `movie`, `episode` or `series` metadata reader, the scheduled `task` that identifies unidentified items, its `check` of an identified movie or series against Holotype, or the `report` task that identifies every file |
| `outcome` | `matched`; `notFound` (fingerprinted, unknown to the server); `tooSmall` (under 128 KiB, no fingerprint); `unreadable`; `failed` (fingerprinted, the server could not be asked), with `error` |
| `cached` | The server's answer was one the plugin kept from a lookup minutes before |
| `dryRun` | `true` when the answer changed nothing in the library: made in a dry run, or by the task that identifies every file. Absent otherwise |
| `match` | What the server says the file is, as `GET /v1/lookup` answers |
| `library` | What Jellyfin's library had for the file at that moment: its title, year, provider ids (`imdbId` and all others), and for an episode its series' name and IMDb id and its numbers. Absent when the library has no item for the file yet |
| `verdict` | For a match: `same` (the library had that identity), `new` (it had none, or not all of it, and nothing contrary), `different` (it had another one). A movie is compared by its IMDb id, an episode by its series' IMDb id and its season and episode numbers |

One scan can record a file several times: a series folder is tried through its
episode files and the episodes are then read themselves, and an episode whose numbers
came from the match is refreshed once more. The library changes along the way, so the
**first** entry of a file in a scan says what the library had before the plugin, and
the last what it has after. For example, with [jq](https://jqlang.org/):

```sh
cd /config/data/holotype
# How lookups ended, each file counted once (its latest entry)
cat lookups-*.jsonl | jq -s 'group_by(.path) | map(last) | group_by(.outcome) | map({outcome: .[0].outcome, files: length})'
# Of the matched files, how the match compares with what the library had before (the first entry)
cat lookups-*.jsonl | jq -s 'map(select(.outcome == "matched")) | group_by(.path) | map(first) | group_by(.verdict) | map({verdict: .[0].verdict, files: length})'
# The matches that contradict the library, to look at
cat lookups-*.jsonl | jq -c 'select(.verdict == "different") | {path, server: .match.imdbId, title: .match.title, library: (.library.imdbId // .library.seriesImdbId), name: .library.name}'
```

## Development

```sh
dotnet test
```

**Publishing a new version.** Raise the version in `build.yaml` and in the `.csproj`,
describe it under `changelog`, then run

```sh
python3 package.py            # or: --base-url https://example.org/jellyfin
```

It builds the plugin, writes `dist/holotype_<version>.zip` and adds the version, with
the zip's checksum, to `manifest.json`. Commit both: Jellyfin reads them from the
`main` branch. The build names the same folder wherever the repository is checked
out, so the same source gives the same zip.

The picture Jellyfin shows for the plugin is `images/holotype.jpg`, rendered from
`images/holotype.svg` (the label alone is `images/holotype-mark.svg`); its wordmark is
set in Source Serif 4, converted to outlines. Jellyfin downloads the picture once and
keeps it under its file name, so a new picture needs a new file name, changed in
`package.py` as well.

The repository uses SHA-256 commit ids, which the .NET SDK's SourceLink cannot read
yet, so `Directory.Build.props` turns SourceLink off for every project.
