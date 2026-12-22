module GameTime.Services.Internal.PlayStats

open System
open System.Collections.Generic
open System.Linq

open Dapper.FSharp.SQLite
open FSharp.Stats

open GameTime.Data
open GameTime.Data.Entities
open Microsoft.Data.Sqlite

type PlayAmountStatsDraft =
    { UniquePlayerIds: int Set
      MinutesPlayed: int
      PlayCount: int }
    
    member this.ToStats(gameId: int, month: int option, playerCount: int option) =
        { GameId = gameId
          Month = month
          PlayerCount = playerCount
          UniquePlayers = this.UniquePlayerIds.Count
          MinutesPlayed = this.MinutesPlayed
          PlayCount = this.PlayCount }

type GamePlayAmountTables =
    {
        Overall: PlayAmountStats option
        ByMonth: Map<int, PlayAmountStats>
        ByPlayerCount: Map<int, PlayAmountStats>
        ByPlayerCountAndMonth: Map<int * int, PlayAmountStats>
    }
    
let dateToMonth (date: DateOnly) =
    date.Year * 12 + date.Month - 1
    
let dayToMonth (day: int) =
    dateToMonth (DateOnly.FromDayNumber(day))
    
let monthToFirstDate (month: int) =
    let year = month / 12 |> int
    let month = month % 12 + 1
    DateOnly(year, month, 1)

/// Handles paginated play stats. fetchDay (DateOnly.DayNumber) is the day the plays were fetched, which the return
/// stats are measured from.
type MonthlyPlayStatsJob(gameId: int, fetchDay: int) =
    let mutable playerCountToDraft = Map.empty<int, PlayAmountStatsDraft>
    let mutable monthToDraft = Map.empty<int, PlayAmountStatsDraft>
    let mutable playerMonthToDraft = Map.empty<int * int, PlayAmountStatsDraft>
    let mutable overallDraft = None
    /// (player count, user) -> (first play day, last play day)
    let mutable userSpans = Map.empty<int * int, int * int>
    
    let updateDraft play draftOpt =
        match draftOpt with
        | Some draft ->
            let newUniquePlayers =
                match play.UserId with
                | Some userId -> Set.add userId draft.UniquePlayerIds
                | None -> draft.UniquePlayerIds
            
            Some { PlayCount = draft.PlayCount + 1
                   UniquePlayerIds = newUniquePlayers
                   MinutesPlayed = draft.MinutesPlayed + play.Length }
        | None ->
            Some { PlayCount = 1
                   UniquePlayerIds =
                      match play.UserId with
                      | Some id ->
                          Set.singleton id
                      | None -> Set.empty
                   MinutesPlayed = play.Length }
    member this.ProcessPlays (plays: Play seq) =
        for play in plays do
            let month =
                play.PlayedGregorianDay
                |> Option.map dayToMonth
                |> Option.defaultValue -1
                
            playerCountToDraft <-
                playerCountToDraft
                |> Map.change play.PlayerCount (updateDraft play)
                
            monthToDraft <-
                monthToDraft
                |> Map.change month (updateDraft play)
                
            playerMonthToDraft <-
                playerMonthToDraft
                |> Map.change (play.PlayerCount, month) (updateDraft play)
            
            overallDraft <- updateDraft play overallDraft

            // Same skips as the Migrate18 backfill
            match play.UserId, play.PlayedGregorianDay with
            | Some userId, Some day when day >= PlayerReturnStats.FIRST_VALID_DAY && day <= fetchDay ->
                userSpans <-
                    userSpans
                    |> Map.change (play.PlayerCount, userId) (function
                        | Some (first, last) -> Some (min first day, max last day)
                        | None -> Some (day, day))
            | _ -> ()
    
    member this.GetStats() =
        let overallStats =
            match overallDraft with
            | Some draft -> draft.ToStats(
                gameId = gameId,
                month = None,
                playerCount = None)
            | None ->
                { GameId = gameId
                  Month = None
                  PlayerCount = None
                  UniquePlayers = 0
                  MinutesPlayed = 0
                  PlayCount = 0 }
        let byMonthStats =
             monthToDraft
             |> Map.map (fun month draft -> draft.ToStats(gameId, Some month, None))
        let byPlayerCountStats =
             playerCountToDraft
             |> Map.map (fun playerCount draft -> draft.ToStats(gameId, None, Some playerCount))
        let byPlayerCountAndMonthStats =
             playerMonthToDraft
             |> Map.map (fun (playerCount, month) draft -> draft.ToStats(gameId, Some month, Some playerCount))
        
        Seq.concat [
            Seq.singleton overallStats
            byPlayerCountStats.Values
            byMonthStats.Values
            byPlayerCountAndMonthStats.Values
        ]

    /// One row per player count with any eligible users
    member this.GetReturnStats() =
        userSpans
        |> Seq.choose (fun (KeyValue ((playerCount, _), (first, last))) ->
            if first <= fetchDay - PlayerReturnStats.ELIGIBLE_DAYS then
                Some (playerCount, last >= first + PlayerReturnStats.RETURN_AFTER_DAYS)
            else
                None)
        |> Seq.groupBy fst
        |> Seq.map (fun (playerCount, users) ->
            { GameId = gameId
              PlayerCount = playerCount
              EligibleUsers = Seq.length users
              ReturnedUsers = users |> Seq.filter snd |> Seq.length })
        |> Seq.toList

let splitStats (stats: PlayAmountStats seq) =
    let mutable playerCountToStat = Map.empty<int, PlayAmountStats>
    let mutable monthToStat = Map.empty<int, PlayAmountStats>
    let mutable playerMonthToStat = Map.empty<int * int, PlayAmountStats>
    let mutable overallStat = None
    
    for stat in stats do
        match (stat.PlayerCount, stat.Month) with
        | Some c, Some m ->
            playerMonthToStat <-
                playerMonthToStat
                |> Map.add (c, m) stat
        | Some c, None ->
            playerCountToStat <-
                playerCountToStat
                |> Map.add c stat
        | None, Some m ->
            monthToStat <-
                monthToStat
                |> Map.add m stat
        | None, None ->
            overallStat <- Some stat

    { Overall = overallStat
      ByMonth = monthToStat
      ByPlayerCount = playerCountToStat
      ByPlayerCountAndMonth = playerMonthToStat }

type PlayForTimeStats =
    { PlayerCount: int
      Length: int }
    
[<CLIMutable>]
type PlayCountByPlayerCount =
    { Count: int64
      PlayerCount: int64 }

[<CLIMutable>]
type CachedGamePlayTimeStats =
    { ModifiedAt: DateTime
      PercentileTable: string seq seq
      Average: float }
 
type PlayTimePercentileTableJob
    (db: DbContext, id: int) =
    
    let mutable playsProcessed = 0
    
    let mutable playerCountToCurrentIndex = Array.empty<int>

    let mutable playerCountToTimes = Array.empty<float[]>
    
    let mutable average = 0.0
    
    static member Run (db: DbContext, id: int, gameModifiedDateTime) =
        task {
            let job = PlayTimePercentileTableJob(db, id)
            
            do! job.InitializeFromDb()
            
            while! job.FetchAndProcessPlayPage() do
                ()
            
            let percentileRows = job.CalculatePercentiles()
            
            let cacheEntry =
               { ModifiedAt = gameModifiedDateTime
                 PercentileTable = job.BuildTable(percentileRows)
                 Average = job.GetAverage() } 
            
            return (percentileRows, cacheEntry)
        }
    
    /// A game's stats by game ID: rebuilt when its plays are fetched, or when it's viewed after 30 days without one
    static member Cache: DbCache.CacheEntry<int, CachedGamePlayTimeStats> =
        { Key = fun id -> $"game-stats-{id}"
          Version = 2
          Ttl = Some(TimeSpan.FromDays 30.0) }
    
    member this.InitializeFromDb() =
        task {
            let! results =
                select {
                    for p in db.Play do
                    count "*" "Count"
                    where (p.GameId = id)
                    groupBy p.PlayerCount
                } |> db.GetConnection().SelectAsync<PlayCountByPlayerCount>
            PreserveRecordFields<PlayCountByPlayerCount>
            
            if results |> Seq.length > 0 then
                let playerCountToPlayCount =
                    results
                    |> Seq.map (fun row -> (row.PlayerCount, row.Count))
                    |> Map.ofSeq
                
                playerCountToCurrentIndex <- Array.create (int (playerCountToPlayCount.Keys.Max() + 1L)) 0
                
                playerCountToTimes <-
                    Array.init
                        (int (playerCountToPlayCount.Keys.Max() + 1L))
                        (fun i ->
                            let l = playerCountToPlayCount.GetValueOrDefault(i, 0)
                            Array.create (int l) 0.0)
        }
    
    member this.FetchAndProcessPlayPage () =
        task {
            use command = db.GetConnection().CreateCommand()
            command.CommandText <- "select PlayerCount, Length from Play where GameId = @Id"
            let _ = command.Parameters.Add(SqliteParameter("@Id", id))
            use reader = command.ExecuteReader()
            
            let mutable hasResult = reader.Read()
            
            while hasResult do
                let count = reader.GetInt32(0)
                let length = reader.GetInt32(1) |> float
                let index = playerCountToCurrentIndex[count]
                playerCountToTimes[count][index] <- length
                playerCountToCurrentIndex[count] <- index + 1
                
                // Cumulative average
                average <- (length + (float playsProcessed) * average) / ((float playsProcessed) + 1.0)
                playsProcessed <- playsProcessed + 1
                
                hasResult <- reader.Read()
                    
            return false
        }
    
    member this.GetAverage () = average
    
    member this.CalculatePercentiles () =
        let ps = [ 0.05..0.05..0.95 ]
        
        seq {
            // Row for each player count
            for playerCount, times in playerCountToTimes.Index() do
                Array.Sort(times)
                let playCount = times.Length
                if playCount > 0 then
                    let qs = Seq.map (fun p -> (p, Quantile.OfSorted.compute p times)) ps

                    for p, q in qs do
                        yield { GameId = id
                                PlayerCount = Some playerCount
                                Percentile = int (Math.Round(p * 100.0, 0))
                                PlayTime = int (Math.Round(q, 0)) }
        }
    
    member this.BuildTable (percentiles: PlayTimePercentile seq) =
        seq {
            // Header row
            yield
                seq {
                    yield "Players"
                    yield "Plays"

                    for p in [10..10..90] do
                        yield (sprintf "%d%%" p)
                }

            // Row for each player count
            let percentileRows =
                percentiles
                |> Seq.groupBy _.PlayerCount
                |> Seq.choose (fun (playerCountOpt, percentiles) ->
                    match playerCountOpt with
                    | Some p -> Some (p, percentiles)
                    | None -> None)
                |> Seq.sortBy fst

            for playerCount, percentileRow in percentileRows do
                yield
                    seq {
                        yield $"%d{playerCount}"
                        yield $"%d{playerCountToTimes[playerCount].Length}"

                        for q in percentileRow do
                            if q.Percentile % 10 = 0 then
                                yield $"%d{q.PlayTime}"
                    }
        }