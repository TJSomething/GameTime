# Working on GameTime

This covers what the code can't say in one place: what GameTime is trying to do, what it takes for granted, what its
surroundings demand, how it fits together and how to change it safely. The [README](../README.md) has the overview, the
settings and the metrics. Comments next to the code have the details, and win where they disagree with this.

- [Intentions](#intentions)
- [Assumptions](#assumptions)
- [Environment](#environment)
- [Program structure](#program-structure)
- [Development procedures](#development-procedures)
- [Known limits](#known-limits)

## Intentions

GameTime answers "what can we play in the time we have?" with how long games really take, from plays logged on
[BoardGameGeek](https://boardgamegeek.com) (BGG), rather than the time printed on the box.

- **Show the spread, not one number.** Times are percentiles by player count, since a slow group and a fast group need
  different answers.
- **Be a considerate BGG client.** Requests go one at a time with a pause between them, and every 429 doubles the pause
  until the server restarts. Going faster is never worth risking access. Don't change the delay, retry or backoff in
  `XmlFetcher` as a side effect of other work.
- **Put visitors first.** Requests to BGG for something a visitor asked for go ahead of background ones, and new
  background work is only picked when nothing is being fetched.
- **Run on one small, cheap server.** One process and one SQLite file, with no separate queue, cache or database
  server. Work out expensive things ahead of time or cache them.
- **Recover without help.** Workers are left to fail and restart, and find their unfinished work in the database.
- **Keep pages simple.** HTML is rendered on the server, and pages work without JavaScript where that's practical.
  Scripts are served as they're written, with no build step.
- **Cover board games and their expansions.** The finder and the look-up lists leave out everything else BGG has, such
  as video games, and "Unpublished Prototype", which isn't a game.
- **Don't build account management.** Accounts exist so that an admin can run SQL reports. See `FakeEmailSender`.

## Assumptions

### About BGG's data

- **A play without a length says nothing about time**, so it isn't stored. `Game.FetchedPlays` and `Game.TotalPlays`
  count those plays too, so they're higher than the number of rows in `Play`.
- **Plays come newest first.** Once a game has been fetched completely, a refetch stops after it meets more than 1,000
  plays that are already stored. Edits to older plays and deleted plays are therefore missed.
- **Anyone can log anything.** The finder needs at least 20 plays at a player count, and dates before 1970 are ignored
  for return stats.
- **Player counts outside the box are usually variants or mistakes**, unless an expansion adds them. Expansion plays are
  mostly logged on the base game, so the finder shows a base game at the counts its expansions add.
- **Only the expansion's side of a link is stored** (`ExpansionLinks`), so a link is missing until that expansion has
  been fetched.
- **No item in the response means it isn't a board game or it was deleted.** Those games have a null `ItemType`.
- **A 202 means "ask again later"**, mostly for collections. It isn't an error.
- **BGG's XML can have characters that XML doesn't allow.** `XmlFetcher` removes the raw ones. Escaped ones are let
  through, so anything that writes this XML again needs `CheckCharacters = false`.
- **Usernames aren't case-sensitive.**

### About time

- Dates in `Game` are the server's local time without an offset. Production is expected to run in UTC.
- `CacheItem.ExpiresAt` and `GameXml.FetchedAt` are Unix seconds in UTC. Prefer that for new columns.
- `PlayedGregorianDay` is .NET's `DateOnly.DayNumber`. A `Month` is `year * 12 + month - 1` (`PlayStats.dateToMonth`).
- "Recent" is counted back from a game's last completed fetch, not from today.

### About the server

- **Only one server writes to a database.** Queues and running jobs are kept in memory, so two would do the same work
  twice, and both would send requests to BGG.
- **Stopping at any moment is safe.** `Game.UpdateFinishedAt` and `Game.UpdateVersion` are set only when a full fetch
  is complete, and unfinished games are picked up again.
- **Whoever can log in is trusted completely.** Reports run any SQL on the normal connection, including writes.

## Environment

### Production

The README says where it's deployed. The deployment files are in another repository, so a new setting has to be added
there as well as here.

- **CPU is scarce.** A shared CPU is guaranteed only a small part of a core, and once its burst allowance is gone, all
  pages become slow. Work that repeats in the background matters most: 2 seconds every minute is over half of a 6.25%
  share. Check with `fly_instance_cpu_balance` and `rate(fly_instance_cpu_throttle[5m])`. Ordinary CPU use can look low
  while the server is being throttled.
- **Disk reads are scarce, and memory is too small to cache the database.** Judge a query by the pages it reads, not
  only by how long it takes on a fast computer. In the `sqlite3` shell, `.stats on` shows them as "Page cache misses".
- **Migrations need free space.** Rebuilding a table needs room for the new one twice, in the database and in the
  write-ahead log, and more for Litestream. Measure it on a full-size copy. A migration that runs out of space is
  rolled back, but the server won't start.
- **The file doesn't shrink by itself.** SQLite reuses freed space. `VACUUM` shrinks the file, but it blocks writes
  while it runs and needs room for another copy or two.
- **Files in the container don't survive a deployment.** Whatever has to last goes on the volume, such as the database
  and `KeysPath`.

### SQLite and Litestream

- The database uses WAL mode, so reads don't wait for writes. Writes wait for each other, for 5 seconds by default.
- Litestream can hold the write lock. Workers fail and restart when that happens, and `DbError.retryWhileLocked` is for
  the few writes that would lose a lot of work.
- SQLite's async methods really block the thread.
- Litestream copies only the database, not other files on the volume.

### Trimming

Release builds are trimmed into a single file, which removes code that's only reached by reflection. A build that passes
every test can still fail once it's published.

- Open `Dapper` after `GameTime.Data`, or the app crashes. Files that do this have a comment about it.
- Call `PreserveRecordFields<T>` where Dapper reads a record.
- Put `[<CLIMutable>]` on records kept in `DbCache`.
- `GameTime.fsproj` and `linker.xml` list what's always kept.

### Settings and secrets

- `settings.json` is read from the folder of the executable. Building copies it there from the project folder, and
  publishing leaves it out. It holds BGG tokens and is ignored by Git, so keep it that way.
- `GAMETIME_` environment variables override it.
- Always set `sqliteConnectionString`. Without it, each connection gets its own empty temporary database.
- `BggFrontendToken` is sent to browsers. `BggBackendToken` must never be.

## Program structure

The README's [code layout](../README.md#code-layout) describes the folders. F# compiles files in the order that
`GameTime.fsproj` lists them, so code can only use what comes before it.

### Startup

`Program.fs` does this in order:

1. Reads the settings and registers the services. In read-only mode, the ones that write are left out.
2. Builds the app and maps the routes.
3. Runs the migrations, with `MaintenanceServer` answering in the meantime.
4. Starts the workers, then the web server.

Nothing listens between the maintenance server and the real one. That's normally under a few seconds, but it has taken
over 30 on a throttled server.

### Handling a request

A route in `Program.fs` calls a controller, which runs queries and passes the results to a view. Views are F# functions
that build HTML with Giraffe.ViewEngine. `DbContext` holds one database connection, which is opened when it's first
used, and lasts for one request, job or refresh.

A page never waits for a whole fetch. It queues one, shows where it stands and asks again.

### Background workers

Most are `SupervisedService`s, which restart a worker that fails after a pause of 1 to 15 seconds.

| Service | What it does |
|---|---|
| `GameFetcherService` | Runs the five loops that fetch from BGG, listed below |
| `FinderCacheService` | Refreshes the finder's default search every 10 minutes |
| `HomeDashboardService` | Refreshes the look-up page's lists: the popular ones every hour, the rest every minute |
| `ReportProcessor` | Runs SQL reports |
| `DbCacheCleanupService` | Deletes expired cache entries every hour |

### Fetching

All of these share one `XmlFetcher`, which sends one request at a time, visitors' first:

| Loop | What it does |
|---|---|
| `GameInitializationProcessor` | Fetches games' info, up to 20 in a request, then queues their plays |
| `PlayFetchProcessor` | Fetches a game's plays page by page, then works out its stats |
| `GameIdleProcessor` | When nothing is being fetched, picks what's next. Checks every second. |
| `CollectionFetchProcessor` | Fetches the games a user owns, for the finder |
| `UserPlaysFetchProcessor` | Fetches a user's latest plays, for the group speed page |

What they're working on and what's waiting is listed on `/login` once you're logged in. The queues are only in memory,
so a restart empties them.

The idle picker takes the first of these that it finds: unfinished games, games from an older fetcher version, BGG's hot
list, random users' plays, random searches, and last the game that was updated longest ago. It gives up on unfinished
and outdated games after 5 failures in a row (`Game.FetchAttempts`), but opening a game's page still fetches it.

### Data

| Table | What it holds |
|---|---|
| `Game` | BGG's info on each game, and how its fetch is going |
| `Play` | Every play with a length, grouped by game |
| `PlayTimePercentile` | Play times by game, player count and percentile |
| `PlayAmountStats` | Plays and players by game, month and player count. A null month or count means all of them. |
| `PlayerReturnStats` | How many users came back to a game after their first play |
| `PlayerCountVote` | BGG's poll on player counts |
| `GameExpansion` | Which games each expansion is for |
| `GameXml`, `XmlDictionary` | The XML BGG sent for each game, compressed, and what's needed to read it |
| `CacheItem` | Cached values, through `DbCache` |
| `Report`, `AppUser` | Reports and accounts. Unlike the rest, these can't be fetched again. |
| `Migration` | Which migrations have run |

- **`Play` is keyed by `(GameId, Id)` and has no rowid.** That keeps a game's plays together on disk. Keying it by `Id`
  made reading a popular game take over 50 times as many pages. `RandomGames` picks games at random without needing
  row numbers.
- **`GameXml` is there for later.** Nothing reads it yet. A new field can be filled in with `GameXml.tryGet`, without
  fetching every game again. Never change or delete a dictionary that rows still use.

## Development procedures

### Setting up

You need the .NET 9 SDK, and Node with pnpm to check the JavaScript.

1. Create `settings.json` in the project folder:

   ```json
   {
     "sqliteConnectionString": "Data Source=GameTime.db;Foreign Keys=True",
     "BggFrontendToken": "...",
     "BggBackendToken": "..."
   }
   ```

2. Run `dotnet run --project GameTime.fsproj`, and open <http://localhost:5069>.

It creates the database and starts fetching from BGG straight away, as production does. To avoid that, set
`GAMETIME_ReadOnly=true` with a database that's already migrated. The production database can be fetched
from [Tigris](https://www.tigrisdata.com/) using [Litestream](https://github.com/benbjohnson/litestream):

```sh
export AWS_ACCESS_KEY_ID=... AWS_SECRET_ACCESS_KEY=...
litestream restore -o GameTime.db 's3://BUCKET?endpoint=fly.storage.tigris.dev&region=auto'
```

- To get the bucket's name and create access keys, open "Tigris Object Storage" in the Fly web dashboard. A read-only
  key is enough. The backup is in the root of the bucket, so the URL has no path.
- Keep the quotes and the endpoint. Litestream doesn't use Fly's `AWS_ENDPOINT_URL_S3`.
- It won't overwrite a database, so first move the old one away, along with its `-wal` and `-shm` files.
- The copy has accounts in it and this repository is public, so never commit it. Git ignores names ending in
  `.db`, and their `-wal` and `-shm` files.

### Testing

```sh
dotnet test tests/GameTime.Tests
pnpm typecheck
```

- Tests don't call BGG. Pass in a fake `download` function, as `IdlePickerTests` does.
- Tests that use `DbContext` share one scratch database. Put them in the `ScratchDatabase.COLLECTION` collection so that
  they run one at a time, use game IDs that no other test uses, and clean up what other tests could notice.
- Test a migration against an in-memory database, and run it twice to show that the second run does nothing.
- There are no browser tests, so try changes to scripts by hand.

Before releasing anything that touches Dapper, `DbCache`, serialization or packages, try a trimmed build:

```sh
dotnet publish GameTime.fsproj -c Release -r linux-x64 --self-contained -o out
```

Look for new warnings, then run it against a scratch database and open the pages you changed.

### Adding a migration

1. Add `Data/Migrations/MigrateN.fs`, starting from the newest one. Say in a comment why it's needed.
2. List it in `GameTime.fsproj`, call it in `MigrationRunner.safeInit`, and raise `latestMigration`.
3. Do everything in one transaction that also inserts the `Migration` row.
4. When rebuilding a table, turn foreign keys off before the transaction and set `commandTimeout = 0` on slow commands.
5. For a big table, time it on a full-size copy and measure how much space it needs.

Never edit a migration that has been released. Migrations only go forward, so an older version may not work with a
database that a newer one has migrated.

### Seeing what BGG sends

`scripts/TestFetch.fsx` fetches a URL the way the app does and prints the XML, indented if you add `--format`:

```sh
BGG_TOKEN="$(jq -r '.BggBackendToken' settings.json)" dotnet fsi scripts/TestFetch.fsx --format \
  'https://boardgamegeek.com/xmlapi2/thing?id=13&stats=1'
```

It has its own copy of the character clean-up in `XmlFetcher`, so change both together. It doesn't wait between requests
as the app does, so leave a few seconds between runs.

### Changing what's fetched

1. Check whether `GameXml` already has the field. If so, a migration may be able to fill it in without refetching.
2. Otherwise raise `Game.CURRENT_VERSION`, and the idle job refetches every older game.
3. If **plays** are fetched or stored differently, raise `Game.INFO_ONLY_UPGRADE_FROM` to the new version too. Otherwise
   games only get their info refetched, which is much quicker but leaves their plays as they were.
4. In a migration, move games that don't need the refetch straight to the new version.

At full speed, an info refetch covers about 480 games a minute, so the whole database takes a few hours. A full refetch
takes far longer. Watch the CPU and disk while one is running.

### Other changes that need a second step

| When you change | Also |
|---|---|
| The shape or meaning of something in `DbCache` | Raise `Version` in its `CacheEntry` |
| The finder's default search or its results | Raise `FinderCacheService.Cache`'s version |
| A script along with its page | Raise `?v=` in the page's script URL |
| A setting | Describe it in the README, and add it to the deployment |
| What an error logs | Remember that errors go to Sentry, with their logged values |
| Metric labels | Use only a few fixed values, never usernames or IDs |

### Queries

- Never build SQL from a visitor's input. Where a query needs a clause that can't be a parameter, such as a sort order,
  choose from fixed ones, as `GameFinderQuery` does.
- Compare pages read before and after on a full-size database, not only the time.
- Run heavy analysis on a copy instead of in production.

### Committing and releasing

1. Commit to `dev`. Start the message with the part that changed, such as `finder:`, then say what changed and why.
2. Fast-forward `main` to the commit you want to release, and push it.
3. Deploy from the deployment repository.
4. Check the log for `Application started` and for whether Sentry reporting is on, then open the pages that changed.

Keep a commit that needs preparation, such as more disk space, after the ones that don't, so that those can be released
without it.

## Known limits

- A play moved to another game on BGG can be counted under both.
- A page from BGG that can't be parsed is requested again forever, which also holds up background fetching.
- An expansion that claims a very wide range of player counts can make its base game show up at counts it doesn't
  really support.
- Choosing what to refetch reads all of `Game` twice each time.
- After a BGG 429, requests stay slower until the server restarts.
