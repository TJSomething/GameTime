/// Drawing games at random by how much they're played
[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.RandomGamesTests

open System
open Xunit

open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

let private IDS = [ 7401; 7402; 7403; 7404; Game.UNPUBLISHED_PROTOTYPE_ID ]

/// The scratch database where only these games have fetched plays, put back by the returned action
let private openDatabase () =
    ScratchDatabase.connectionString.Value |> ignore
    let db = new DbContext()
    let conn = db.GetConnection()
    conn.Execute("create temp table SavedPlays as select Id, FetchedPlays from Game; update Game set FetchedPlays = 0") |> ignore

    // 7401 has 3 times the plays of 7402, 7403 isn't a board game, and 7404's plays all lack a length
    for id, plays, itemType, stored in
        [ 7401, 300_000, "boardgame", true
          7402, 100_000, "boardgameexpansion", true
          7403, 100_000, null, true
          7404, 100_000, "boardgame", false
          Game.UNPUBLISHED_PROTOTYPE_ID, 100_000, "boardgame", true ] do
        conn.Execute(
            "insert into Game (Id, Title, AddedAt, UpdateTouchedAt, FetchedPlays, TotalPlays, ItemType)
             values (@Id, 'Game', @Now, @Now, @Plays, @Plays, @ItemType)",
            {| Id = id; Now = DateTime.Now; Plays = plays; ItemType = itemType |})
        |> ignore

        if stored then
            conn.Execute(
                "insert into Play (Id, GameId, Length, PlayerCount) values (@PlayId, @Id, 60, 2)",
                {| PlayId = 740_000_000 + id; Id = id |})
            |> ignore

    let restore () =
        conn.Execute(
            "delete from Play where GameId in @Ids; delete from Game where Id in @Ids;
             update Game set FetchedPlays = (select s.FetchedPlays from SavedPlays s where s.Id = Game.Id);
             drop table SavedPlays",
            {| Ids = IDS |})
        |> ignore
        (db :> IDisposable).Dispose()

    db, restore

[<Fact>]
let ``only games with stored plays are picked, each once`` () =
    task {
        let db, restore = openDatabase ()

        try
            let! any = RandomGames.pickByPlays db 10 false
            Assert.Equal<int list>([ 7401; 7402; 7403; Game.UNPUBLISHED_PROTOTYPE_ID ], List.sort any)
            let! boardGames = RandomGames.pickByPlays db 10 true
            Assert.Equal<int list>([ 7401; 7402 ], List.sort boardGames)
        finally
            restore ()
    }

[<Fact>]
let ``games with more plays are picked more often`` () =
    task {
        let db, restore = openDatabase ()

        try
            let mutable first = 0

            for _ in 1..2000 do
                match! RandomGames.pickByPlays db 1 true with
                | [ 7401 ] -> first <- first + 1
                | other -> Assert.Equal<int list>([ 7402 ], other)

            // 3 in 4 should be 7401: 1500, with a standard deviation of 19
            Assert.InRange(first, 1380, 1620)
        finally
            restore ()
    }
