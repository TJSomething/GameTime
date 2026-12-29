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

[<Fact>]
let ``a base game shows at a player count only an expansion supports`` () =
    task {
        use conn = new SqliteConnection(ScratchDatabase.connectionString.Value)
        let run (sql: string) = conn.Execute sql |> ignore

        let ids = [ 8001..8007 ]
        for id in ids do
            addGame conn id $"Game {id}" [ 1, 50 ]

        try
            // 8001 and 8002 play 3 at most, as does 8006, an expansion. 8003 is a promo that few own, and 8004 the
            // expansion that adds the players. 8005 doesn't add any. 8007's box covers the count by itself.
            run "update Game set BoxMinPlayers = 1, BoxMaxPlayers = 3 where Id in (8001, 8002, 8005, 8006)"
            run "update Game set BoxMinPlayers = 1, BoxMaxPlayers = 6 where Id in (8003, 8004, 8007)"
            run "update Game set ItemType = 'boardgameexpansion' where Id between 8003 and 8006"
            run "update Game set Owned = case Id when 8003 then 10 when 8004 then 500 else 9000 end where Id between 8003 and 8006"
            run "insert into GameExpansion (GameId, ExpansionId) values
                 (8001, 8003), (8001, 8004), (8001, 8005), (8002, 8005), (8006, 8004), (8007, 8004)"
            // Voted down at 4, which drops the expansion but not its base game
            run "insert into PlayerCountVote (GameId, PlayerCount, Best, Recommended, NotRecommended) values (8004, 4, 1, 2, 30)"

            use db = new DbContext()

            let search sort includeExpansions collection =
                task {
                    let! results =
                        GameFinderQuery(db).Search(
                            { GameFinderSearch.Default with Sort = sort; IncludeExpansions = includeExpansions },
                            collection)

                    return results |> List.filter (fun r -> List.contains r.Id ids) |> List.sortBy _.Id
                }

            let summary = List.map (fun r -> r.Id, r.ExpansionId)

            let! all = search Popular true None
            Assert.Equal<(int * int option) list>([ 8001, Some 8004; 8003, None; 8007, None ], summary all)
            Assert.Equal(Some "Game 8004", all.Head.ExpansionTitle)
            Assert.Equal((Some 1, Some 2, Some 30), (all.Head.Best, all.Head.Recommended, all.Head.NotRecommended))

            let! baseOnly = search Fit false None
            Assert.Equal<(int * int option) list>([ 8001, Some 8004; 8007, None ], summary baseOnly)

            // In a collection, the expansion has to be owned too
            let! without = search Popular true (Some [| 8001 |])
            Assert.Empty without
            let! withPromo = search Popular true (Some [| 8001; 8003 |])
            Assert.Equal<(int * int option) list>([ 8001, Some 8003; 8003, None ], summary withPromo)
        finally
            // The other tests here expect only their own games
            for table, column in
                [ "Game", "Id"
                  "PlayTimePercentile", "GameId"
                  "PlayAmountStats", "GameId"
                  "PlayerCountVote", "GameId"
                  "GameExpansion", "GameId" ] do
                run $"delete from {table} where {column} between 8001 and 8007"
    }

[<Fact>]
let ``an expansion's links to its base games are read and replaced`` () =
    task {
        let item =
            Xml.Linq.XElement.Parse
                """<item type="boardgameexpansion" id="8104">
                     <link type="boardgamecategory" id="1022" value="Adventure"/>
                     <link type="boardgameexpansion" id="8101" value="Base" inbound="true"/>
                     <link type="boardgameexpansion" id="8102" value="Other base" inbound="true"/>
                     <link type="boardgameexpansion" id="8105" value="An expansion of this one"/>
                   </item>"""

        Assert.Equal<int list>([ 8101; 8102 ], ExpansionLinks.getBaseGameIds item)
        Assert.Empty(ExpansionLinks.getBaseGameIds null)

        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        let conn = db.GetConnection()

        for gameIds in [ [ 8101; 8102 ]; [ 8102 ]; [] ] do
            use txn = conn.BeginTransaction()
            do! ExpansionLinks.replaceBaseGames db txn 8104 gameIds
            txn.Commit()
            let! stored = conn.QueryAsync<int> "select GameId from GameExpansion where ExpansionId = 8104 order by GameId"
            Assert.Equal<int list>(gameIds, List.ofSeq stored)
    }
