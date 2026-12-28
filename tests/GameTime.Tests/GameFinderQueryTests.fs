[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.GameFinderQueryTests

open System
open Dapper
open Microsoft.Data.Sqlite
open Xunit

open GameTime.Data
open GameTime.Fetching
open GameTime.Finder

/// The month games are fetched in, as PlayStats.dateToMonth numbers them
let fetchMonth = PlayStats.dateToMonth (DateOnly(2026, 12, 15))

/// Adds a game with these monthly 4-player users, given as months before the fetch and users
let addGame (conn: SqliteConnection) (id: int) (title: string) (months: (int * int) list) =
    let run (sql: string) (args: obj) = conn.Execute(sql, args) |> ignore

    run
        """insert into Game (Id, Title, AddedAt, UpdateFinishedAt, FetchedPlays, TotalPlays, ItemType)
           values (@Id, @Title, '2020-01-01', '2026-12-15 12:00:00', 0, 0, 'boardgame')"""
        {| Id = id; Title = title |}
    run "insert into PlayTimePercentile (GameId, PlayerCount, Percentile, PlayTime) values (@Id, 4, 50, 60)" {| Id = id |}

    let addStats (month: Nullable<int>) (users: int) =
        run
            """insert into PlayAmountStats (GameId, Month, PlayerCount, UniquePlayers, MinutesPlayed, PlayCount)
               values (@Id, @Month, 4, @Users, 0, 100)"""
            {| Id = id; Month = month; Users = users |}

    addStats (Nullable()) (List.sumBy snd months)
    for ago, users in months do
        addStats (Nullable(fetchMonth - ago)) users

[<Fact>]
let ``trending ranks games by their last 3 complete months against the 9 before`` () =
    task {
        use conn = new SqliteConnection(ScratchDatabase.connectionString.Value)
        addGame conn 1 "Steady" [ for ago in 1..12 -> ago, 500 ]
        addGame conn 2 "Rising" [ for ago in 1..12 -> ago, (if ago <= 3 then 100 else 10) ]
        addGame conn 3 "Tiny" [ 1, 5; 4, 1 ]
        // Busy only in the month of the fetch, which is partial, and before the 12 month window
        addGame conn 4 "Outside" [ 0, 1000; 1, 1; 13, 1000 ]

        use db = new DbContext()
        let search sort = GameFinderQuery(db).Search({ GameFinderSearch.Default with Sort = sort }, None)
        let! trending = search Trending
        let! popular = search Popular

        Assert.Equal<string list>([ "Rising"; "Tiny"; "Outside"; "Steady" ], trending |> List.map _.Title)
        Assert.Equal<string list>([ "Steady"; "Rising"; "Tiny"; "Outside" ], popular |> List.map _.Title)

        let players title =
            trending |> List.find (fun r -> r.Title = title) |> fun r -> r.LatestPlayers, r.RecentPlayers

        Assert.Equal((300, 390), players "Rising")
        Assert.Equal((1500, 6000), players "Steady")
        Assert.Equal((1, 1), players "Outside")
    }
