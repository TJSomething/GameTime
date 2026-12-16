module GameTime.Data.Migrations.Migrate16

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Adds Game.ItemType so the finder can tell board games and expansions from everything else, and sets up the version
/// 4 upgrade that starts fetching expansions.
///
/// - Until now the fetch asked BGG only for type=boardgame, so any game with box info is a board game. Games without it
///   are mostly expansions, plus video games and deleted entries; they stay null until they're refetched.
/// - Version 3 games that already have box info would get the same answer from a version 4 refetch, so they move
///   straight to version 4. That leaves the version 3 games BGG sent nothing for, which the upgrade refetches without
///   their plays.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 16L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ = "alter table Game add column ItemType text null;" |> conn.ExecuteAsync

            let! _ =
                "update Game set ItemType = 'boardgame' where BoxMinPlayers is not null;"
                |> conn.ExecuteAsync

            let! _ =
                """
                    update Game set UpdateVersion = 4
                    where UpdateVersion = 3 and ItemType is not null and UpdateFinishedAt is not null;
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 16L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
