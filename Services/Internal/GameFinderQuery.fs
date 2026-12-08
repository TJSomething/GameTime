namespace GameTime.Services.Internal

open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes
open Dapper

[<CLIMutable>]
type GameFinderResult =
    { Id: int
      Title: string
      YearPublished: int option
      /// Minutes at the requested percentile for the requested player count
      PlayTime: int
      /// Logged plays at the requested player count
      PlayCount: int
      Best: int option
      Recommended: int option
      NotRecommended: int option
      AverageWeight: double option
      BayesAverageRating: double option }

type GameFinderQuery(dbContext: DbContext) =
    /// Percentiles exist even for a single logged play, so require a minimum sample before trusting them
    static member MIN_PLAYS = 20
    static member MAX_RESULTS = 100

    member this.Search(playerCount: int, percentile: int, minTime: int, maxTime: int) =
        task {
            let conn = dbContext.GetConnection()

            // language=sql
            let! results =
                conn.QueryAsync<GameFinderResult>(
                    """
SELECT
    g.Id,
    g.Title,
    g.YearPublished,
    ptp.PlayTime,
    pas.PlayCount,
    v.Best,
    v.Recommended,
    v.NotRecommended,
    g.AverageWeight,
    g.BayesAverageRating
FROM PlayTimePercentile ptp
JOIN Game g ON g.Id = ptp.GameId
JOIN PlayAmountStats pas
  ON pas.GameId = g.Id
 AND pas.Month IS NULL
 AND pas.PlayerCount = @PlayerCount
-- Votes may contain duplicate rows per player count; take the one with the most votes
LEFT JOIN PlayerCountVote v ON v.rowid = (
    SELECT rowid FROM PlayerCountVote
    WHERE GameId = g.Id AND PlayerCount = @PlayerCount
    ORDER BY Best + Recommended + NotRecommended DESC
    LIMIT 1)
WHERE ptp.PlayerCount = @PlayerCount
  AND ptp.Percentile = @Percentile
  AND ptp.PlayTime BETWEEN @MinTime AND @MaxTime
  AND g.Title IS NOT NULL
  AND g.UpdateFinishedAt IS NOT NULL
  AND pas.PlayCount >= @MinPlays
  -- Logged plays outside the box range are usually variants or mistakes, and the vote poll doesn't cover them
  AND (g.BoxMinPlayers IS NULL OR g.BoxMinPlayers = 0 OR g.BoxMinPlayers <= @PlayerCount)
  AND (g.BoxMaxPlayers IS NULL OR g.BoxMaxPlayers = 0 OR g.BoxMaxPlayers >= @PlayerCount)
  -- Drop games the community says not to play at this count
  AND (v.GameId IS NULL OR v.Best + v.Recommended >= v.NotRecommended)
ORDER BY g.BayesAverageRating DESC
LIMIT @MaxResults
                    """,
                    {| PlayerCount = playerCount
                       Percentile = percentile
                       MinTime = minTime
                       MaxTime = maxTime
                       MinPlays = GameFinderQuery.MIN_PLAYS
                       MaxResults = GameFinderQuery.MAX_RESULTS |})
            PreserveRecordFields<GameFinderResult>

            return results |> Seq.toList
        }
