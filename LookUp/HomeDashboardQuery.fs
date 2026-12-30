namespace GameTime.LookUp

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
           
            let! ids = RandomGames.pickByPlays dbContext 10 true
            let! games = conn.QueryAsync<Game>("select * from Game where Id in @Ids", {| Ids = ids |})
            PreserveRecordFields<Game>
            
            // In the order they were picked, since the query returns them by Id
            return { Games = games |> Seq.sortBy (fun g -> List.findIndex ((=) g.Id) ids) |> Seq.toList }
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
