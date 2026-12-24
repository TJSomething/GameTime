namespace GameTime.Services.Internal

open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes
open Dapper
open Dapper.FSharp.SQLite

[<CLIMutable>]
type GameListReport = { Games: Game seq }
[<CLIMutable>]
type GameCountReport = { Count: int64 }

/// The look-up page's game lists, each cached as a GameListReport
type DashboardList =
    | RecentGames
    | RandomGames
    | MostPopularNow of playerCount: int

type HomeDashboardQuery(dbContext: DbContext) =
    member this.gameCount () =
        task {
            let conn = dbContext.GetConnection()

            let! gameCountResult =
                select {
                    for g in dbContext.Game do
                        count "*" "Value"
                }
                |> conn.SelectAsync<{| Value: int64 |}>
                
            let count =
                gameCountResult
                |> Seq.tryHead
                |> Option.map _.Value
                |> Option.defaultValue -1
            
            return { Count = count }
        }

    member this.recentGames () =
        task {
            let conn = dbContext.GetConnection()
            // A local: Dapper.FSharp can't read a static member inside the query
            let prototypeId = Game.UNPUBLISHED_PROTOTYPE_ID
           
            let! games =
                select {
                    for g in dbContext.Game do
                        where (isNotNullValue g.UpdateFinishedAt)
                        andWhere (isNotNullValue g.Title)
                        // Board games and expansions only, like the finder
                        andWhere (isNotNullValue g.ItemType)
                        andWhere (g.Id <> prototypeId)
                        orderByDescending g.UpdateFinishedAt
                        take 0 10
                }
                |> conn.SelectAsync<Game>
            
            return { Games = games }
        }
    
    member this.randomGames () =
        task {
            let conn = dbContext.GetConnection()
           
            // language=sql
            let! randomGames =
                """
with row_count as (
    -- max(rowid) doesn't require a table scan like count(*)
    select max(rowid) as max_rowid from Play
),
random_play_loop(gameids, nextrowid, count) as (
    select
        -- We store the collected ids in gameids.
        -- This is required to prevent duplicate gameids.
        json('[]'),
        -- random() returns a random int64. At that size, radix bias should be minimal.
        -- rowid is 1-indexed.
        abs(random() % (select max_rowid from row_count)) + 1 as nextrowid,
        0
    union all
    select
        case
            when (
                select count(*)
                from Play
                -- Make sure that the rowid selected in the last iteration
                -- actually refers to an undeleted row.
                --
                -- A random rowid with retries is the best because:
                -- * using offset requires a table scan
                -- * the Id column is sparse because we haven't loaded all
                --   plays from BGG, which would require a lot of retries
                -- * rowid is periodically compacted during vacuum, decreasing
                --   the required retries
                -- * exact rowid search is always log(N)
                where Play.rowid = nextrowid
                    -- ensure that the given row doesn't have a game that we've
                    -- already seen
                    and Play.GameId not in (
                        select value from json_each(gameids)
                    )
                    -- Board games and expansions only, like the finder. Checked here rather than after the loop
                    -- so that skipped games don't leave the list short.
                    and (select ItemType from Game where Game.Id = Play.GameId) is not null
                    and Play.GameId <> @PrototypeId
            ) = 0 then
                gameids
            else
                json_insert(
                    gameids,
                    '$[#]',
                    -- We don't need to check for the already seen criterion
                    -- twice.
                    (select GameId from Play where Play.rowid = nextrowid)
                )
            end,
        abs(random() % (select max_rowid from row_count)) + 1,
        count + 1
    from random_play_loop
    where
        -- Terminate when we have enough games.
        json_array_length(gameids) < 10
        -- It's possible that there aren't enough games and we don't want an
        -- infinite loop if that happens.
        and count < 1000
),
-- Pull the IDs out of the JSON array in a CTE because that looks prettier.
random_game_id as (
    select value as GameId
    from json_each((
        select gameids
        from random_play_loop
        order by count desc
        limit 1
    ))
)
select Game.*
from random_game_id
join Game
    on Game.Id = random_game_id.GameId;
                """
                |> fun sql -> conn.QueryAsync<Game>(sql, {| PrototypeId = Game.UNPUBLISHED_PROTOTYPE_ID |})
            PreserveRecordFields<Game>
            
            return { Games = randomGames }
        }
        
    member this.mostPopularNowByPlayerCount (playerCount: int) =
        task {
            let conn = dbContext.GetConnection()
           
            // language=sql
            let! topGames =
                conn.QueryAsync<Game>(
                    """
WITH current_month AS (
    SELECT
        CAST(strftime('%Y', 'now') AS INTEGER) * 12 +
        CAST(strftime('%m', 'now') AS INTEGER) - 1 AS value
),
game_max_month AS (
    SELECT
        GameId,
        MAX(Month) AS Month
    FROM PlayAmountStats
    CROSS JOIN current_month
    WHERE PlayerCount = @PlayerCount
      AND Month IS NOT NULL
      AND Month > current_month.value - 12
      AND Month < current_month.value
    GROUP BY GameId
),
recent_avg AS (
    SELECT
        game_max_month.GameId,
        AVG(UniquePlayers) AS value,
        COUNT(*) AS month_count
    FROM game_max_month
    JOIN PlayAmountStats
      ON game_max_month.GameId = PlayAmountStats.GameId
    WHERE game_max_month.Month - 3 <= PlayAmountStats.Month
      AND PlayAmountStats.Month < game_max_month.Month
      AND PlayAmountStats.PlayerCount = @PlayerCount
    GROUP BY game_max_month.GameId
)
SELECT
    Game.Id,
    Game.Title,
    Game.YearPublished,
    CAST(recent_avg.value AS INTEGER) AS RecentMonthlyCount
FROM Game
JOIN recent_avg ON recent_avg.GameId = Game.Id
WHERE recent_avg.month_count = 3
  -- Board games and expansions only, like the finder
  AND Game.ItemType IS NOT NULL
  AND Game.Id <> @PrototypeId
ORDER BY recent_avg.value DESC
LIMIT 100
                    """,
                    {| PlayerCount = playerCount
                       PrototypeId = Game.UNPUBLISHED_PROTOTYPE_ID |})
            PreserveRecordFields<Game>
            
            return { Games = topGames }
        }
