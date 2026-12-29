namespace GameTime.Finder

open System.Text.Json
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
      /// Distinct users who logged a play at the requested player count, all-time
      UniquePlayers: int
      /// Monthly distinct users at the requested player count, summed over the 12 complete months before the game's
      /// plays were last fetched. A user active in several months counts once per month.
      RecentPlayers: int
      /// The part of RecentPlayers from the last 3 of those months
      LatestPlayers: int
      Best: int option
      Recommended: int option
      NotRecommended: int option
      /// Users whose first play at this count was at least a year before the fetch (PlayerReturnStats)
      ReturnEligibleUsers: int option
      /// Of those, users who played at this count again at least 6 months after their first play
      ReturnedUsers: int option
      AverageWeight: double option
      BayesAverageRating: double option
      /// The expansion that makes the requested player count possible, when the game's own box doesn't cover it. Votes
      /// are the expansion's if the game has none at this count.
      ExpansionId: int option
      ExpansionTitle: string option }

type GameFinderSort =
    /// Most monthly players at this player count over the last year of fetched plays
    | Popular
    /// Monthly players over the last 3 months of fetched plays, relative to the 9 months before
    | Trending
    /// Most distinct users ever playing at this player count; favors games that have been out longer
    | PopularAllTime
    /// BGG Bayesian rating; unrated games (null or 0) follow, by recent popularity
    | Rating
    /// Share of Best/Recommended votes at this player count, smoothed so a handful of votes can't top the list
    | Fit
    /// Share of players back at least 6 months after their first play at this count, smoothed toward the average
    | Replayable
    /// Shortest estimated time first
    | Shortest

type GameFinderSearch =
    { PlayerCount: int
      /// Which percentile of logged play times to go by
      Percentile: int
      MinTime: int
      MaxTime: int
      Sort: GameFinderSort
      IncludeExpansions: bool }

    /// What the finder shows before anything is changed. FinderCacheService keeps its results ready.
    static member Default =
        { PlayerCount = 4
          Percentile = 50
          MinTime = 30
          MaxTime = 90
          Sort = Popular
          IncludeExpansions = true }

/// Finder results as they're cached
[<CLIMutable>]
type GameFinderReport = { Results: GameFinderResult array }

type GameFinderQuery(dbContext: DbContext) =
    // Fixed clauses only: ORDER BY can't be parameterized, so never build this from user input
    static let orderBy =
        function
        | Popular -> "RecentPlayers DESC, pas.UniquePlayers DESC"
        // Dividing by 3 scales the earlier 9 months to the latest 3. Adding 20 players to both sides keeps games going
        // from a player or two to a handful off the top. New releases have few earlier players, so they rank high.
        | Trending ->
            "(LatestPlayers + 20.0) / ((RecentPlayers - LatestPlayers) / 3.0 + 20.0) DESC, \
             RecentPlayers DESC"
        | PopularAllTime -> "pas.UniquePlayers DESC"
        | Rating -> "COALESCE(g.BayesAverageRating, 0) = 0, g.BayesAverageRating DESC, RecentPlayers DESC"
        | Fit ->
            "COALESCE(v.GameId, ev.GameId) IS NULL, \
             (COALESCE(v.Best, ev.Best) + 0.5 * COALESCE(v.Recommended, ev.Recommended)) \
             / (COALESCE(v.Best + v.Recommended + v.NotRecommended, ev.Best + ev.Recommended + ev.NotRecommended) + 10.0) DESC, \
             RecentPlayers DESC"
        // 0.2 is the share across all games and counts (0.17 to 0.24 by count). The prior of 100 users keeps games
        // with a handful of users off the top; games with none eligible yet, like new releases, sit at the average.
        | Replayable ->
            "(COALESCE(r.ReturnedUsers, 0) + 100 * 0.2) / (COALESCE(r.EligibleUsers, 0) + 100.0) DESC, \
             RecentPlayers DESC"
        | Shortest -> "ptp.PlayTime ASC, RecentPlayers DESC"

    /// Month number (see PlayStats.dateToMonth) of the game's last completed fetch. Plays are only as fresh as that
    /// fetch, so the recent window ends there rather than at today, which would undercount games not refetched lately.
    // language=sql
    static let fetchedMonth =
        "(CAST(strftime('%Y', g.UpdateFinishedAt) AS INTEGER) * 12 + CAST(strftime('%m', g.UpdateFinishedAt) AS INTEGER) - 1)"

    /// Whether a Game row's own box covers the player count; BGG gives 0 for unknown
    // language=sql
    static let boxCovers (game: string) =
        $"((COALESCE({game}.BoxMinPlayers, 0) = 0 OR {game}.BoxMinPlayers <= @PlayerCount) \
           AND (COALESCE({game}.BoxMaxPlayers, 0) = 0 OR {game}.BoxMaxPlayers >= @PlayerCount))"

    /// Months in the recent popularity window
    static member RECENT_MONTHS = 12

    /// Months at the end of the recent window that Trending compares with the rest of it. Its score assumes 3 of 12.
    static member LATEST_MONTHS = 3

    /// Percentiles exist even for a single logged play, so require a minimum sample before trusting them
    static member MIN_PLAYS = 20
    static member MAX_RESULTS = 100

    /// <summary>
    /// counts the games of a collection that GameTime hasn't finished fetching, so the finder can't show them yet
    /// </summary>
    member this.CountNotLoaded(gameIds: int array) =
        // language=sql
        dbContext.GetConnection().ExecuteScalarAsync<int>(
            """
SELECT COUNT(*)
FROM json_each(@Ids) j
WHERE NOT EXISTS (SELECT 1 FROM Game g WHERE g.Id = j.value AND g.UpdateFinishedAt IS NOT NULL)
            """,
            {| Ids = JsonSerializer.Serialize(gameIds) |})

    /// <param name="collectionIds">when given, only these games: a user's collection</param>
    member this.Search(search: GameFinderSearch, collectionIds: int array option) =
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
      AND (@CollectionIds IS NULL OR GameId IN (SELECT value FROM json_each(@CollectionIds)))
    ORDER BY GameId),
-- Votes may contain duplicate rows per player count; keep the one with the most votes. SQLite takes bare columns
-- from the row that supplied MAX(). One contiguous range of the Migrate14 index, instead of a lookup per game.
votes AS MATERIALIZED (
    SELECT GameId, Best, Recommended, NotRecommended, MAX(Best + Recommended + NotRecommended)
    FROM PlayerCountVote
    WHERE PlayerCount = @PlayerCount
    GROUP BY GameId)
SELECT
    g.Id,
    g.Title,
    g.YearPublished,
    ptp.PlayTime,
    pas.PlayCount,
    pas.UniquePlayers,
    -- Index-only range scan on the Migrate14 index; the month of the fetch itself is partial, so it's excluded
    (SELECT COALESCE(SUM(m.UniquePlayers), 0)
     FROM PlayAmountStats m
     WHERE m.GameId = g.Id
       AND m.PlayerCount = @PlayerCount
       AND m.Month >= {fetchedMonth} - @RecentMonths
       AND m.Month < {fetchedMonth}) AS RecentPlayers,
    (SELECT COALESCE(SUM(m.UniquePlayers), 0)
     FROM PlayAmountStats m
     WHERE m.GameId = g.Id
       AND m.PlayerCount = @PlayerCount
       AND m.Month >= {fetchedMonth} - @LatestMonths
       AND m.Month < {fetchedMonth}) AS LatestPlayers,
    COALESCE(v.Best, ev.Best) AS Best,
    COALESCE(v.Recommended, ev.Recommended) AS Recommended,
    COALESCE(v.NotRecommended, ev.NotRecommended) AS NotRecommended,
    r.EligibleUsers AS ReturnEligibleUsers,
    r.ReturnedUsers,
    g.AverageWeight,
    g.BayesAverageRating,
    x.Id AS ExpansionId,
    x.Title AS ExpansionTitle
FROM candidates ptp
-- CROSS JOIN pins SQLite's join order: filter on the covering play stats index (Migrate14) before
-- paying for Game row lookups, since most time-range matches lack enough plays
CROSS JOIN PlayAmountStats pas
  ON pas.GameId = ptp.GameId
 AND pas.Month IS NULL
 AND pas.PlayerCount = @PlayerCount
CROSS JOIN Game g ON g.Id = ptp.GameId
LEFT JOIN votes v ON v.GameId = g.Id
-- A primary key lookup; candidates arrive in GameId order, so these walk the player count's range of the Migrate18
-- table in order. As a materialized CTE like votes, SQLite got no automatic index for it and scanned it in full for
-- every candidate (0.2s became 13s).
LEFT JOIN PlayerReturnStats r ON r.PlayerCount = @PlayerCount AND r.GameId = g.Id
-- Plays with an expansion are mostly logged on the base game, so a base game also counts at the player counts its
-- expansions add. This is the most owned expansion that covers the count, since BGG gives some promo cards a wide player
-- range too. It's only looked up when the box doesn't cover the count, and must have a stated maximum. In a collection,
-- it has to be owned as well.
LEFT JOIN Game x ON x.Id = CASE WHEN g.ItemType = 'boardgame' AND NOT {boxCovers "g"} THEN (
    SELECT e.Id
    FROM GameExpansion l
    CROSS JOIN Game e ON e.Id = l.ExpansionId
    WHERE l.GameId = g.Id
      AND e.Title IS NOT NULL
      AND e.BoxMaxPlayers > 0
      AND {boxCovers "e"}
      AND (@CollectionIds IS NULL OR e.Id IN (SELECT value FROM json_each(@CollectionIds)))
    ORDER BY COALESCE(e.Owned, 0) DESC, e.Id
    LIMIT 1) END
LEFT JOIN votes ev ON ev.GameId = x.Id
WHERE g.Title IS NOT NULL
  AND g.UpdateFinishedAt IS NOT NULL
  -- Board games and expansions only: BGG returned no such item for video games and deleted entries
  AND g.ItemType IS NOT NULL
  AND (@IncludeExpansions OR g.ItemType = 'boardgame')
  -- BGG's "Unpublished Prototype" isn't a game
  AND g.Id <> {Game.UNPUBLISHED_PROTOTYPE_ID}
  AND pas.PlayCount >= @MinPlays
  -- Logged plays that neither the box nor an expansion covers are usually variants or mistakes
  AND ({boxCovers "g"} OR x.Id IS NOT NULL)
  -- Drop games the community says not to play at this count. An expansion's own votes don't count against its base game.
  AND (v.GameId IS NULL OR v.Best + v.Recommended >= v.NotRecommended)
ORDER BY {orderBy search.Sort}
LIMIT @MaxResults
                    """,
                    {| PlayerCount = search.PlayerCount
                       Percentile = search.Percentile
                       MinTime = search.MinTime
                       MaxTime = search.MaxTime
                       MinPlays = GameFinderQuery.MIN_PLAYS
                       RecentMonths = GameFinderQuery.RECENT_MONTHS
                       LatestMonths = GameFinderQuery.LATEST_MONTHS
                       MaxResults = GameFinderQuery.MAX_RESULTS
                       IncludeExpansions = search.IncludeExpansions
                       // A JSON array, or null for no collection filter
                       CollectionIds =
                           match collectionIds with
                           | Some ids -> JsonSerializer.Serialize(ids)
                           | None -> null |})
            PreserveRecordFields<GameFinderResult>

            return results |> Seq.toList
        }
