module GameTime.Data.Migrations.Migrate18

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Adds PlayerReturnStats for the finder's "Most replayed" sort: per game and player count, how many users came back
/// at least 6 months after their first play. Working it out from Play takes seconds per query, so it's stored, and
/// each full fetch rewrites a game's rows (PlayStats.MonthlyPlayStatsJob).
///
/// - It leads with PlayerCount and has no rowid, so the finder reads one contiguous range per player count, like the
///   Migrate14 indexes.
/// - The backfill measures each game from the day of its last fetch, which is what a fetch does going forward, and
///   takes its thresholds from PlayerReturnStats, which the fetch uses too.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 18L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create table PlayerReturnStats
                    (
                        PlayerCount int not null,
                        GameId int not null,
                        EligibleUsers int not null,
                        ReturnedUsers int not null,
                        primary key (PlayerCount, GameId)
                    ) without rowid;
                """
                |> conn.ExecuteAsync

            // Same rules as PlayStats.MonthlyPlayStatsJob. Play.PlayedGregorianDay is a .NET DateOnly.DayNumber, which
            // counts days from 0001-01-01, so the fetch day is converted the same way.
            let! _ =
                conn.ExecuteAsync(
                    """
                    insert into PlayerReturnStats (PlayerCount, GameId, EligibleUsers, ReturnedUsers)
                    select PlayerCount, GameId, count(*), sum(LastDay >= FirstDay + @ReturnAfterDays)
                    from (
                        select
                            p.GameId,
                            p.PlayerCount,
                            min(p.PlayedGregorianDay) as FirstDay,
                            max(p.PlayedGregorianDay) as LastDay,
                            f.FetchDay
                        from Play p
                        join (
                            select
                                Id,
                                cast(
                                    julianday(date(coalesce(UpdateFinishedAt, UpdateTouchedAt)))
                                        - julianday('0001-01-01')
                                    as int) as FetchDay
                            from Game
                        ) f on f.Id = p.GameId
                        where p.UserId is not null
                          and p.PlayedGregorianDay >= @FirstValidDay
                          and p.PlayedGregorianDay <= f.FetchDay
                        group by p.GameId, p.PlayerCount, p.UserId
                    )
                    where FirstDay <= FetchDay - @EligibleDays
                    group by PlayerCount, GameId
                    order by PlayerCount, GameId;
                    """,
                    {| FirstValidDay = PlayerReturnStats.FIRST_VALID_DAY
                       EligibleDays = PlayerReturnStats.ELIGIBLE_DAYS
                       ReturnAfterDays = PlayerReturnStats.RETURN_AFTER_DAYS |})

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 18L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
