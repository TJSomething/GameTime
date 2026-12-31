# GameTime

This is a ASP.NET web service written in F# that fetches play times for games
on [BoardGameGeek](https://boardgamegeek.com) and calculates the percentiles for those times at different play counts.

ASP.NET is used in minimal API mode using [Giraffe.ViewEngine](https://giraffe.wiki/view-engine) to keep the artifact
size down. [Dapper.FSharp](https://github.com/Dzoukr/Dapper.FSharp) is used with SQLite for persistence.

Styling is done with [Pico CSS](https://picocss.com/) because it gives me
pretty decent UI without a build or using too much bandwidth.

Deployment is done to Fly.io using Make and Docker in [the cubes-in-space
repo](https://github.com/TJSomething/cubes-in-space/), which deploys this app
to https://cubesin.space/gametime/, behind Haproxy.

## Architecture

GameTime asynchronously fetches games in the background in response to user
requests. When there are no games queued, it uses the BGG API to find games
that haven't been loaded or are out of date.

```mermaid
sequenceDiagram
    participant GameController
    participant GameIdleProcessor
    participant ActiveJobTracker
    participant GameInitializationProcessor
    participant PlayFetchProcessor
    participant Database@{ "type" : "database" }
    participant BGG@{ "type": "boundary" } as BGG API

    alt when user requests new game
        GameController->>GameInitializationProcessor: User requested game ID
    else every second
        GameIdleProcessor->>ActiveJobTracker: get active job count
        ActiveJobTracker->>GameIdleProcessor: number of active jobs
        opt if no job is active
            GameIdleProcessor->>GameInitializationProcessor: game found via API
        end
    end

    GameInitializationProcessor->>ActiveJobTracker: note job started for ID
    GameInitializationProcessor->>BGG: game metadata
    BGG->>GameInitializationProcessor: game metadata
    GameInitializationProcessor->>Database: game metadata
    GameInitializationProcessor->>PlayFetchProcessor: game ID
    loop until every play is read, or enough are already stored
        PlayFetchProcessor->>BGG: request plays
        BGG->>PlayFetchProcessor: plays
        PlayFetchProcessor->>Database: plays
    end
    PlayFetchProcessor->>Database: start play time only query
    loop until query is done
        Database->>PlayFetchProcessor: get time
        PlayFetchProcessor->>Database: advance cursor
    end
    PlayFetchProcessor->>Database: insert play time stats
    PlayFetchProcessor->>Database: update game to done
    PlayFetchProcessor->>ActiveJobTracker: close job for ID
```

There are separate queues for fetching games and plays because fetching plays
can take a lot longer than fetching the game's metadata. The metadata gets
fetched in order to populate a progress screen, which can report approximately
how long it will be before a given game will have statistics ready.

There is also separately the `ReportManager` and `ReportProcessor` services,
which are used to run long-running SQL queries in the background. Since this is
plausibly dangerous, this feature is authenticated. Account creation,
authorization, and authentication is done with ASP.NET's built-in identity
providers, but `FakeEmailSender` is used to print the account activation link
to the log, where a server admin can trigger it. This gives me bootstrapped
closed account registration without needing to build any UI or permission
system for it. I didn't really want to build that much functionality when it's
unlikely I'll need more than one account.

When a new version has database migrations to run, `MaintenanceServer` answers
in the real server's place until they finish: a "GameTime is being updated" page
with a 503, or a 200 for the `HEAD` requests that status checks use.

## Code layout

Code is grouped by what it's for, so a feature's queries, services, view and controller are together. F# compiles files in
the order that `GameTime.fsproj` lists them, so each folder can only use the ones before it:

- `Common`: what isn't about games, such as configuration, error reporting, restarting workers and the page layout
- `Data`: the database, its entities and migrations, and the cache kept in it
- `Fetching`: getting games, plays, collections and users' plays from BGG, and working out the stats stored with them
- `Finder`: the front page, which finds games by player count and length
- `Speed`: the page that estimates how fast a group plays
- `LookUp`: looking a game up by name, and the lists of games on that page
- `Games`: a game's page
- `Reporting`: SQL reports for admins
- `Accounts`: logging in and registering, and the fetch queues, which `/login` shows to whoever is logged in

`Program.fs` puts them together. Each folder's namespace is `GameTime.` and its name.

[Working on GameTime](docs/development.md) covers the intentions and assumptions behind the code, what production needs,
and how to develop, test and release changes.

## Checking the JavaScript

The scripts in `wwwroot/js` are served as they are, with no build step. Their types are in JSDoc comments, which
TypeScript can check. That needs Node and [pnpm](https://pnpm.io), and only for development:

```sh
pnpm install
pnpm typecheck
```

Without pnpm installed, `corepack pnpm` in place of `pnpm` uses the version that `package.json` asks for, on versions
of Node that come with Corepack.

## Configuration

Application-specific settings are set with settings.json or with the `GAMETIME_` environment variable prefix:

- `sqliteConnectionString`: a connection string for SQLite, such as `Data Source=GameTime.db;Foreign Keys=True`. Always
  set it: without it, each connection gets an empty temporary database of its own.
- `PathBase`: the base path for URLs (default is the empty string)
- `CacheSizeBytes`: the size of the cache in bytes, used primarily for authentication
- `BggFrontendToken`: the token for the frontend to call BGG
- `BggBackendToken`: the token for the backend to call BGG, which read-only mode doesn't need
- `BggRequestDelay`: how many milliseconds to wait after BGG answers before sending the next request (default: 2000).
  Each 429 doubles it until the server restarts. It must be at least 1.
- `PrometheusMetricPort`: the port where Prometheus metrics are advertised. Defaults to 9090
- `SentryDsn`: a [Sentry](https://sentry.io) DSN to report errors to (default: none, which turns reporting off). It
  gets unhandled exceptions and logged errors, each at most once an hour while it keeps happening, without visitors'
  cookies, query strings or IP addresses. Values logged with an error are sent too, as tags, and can include a BGG
  username or the full URL of a request to BGG.
- `KeysPath`: a folder for the keys that sign login cookies, created if it's missing (default: ASP.NET's choice, usually
  in the home directory). In a container, put it on a volume, or each deployment signs everyone out. The keys aren't
  encrypted, and anyone who has them can sign in as anyone. Litestream doesn't copy them.
- `ReadOnly`: when `true`, serve what's already in the database without changing it (default: `false`). The database
  is opened read-only, nothing is fetched from BGG, the dashboard and the finder's default search aren't
  refreshed, stats and searches that aren't cached are worked out on each request, and every POST but login and logout (refresh, reports, registration) gets a 503.
  Migrations don't run, so the server won't start unless the database has already been migrated.
- `LitestreamReplicaUrl`: read the database from this [Litestream](https://litestream.io) replica, such as
  `s3://bucket?endpoint=...`, instead of a local file. This turns on `ReadOnly`, and the `Data Source` in
  `sqliteConnectionString` is ignored while its other settings still apply. Credentials come from the usual variables
  for the storage, such as `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY`, set before the server starts.
- `LitestreamVfsExtension`: the path to the Litestream VFS extension, `litestream.so` from the `litestream-vfs`
  archives in [Litestream's releases](https://github.com/benbjohnson/litestream/releases) (default: `litestream.so`
  next to the GameTime executable). Those builds need glibc, so on Alpine they need `gcompat` or a glibc base image.
- `LitestreamVfsOptions`: extra options for the VFS, as URI query parameters, such as
  `poll_interval=5s&hydration_enabled=true&hydration_path=/data/replica.db` (default: none). See
  [Litestream's VFS reference](https://litestream.io/reference/vfs/).

## Watching for bots

Visiting an unknown game's page, filtering by a new collection or listing a user's plays makes GameTime fetch from BGG,
so a crawler can cause a lot of work with few requests. These metrics show that work, alongside the usual
`http_requests_received_total`:

- `gametime_game_fetches_queued_total{source}`: game fetches queued by a `game_page`, `refresh`, `collection`,
  `user_plays` or `idle` discovery. Viewing a game that's still waiting counts again.
- `gametime_collection_lookups_total{result}`: finder searches by collection that were `cached`, `missed` (which queues
  a fetch) or `pending` (already queued, usually an open finder checking again). Browsers check again and simple
  crawlers don't, so many misses with little pending suggests bots.
- `gametime_collection_fetches_total{result}`: collections BGG returned, by `found`, `not_found` or `failed`. A lot of
  `not_found` suggests someone guessing usernames.
- `gametime_user_plays_lookups_total{result}` and `gametime_user_plays_fetches_total{result}`: the same two for the
  plays listed on the group speed page. Each fetch is up to 5 requests to BGG.
- `gametime_jobs_waiting{queue}`: `games`, `plays`, `collections` and `user_plays` waiting to start.
- `gametime_bgg_requests_total{priority,status}`: requests to BGG by `user` or `background` priority and HTTP status.
  Each 429 slows every request to BGG until the server restarts.

Worth alerting on, once there's a baseline to set the threshold for the second:

```promql
sum(increase(gametime_bgg_requests_total{status="429"}[10m])) > 0
min_over_time(gametime_jobs_waiting[6h]) > 50
```
