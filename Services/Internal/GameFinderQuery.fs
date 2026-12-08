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
      /// Distinct users who logged a play at the requested player count
      UniquePlayers: int
      Best: int option
      Recommended: int option
      NotRecommended: int option
      AverageWeight: double option
      BayesAverageRating: double option }

type GameFinderSort =
    /// Most distinct users playing at this player count
    | Popular
    /// BGG Bayesian rating; unrated games (null or 0) follow, by popularity
    | Rating
    /// Share of Best/Recommended votes at this player count, smoothed so a handful of votes can't top the list
    | Fit
    /// Shortest estimated time first
    | Shortest

type GameFinderQuery(dbContext: DbContext) =
    // Fixed clauses only: ORDER BY can't be parameterized, so never build this from user input
    static let orderBy =
        function
        | Popular -> "pas.UniquePlayers DESC"
        | Rating -> "COALESCE(g.BayesAverageRating, 0) = 0, g.BayesAverageRating DESC, pas.UniquePlayers DESC"
        | Fit ->
            "v.GameId IS NULL, \
             (v.Best + 0.5 * v.Recommended) / (v.Best + v.Recommended + v.NotRecommended + 10.0) DESC, \
             pas.UniquePlayers DESC"
        | Shortest -> "ptp.PlayTime ASC, pas.UniquePlayers DESC"

    /// Percentiles exist even for a single logged play, so require a minimum sample before trusting them
    static member MIN_PLAYS = 20
    static member MAX_RESULTS = 100

    member this.Search(playerCount: int, percentile: int, minTime: int, maxTime: int, sort: GameFinderSort) =
        task {
            let conn = dbContext.GetConnection()

            // language=sql
            let! results =
                conn.QueryAsync<GameFinderResult>(
                    $"""
-- Visit candidates in GameId order: the lookups below are keyed by GameId, so this turns random page
-- reads into mostly sequential ones (about a third fewer reads; each uncached read costs volume IOPS)
WITH candidates AS MATERIALIZED (
    SELECT GameId, PlayTime
    FROM PlayTimePercentile
    WHERE PlayerCount = @PlayerCount
      AND Percentile = @Percentile
      AND PlayTime BETWEEN @MinTime AND @MaxTime
    ORDER BY GameId)
SELECT
    g.Id,
    g.Title,
    g.YearPublished,
    ptp.PlayTime,
    pas.PlayCount,
    pas.UniquePlayers,
    v.Best,
    v.Recommended,
    v.NotRecommended,
    g.AverageWeight,
    g.BayesAverageRating
FROM candidates ptp
-- CROSS JOIN pins SQLite's join order: filter on the covering play stats index (Migrate13) before
-- paying for Game row lookups, since most time-range matches lack enough plays
CROSS JOIN PlayAmountStats pas
  ON pas.GameId = ptp.GameId
 AND pas.Month IS NULL
 AND pas.PlayerCount = @PlayerCount
CROSS JOIN Game g ON g.Id = ptp.GameId
-- Votes may contain duplicate rows per player count; take the one with the most votes
LEFT JOIN PlayerCountVote v ON v.rowid = (
    SELECT rowid FROM PlayerCountVote
    WHERE GameId = g.Id AND PlayerCount = @PlayerCount
    ORDER BY Best + Recommended + NotRecommended DESC
    LIMIT 1)
WHERE g.Title IS NOT NULL
  AND g.UpdateFinishedAt IS NOT NULL
  AND pas.PlayCount >= @MinPlays
  -- Logged plays outside the box range are usually variants or mistakes, and the vote poll doesn't cover them
  AND (g.BoxMinPlayers IS NULL OR g.BoxMinPlayers = 0 OR g.BoxMinPlayers <= @PlayerCount)
  AND (g.BoxMaxPlayers IS NULL OR g.BoxMaxPlayers = 0 OR g.BoxMaxPlayers >= @PlayerCount)
  -- Drop games the community says not to play at this count
  AND (v.GameId IS NULL OR v.Best + v.Recommended >= v.NotRecommended)
ORDER BY {orderBy sort}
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
