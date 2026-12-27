namespace GameTime.Services.Internal

open System
open System.Text.Json
open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes
open Dapper

/// A game's logged play times at one player count
type LoggedTimes =
    { PlayCount: int
      /// (percentile, minutes), by percentile
      Percentiles: (int * int) list }

/// Works out how fast a group plays from a few of its plays
module GroupSpeed =
    let private logit (percentile: float) = Math.Log(percentile / (100.0 - percentile))
    let private ofLogit (x: float) = 100.0 / (1.0 + Math.Exp(-x))

    /// How many games' worth of "typical" the estimate starts with. A play says little about the next one: across
    /// BGG users' logged plays of different games, paces correlate at only about 0.25. In a backtest predicting a
    /// user's next game, taking one play at face value did worse than assuming typical, and 3 was about the best weight
    /// at 1 to 8 games.
    [<Literal>]
    let TYPICAL_WEIGHT = 3.0

    /// <summary>
    /// the percentile a play's length falls at: roughly the share of logged plays that were shorter. None without any
    /// percentiles.
    /// </summary>
    let percentileOf (times: (int * int) list) (minutes: int) =
        let shorter = times |> List.filter (fun (_, t) -> t < minutes) |> List.tryLast
        let longer = times |> List.tryFind (fun (_, t) -> t > minutes)

        match times |> List.filter (fun (_, t) -> t = minutes), shorter, longer with
        // People log round numbers, so one length often spans many percentiles. The middle doesn't favor either end.
        | (first, _) :: _ as tied, _, _ -> Some(float (first + fst (List.last tied)) / 2.0)
        | [], Some(p1, t1), Some(p2, t2) ->
            Some(float p1 + float (p2 - p1) * float (minutes - t1) / float (t2 - t1))
        // Past either end of what's stored, the middle of what's left
        | [], None, Some(p, _) -> Some(float p / 2.0)
        | [], Some(p, _), None -> Some(float (p + 100) / 2.0)
        | [], None, None -> None

    /// <summary>
    /// the group's percentile, from (game ID, percentile) for each play. Repeat plays of a game are averaged into one,
    /// since they say more about that game than about others.
    /// </summary>
    let estimate (plays: (int * float) list) =
        match plays with
        | [] -> None
        | _ ->
            let games =
                plays
                |> List.groupBy fst
                |> List.map (fun (_, ps) -> ps |> List.averageBy (snd >> logit))

            Some(ofLogit (List.sum games / (float games.Length + TYPICAL_WEIGHT)))

    /// <summary>
    /// the closest of some percentiles to this one, on the scale that estimates are averaged on
    /// </summary>
    let nearest (percentileOfItem: 'T -> int) (items: 'T list) (percentile: float) =
        items |> List.minBy (fun item -> abs (logit (float (percentileOfItem item)) - logit percentile))

[<CLIMutable>]
type SpeedGame =
    { Id: int
      Title: string
      YearPublished: int option }

[<CLIMutable>]
type LoggedTimeRow =
    { GameId: int
      PlayerCount: int
      Percentile: int
      PlayTime: int
      PlayCount: int }

type GroupSpeedQuery(dbContext: DbContext) =
    static member MAX_MATCHES = 10

    /// Games with enough logged plays to compare against whose titles contain the text, most rated first. Accents,
    /// punctuation and case don't matter; text without letters or digits finds nothing.
    member this.SearchGames(text: string) =
        task {
            let folded = TitleFolding.fold text

            if folded = "" then
                return []
            else

            let connection = dbContext.GetConnection()
            connection.CreateFunction(
                "fold_title",
                Func<string, string>(fun title -> if isNull title then null else TitleFolding.fold title),
                isDeterministic = true)

            // language=sql
            let! games =
                connection.QueryAsync<SpeedGame>(
                    $"""
SELECT g.Id, g.Title, g.YearPublished
FROM (
    SELECT Id, Title, YearPublished
    FROM Game
    WHERE instr(fold_title(Title), @Folded) > 0
      AND UpdateFinishedAt IS NOT NULL
      -- Board games and expansions only, like the finder
      AND ItemType IS NOT NULL
      AND Id <> {Game.UNPUBLISHED_PROTOTYPE_ID}
    -- An exact title first, so a short one isn't buried under longer titles that contain it
    ORDER BY fold_title(Title) = @Folded DESC, UsersRated DESC
    -- No limit, but having one makes SQLite sort before checking play counts below. That check is slow, and a short
    -- search matches thousands of titles, so it should stop once there are enough. SQL doesn't promise that the order
    -- carries through, but SQLite keeps it, and an ORDER BY outside would check every match again.
    LIMIT -1
) g
WHERE EXISTS (
    SELECT 1 FROM PlayAmountStats s
    WHERE s.GameId = g.Id AND s.Month IS NULL AND s.PlayerCount > 0 AND s.PlayCount >= @MinPlays)
LIMIT @Max
                    """,
                    {| Folded = folded
                       MinPlays = GameFinderQuery.MIN_PLAYS
                       Max = GroupSpeedQuery.MAX_MATCHES |})
            PreserveRecordFields<SpeedGame>

            return Seq.toList games
        }

    /// Titles by game ID, leaving out games that aren't loaded
    member this.GetGames(ids: int list) =
        task {
            // language=sql
            let! games =
                dbContext.GetConnection().QueryAsync<SpeedGame>(
                    """
SELECT Id, Title, YearPublished
FROM Game
WHERE Id IN (SELECT value FROM json_each(@Ids)) AND Title IS NOT NULL
                    """,
                    {| Ids = JsonSerializer.Serialize(List.toArray ids) |})
            PreserveRecordFields<SpeedGame>

            return games |> Seq.map (fun g -> g.Id, g) |> Map.ofSeq
        }

    /// The IDs GameTime has an entry for, loaded or not
    member this.GetKnownIds(ids: int list) =
        task {
            // language=sql
            let! known =
                dbContext.GetConnection().QueryAsync<int>(
                    "SELECT Id FROM Game WHERE Id IN (SELECT value FROM json_each(@Ids))",
                    {| Ids = JsonSerializer.Serialize(List.toArray ids) |})

            return Set.ofSeq known
        }

    /// The (game ID, player count) pairs with enough logged plays to compare against
    member this.GetComparableCounts(ids: int list) =
        task {
            // language=sql
            let! rows =
                dbContext.GetConnection().QueryAsync<LoggedTimeRow>(
                    """
SELECT GameId, PlayerCount, PlayCount
FROM PlayAmountStats
WHERE GameId IN (SELECT value FROM json_each(@Ids))
  AND Month IS NULL AND PlayerCount > 0 AND PlayCount >= @MinPlays
                    """,
                    {| Ids = JsonSerializer.Serialize(List.toArray ids); MinPlays = GameFinderQuery.MIN_PLAYS |})
            PreserveRecordFields<LoggedTimeRow>

            return rows |> Seq.map (fun r -> r.GameId, r.PlayerCount) |> Set.ofSeq
        }

    /// Logged times by game ID and player count, for every count of these games
    member this.GetLoggedTimes(ids: int list) =
        task {
            // language=sql
            let! rows =
                dbContext.GetConnection().QueryAsync<LoggedTimeRow>(
                    """
SELECT p.GameId, p.PlayerCount, p.Percentile, p.PlayTime, s.PlayCount
FROM PlayTimePercentile p
JOIN PlayAmountStats s ON s.GameId = p.GameId AND s.PlayerCount = p.PlayerCount AND s.Month IS NULL
WHERE p.GameId IN (SELECT value FROM json_each(@Ids))
ORDER BY p.Percentile
                    """,
                    {| Ids = JsonSerializer.Serialize(List.toArray ids) |})
            PreserveRecordFields<LoggedTimeRow>

            return
                rows
                |> Seq.groupBy (fun r -> r.GameId, r.PlayerCount)
                |> Seq.map (fun (key, rs) ->
                    let rs = Seq.toList rs
                    key,
                    { PlayCount = rs.Head.PlayCount
                      Percentiles = rs |> List.map (fun r -> r.Percentile, r.PlayTime) })
                |> Map.ofSeq
        }
