/// Which pages of a game's plays get requested from BGG
[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.PlayFetchTests

open System
open System.Threading
open System.Threading.Channels
open System.Xml.Linq
open Microsoft.Extensions.DependencyInjection
open Xunit

open GameTime.Data
open GameTime.Fetching

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// A page of a game's plays as BGG gives it, newest first. Play IDs are unique across games, so they start at the
/// game's ID times 100,000.
let private playsPage (gameId: int) (total: int) (page: int) =
    let plays =
        [ for n in total - (page - 1) * 100 .. -1 .. max 1 (total - page * 100 + 1) ->
              $"""<play id="{gameId * 100_000 + n}" date="2026-12-01" length="60" userid="{n}"><item name="Game {gameId}" objecttype="thing" objectid="{gameId}"/><players><player/><player/></players></play>""" ]

    XDocument.Parse $"""<plays total="{total}">{String.concat "" plays}</plays>"""

/// Fetches the plays of a game that has this many on BGG, and returns the pages requested. storedPlays are the IDs, from
/// 1 for the oldest, of the plays already in the database.
let private fetchPlays (gameId: int) (total: int) (version: int option) (storedPlays: int seq) =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        let conn = db.GetConnection()

        let! _ =
            conn.ExecuteAsync(
                "insert into Game (Id, AddedAt, UpdateTouchedAt, FetchedPlays, TotalPlays, UpdateVersion, FetchAttempts)
                 values (@Id, @Now, @Now, 0, 0, @Version, 1)",
                {| Id = gameId; Now = DateTime.Now; Version = Option.toNullable version |})

        let! _ =
            conn.ExecuteAsync(
                "insert into Play (Id, GameId, Length, PlayerCount) values (@Id, @GameId, 60, 2)",
                [ for n in storedPlays -> {| Id = gameId * 100_000 + n; GameId = gameId |} ])

        use services = ServiceCollection().AddScoped<DbContext>(fun _ -> new DbContext()).BuildServiceProvider()
        use stop = new CancellationTokenSource()
        let queue = Channel.CreateUnbounded<int * FetchPriority>()
        let jobs = ActiveJobTracker()
        let mutable pages = []

        let download (url: string) (_: FetchPriority) =
            task {
                let page = url.Substring(url.LastIndexOf '=' + 1) |> int
                pages <- page :: pages
                return playsPage gameId total page
            }

        let processor = PlayFetchProcessor(download, services, queue.Reader, jobs)
        jobs.StartJob(gameId, FetchPriority.Background) |> ignore
        queue.Writer.TryWrite((gameId, FetchPriority.Background)) |> ignore
        let running = processor.Start stop.Token

        do! LockedDatabaseTests.waitUntil "the plays are fetched" (TimeSpan.FromSeconds 20.0) (fun () ->
            jobs.GetJobCount() = 0)

        stop.Cancel()
        do! running

        let! fetched, finished, stored =
            conn.QuerySingleAsync<struct (int64 * int64 * int64)>(
                "select FetchedPlays, UpdateFinishedAt is not null, (select count(*) from Play where GameId = Game.Id)
                 from Game where Id = @Id",
                {| Id = gameId |})

        Assert.Equal(1L, finished)
        return {| Pages = List.rev pages; Fetched = int fetched; Stored = int stored |}
    }

[<Theory>]
[<InlineData(7101, 0, 1)>]
[<InlineData(7102, 14, 1)>]
[<InlineData(7103, 200, 2)>]
[<InlineData(7104, 201, 3)>]
let ``each page of plays is requested once, with no empty page at the end`` (gameId: int) (total: int) (pages: int) =
    task {
        let! result = fetchPlays gameId total None []
        Assert.Equal<int list>([ 1..pages ], result.Pages)
        Assert.Equal((total, total), (result.Fetched, result.Stored))
    }

[<Fact>]
let ``a game fetched before is read until over 1000 plays are already stored`` () =
    task {
        // The 50 newest plays aren't stored, so page 11 is where the count passes 1000
        let! result = fetchPlays 7105 3000 (Some 4) [ 1..2950 ]
        Assert.Equal<int list>([ 1..11 ], result.Pages)
        Assert.Equal(3000, result.Stored)
    }

[<Fact>]
let ``a game whose first fetch was interrupted is read to the end`` () =
    task {
        // The newest 1500 were stored before the interruption
        let! result = fetchPlays 7106 3000 None [ 1501..3000 ]
        Assert.Equal<int list>([ 1..30 ], result.Pages)
        Assert.Equal(3000, result.Stored)
    }
