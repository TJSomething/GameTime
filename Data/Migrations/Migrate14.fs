module GameTime.Data.Migrations.Migrate14

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Covering indexes for the game finder, ordered so that one query's lookups land on as few pages as possible. The
/// finder visits thousands of games at a single player count, so indexes led by GameId scatter those lookups across
/// the whole index: on a cold cache each one costs a separate volume read.
///
/// - PlayTimePercentile gains GameId, so finding candidates no longer reads a table row per match.
/// - PlayerCountVote gets a player count first index, so the finder reads one contiguous range of votes.
/// - The Migrate13 play stats index is reordered to lead with PlayerCount. Per game lookups that also filter on
///   PlayerCount still use it; those that don't use play_amount_stats_game_id_month.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 14L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create index percentile_times_by_player_count_percent_time_game
                    on PlayTimePercentile (PlayerCount, Percentile, PlayTime, GameId);
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    drop index percentile_times_by_player_count_percent_time;
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    create index player_count_vote_by_player_count_game
                    on PlayerCountVote (PlayerCount, GameId, Best, Recommended, NotRecommended);
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    create index play_amount_stats_player_game_month
                    on PlayAmountStats (PlayerCount, GameId, Month, PlayCount, UniquePlayers);
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    drop index play_amount_stats_game_player_month_unique;
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 14L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
