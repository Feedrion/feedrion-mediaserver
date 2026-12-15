# Feedrion for Jellyfin & Emby — notes for Claude

This repository WILL BE PUBLIC, history included. Write every file, commit
message and comment as if it already were.

## Never commit
- Secrets of any kind: tokens, keys, `.env` values, a real refresh token in a
  test fixture (fixtures use obviously fake strings).
- Infrastructure details of the Feedrion service: server names or paths,
  private hosts, VPN/mesh details, runner names, monitoring hosts, internal
  ports. The only Feedrion address in this repo is the public API
  (`https://api.feedrion.com/api`) and `https://feedrion.com`.
- Personal data, including the owner's e-mail address.
- Self-hosted runner labels hard-coded in a workflow. CI reads them from the
  `CI_RUNS_ON` repository variable, defaulting to GitHub-hosted; a public
  repository must run on GitHub-hosted runners (a PR from anyone would run on
  a self-hosted one). See `docs/PUBLISHING.md`.

## Audits and code reviews
Never commit, push, or open a pull request or issue containing a code audit or
review report (a `CODE_REVIEW.md`, an audit branch, a PR body or comment that
lists unfixed defects, reproduction tests for them) without the owner's
explicit authorization for that publication. The repository is public: an
audit published before its fixes lists the weaknesses for anyone. Keep such a
report outside the repository and hand it to the owner; ship the fixes, with
their tests, in ordinary commits.

## Layout
- `src/Feedrion.MediaServer.Core` — netstandard2.0, no server reference.
  `FeedrionClient` (API, token rotation), `LinkStore` (one JSON file per linked
  server user, atomic writes through `AtomicFile`), `SyncEngine` (the pass;
  `SyncEngine.Loop.cs`: the library-change buffer and the background loop
  both plugins run), `LibraryIndex` (every copy of an episode or film, for
  both adapters), `Scrobble`.
  Compiled INTO each plugin (`<Compile Include=…>`), never shipped as its own
  DLL: a plugin is one assembly.
- `src/Jellyfin.Plugin.Feedrion` — Jellyfin 12.x, net10.0.
- `src/Emby.Plugin.Feedrion` — Emby 4.9, netstandard2.0.
- `tests/Feedrion.MediaServer.Core.Tests` — xunit, a fake Feedrion API.

## Rules that must not drift
- **Premium as a whole.** A 402 or `premium: false` sends nothing and DROPS
  nothing: events stay queued until the account is Premium again.
- **Only ids leave the server** — TheTVDB, plus IMDb / TMDB for a film. No
  title, file name, path or server user name in any payload. An episode
  without a TheTVDB id, or a film with none of the three, is ignored.
- **Per-link options belong to the server admin** (`LinkState.AddNewShows`,
  off by default, sent as `add_new_shows` with every events batch;
  `LinkState.LibraryIds`, null = every library). A choice of libraries filters
  everything: history import, live events, inventory, and the reverse
  `MarkPlayed`. With a choice made, an episode whose library is unknown is
  left out. A change resets `ImportDone` and `LibraryFullAt`. Queued events
  keep their libraries on disk (`library_ids`, never sent: `FeedrionClient`
  writes the contract's fields only) and are checked against the choice
  again right before sending; one whose library is unknown waits.
- **Films follow the episodes' rules, on their own queue** (`SyncEngine.Movies.cs`,
  `IMovieAdapter` — a separate interface so an adapter without films still
  compiles). A film carries whichever of TheTVDB / IMDb / TMDB ids it has (at
  least one; `MovieIds.Key` files it under one, `AllKeys` answers echoes under
  any). `LinkState.AddNewMovies` (off by default, `add_new_movies` with every
  batch) mirrors `AddNewShows`; libraries, threshold, Premium, echo
  suppression and `NeverUnwatch` apply unchanged. A 404 on
  `/mediaserver/movies/*` (an API from before films) parks films for
  `MoviesRetryAfter` (24 h) and never touches the episodes' pass. The
  ignored-series list does not apply to films.
- **Ignored series are server-wide** (`PluginConfiguration.IgnoredTvdbSeriesIds`,
  read through `SyncEngine.IgnoredSeries`): filtered at every exit — live
  events, history import, flush of what was queued before, inventory and
  library changes, and the reverse `MarkPlayed`. A change resets every link's
  `LibraryFullAt`.
- **`LinkState.NeverUnwatch`** (ON by default, for new links; a link saved
  before keeps the value it stored): an unplayed mark is never
  queued, and one queued before the option is dropped at the next flush.
- **The activity log is LOCAL** (`ActivityLog`, `activity.json` beside the
  links, 50 entries): names come from the server (`EpisodeRef.SeriesName`,
  `[JsonIgnore]` fields on `WatchEvent` / `LibraryItem`) and are never sent.
  What was queued keeps its name in memory only (`SyncEngine._labels`); after a
  restart the last library listing names it, or nothing does.
- **The page has five tabs: Options ▸ Users ▸ Ignored series ▸ Activity ▸
  Server**, in both plugins. The Jellyfin page and the Emby script share their
  logic line for line; change both.
- **The threshold belongs to the reader**, read from
  `GET /integrations/v1/mediaserver/config`; the server's own "played to
  completion" always counts — and so does its own **"played" at the end of a
  playback** (`UserDataSaved` with `PlaybackFinished` and `Played`,
  `SyncEngine.RecordPlayedByServer`): a stop event can carry no position, or
  one the server already reset to 0, and the watch was then never sent.
- **Echo suppression**: a watch pulled from Feedrion and marked played here
  must not be sent back (5-minute window, set BEFORE touching the server).
- **The last event about an episode wins** in the queue; the queue is bounded
  (`EnqueueAll`, linear: a history import is one call). A film that gains an
  id is the same film (`MovieIds.SameFilm`). The library deltas are bounded
  too, departures included: past the bound, a full inventory instead.
- **A link removed is removed**: `LinkStore.Save` refuses an instance it no
  longer holds (`Detached`), so a pass or a pairing attempt running during
  an unlink never writes it back, tokens included.
- **Nothing leaves a queue without its acknowledgement**: an events answer
  must count every event (`accepted` + `ignored` = batch size), else the batch
  stays and the pass reports `events_not_acknowledged`. A full inventory
  acknowledges only the deltas queued before its listing; a watch page with
  a `MarkPlayed` failure keeps its cursor (`mark_played_failed`).
- **A 401 after one refresh means revoked**: forget the tokens, keep the link
  row so the admin page can say so.
- **https only** for the API address; plain http is refused.
- **Emby runs on .NET 8**: the Emby plugin compiles against System.Text.Json
  8.x and never higher (a 10.x build asked Emby 4.11 for an assembly it does
  not have, and the plugin never started). `scripts/package.py` refuses it;
  dependabot ignores its majors.
- The API contract lives in the Feedrion API (`/integrations/v1/*`). Changes
  there are additive; this client must tolerate unknown fields.

## Before pushing
`dotnet build Feedrion.MediaServer.slnx` (warnings are errors),
`dotnet test tests/Feedrion.MediaServer.Core.Tests` and
`python3 -m unittest discover -s tests/scripts`.
