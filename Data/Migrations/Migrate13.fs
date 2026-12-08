module GameTime.Data.Migrations.Migrate13

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Extend the per-game play stats index with UniquePlayers so the game finder can read it without touching
/// the table. It has the same leading columns as the index it replaces, so existing queries are unaffected.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 13L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create index play_amount_stats_game_player_month_unique
                    on PlayAmountStats(GameId, PlayerCount, Month, PlayCount, UniquePlayers);
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    drop index play_amount_stats_game_player_month;
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 13L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
