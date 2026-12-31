namespace GameTime.Fetching

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Xml.Linq

open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching.PlayStats
open GameTime.Fetching.XmlUtils
open Microsoft.Extensions.DependencyInjection

open Dapper
open Dapper.FSharp.SQLite

type private PlayStatus =
    /// playsRead counts BGG's plays, with or without a length; duplicatePlayCount only the stored ones, with a length
    | FetchNextPage of playsRead: int * duplicatePlayCount: int64
    | FetchDone
    
type private ParsedPlay =
    { GameTitle: string option
      Play: Play }

type PlayFetchProcessor(
    download: string -> FetchPriority -> Task<XDocument>,
    serviceProvider: IServiceProvider,
    playJobChannel: ChannelReader<int * FetchPriority>,
    jobTracker: ActiveJobTracker
    ) =
    let getPagePlayCount (xmlDoc: XDocument) =
        xmlDoc.Descendants("plays")
        |> Seq.collect _.Descendants("play")
        |> Seq.length

    let getPlayTotal (xmlDoc: XDocument) =
        xmlDoc.Descendants("plays")
        |> Seq.tryHead
        |> Option.map _.Attribute(XName.Get("total")).Value
        |> Option.map int
        |> Option.defaultValue 0

    let extractDataFromXml (doc: XDocument) =
        doc.Descendants("plays")
        |> Seq.collect _.Descendants("play")
        |> Seq.collect (fun play ->
            let id = attrInt "." "id" play
            
            let gameTitle = attrStr "item" "name" play
            
            let gameId =
                attrInt "item" "objectid" play
                |> Option.get
            
            let userIdOpt = attrInt "." "userid" play

            let time =
                play
                |> attrInt "." "length"
                |> Option.defaultValue 0

            let day =
                play
                |> attrStr "." "date"
                |> Option.bind (fun str ->
                    match DateOnly.TryParse(str) with
                    | true, date -> Some date.DayNumber
                    | false, _ -> None)
                
            let playerCountOpt =
                play.Descendants(XName.Get("players"))
                |> Seq.tryHead
                |> Option.map (fun players -> players.Descendants(XName.Get("player")) |> Seq.length)

            let playerCount = playerCountOpt |> Option.defaultValue 0

            match (id, time) with
            | None, _
            | _, 0 -> Seq.empty
            | Some validId, validTime ->
                Seq.singleton {
                    GameTitle = gameTitle
                    Play = {
                        Id = validId
                        GameId = gameId
                        UserId = userIdOpt
                        Length = validTime
                        PlayerCount = playerCount
                        PlayedGregorianDay = day
                    }
                })
        
    let rec fetchPlayPage (id: int) (priority: FetchPriority) (page: int) =
        task {
            let url = $"https://boardgamegeek.com/xmlapi2/plays?id=%d{id}&page=%d{page}"
    
            return! download url priority
        }
    
    /// Whether every play the game had was stored at some point, so that meeting stored plays means the rest are too.
    /// UpdateVersion is only set when a fetch finishes, and starting another one leaves it.
    let hasFinishedBefore (db: DbContext) (id: int) =
        task {
            let! version =
                db.GetConnection().ExecuteScalarAsync<Nullable<int>>(
                    "select UpdateVersion from Game where Id = @id",
                    {| id = id |})

            return version.HasValue
        }

    let writePlayPage (db: DbContext) (id: int) (xmlDoc: XDocument) (prevStatus: PlayStatus) =
        task {
            let pagePlayCount = getPagePlayCount xmlDoc
            
            if pagePlayCount = 0 then
                return FetchDone
            else
                let parsedPlays = extractDataFromXml xmlDoc
                
                let title =
                    match Seq.tryHead parsedPlays with
                    | Some { GameTitle = Some t } -> Some t
                    | _ -> None
                    
                let total = getPlayTotal xmlDoc
                
                let! _ =
                    db.GetConnection().ExecuteAsync(
                        """
                        update Game
                        set FetchedPlays = FetchedPlays + @pagePlayCount,
                            TotalPlays = @total,
                            UpdateTouchedAt = @now,
                            UpdateStartedAt = coalesce(UpdateStartedAt, @now),
                            Title = coalesce(@title, Title)
                        where id = @id
                        """,
                        {| id = id
                           pagePlayCount = pagePlayCount
                           total = total
                           now = DateTime.Now
                           title = title |})
            
                let plays =
                    parsedPlays
                    |> Seq.map _.Play
                    |> Seq.toList
            
                let playsReadBefore, duplicatesBefore =
                    match prevStatus with
                    | FetchNextPage(playsRead, duplicates) -> playsRead, duplicates
                    | FetchDone -> 0, 0L

                let mutable duplicateCount = duplicatesBefore

                if List.length plays > 0 then
                    let newIds = plays |> Seq.map _.Id |> List.ofSeq
                    let! overlapResult =
                        select {
                            for p in db.Play do
                                count "*" "Value"
                                where (p.GameId = id)
                                andWhere (isIn p.Id newIds)
                        } |> db.GetConnection().SelectAsync<{| Value: int64 |}>
                    
                    let pageDupCount =
                        overlapResult
                        |> Seq.tryHead
                        |> Option.map _.Value
                        |> Option.defaultValue 0L
                    
                    duplicateCount <- duplicateCount + pageDupCount
                    
                    let! _ =
                        insert {
                            into db.Play
                            values plays
                        } |> db.GetConnection().InsertOrReplaceAsync

                    ()
            
                // Plays logged since the first page push the rest back, repeating some, but they raise the total as much
                let playsRead = playsReadBefore + pagePlayCount

                if playsRead >= total then
                    return FetchDone
                else
                    return FetchNextPage(playsRead, duplicateCount)
        }
        
    
    let finalizePlays (db: DbContext) (id: int) =
        task {
            let mutable notDone = true
            let mutable currentOffset = 0
            let statsJob = MonthlyPlayStatsJob(id, DateOnly.FromDateTime(DateTime.Now).DayNumber)
            
            while notDone do
                let! plays =
                    select {
                        for p in db.Play do
                            where (p.GameId = id)
                            take currentOffset 1000
                    }
                    |> db.GetConnection().SelectAsync<Play>
                    
                let playsFound = plays |> Seq.length
                
                if playsFound = 0 then
                    notDone <- false
                else
                    statsJob.ProcessPlays(plays)
                    currentOffset <- currentOffset + playsFound
            
            let stats = statsJob.GetStats()
            
            if Seq.length stats > 0 then
                let! _ =
                    delete {
                        for s in db.PlayAmountStats do
                        where (s.GameId = id)
                    } |> db.GetConnection().DeleteAsync
                let! _ =
                    insert {
                        into db.PlayAmountStats
                        values (Seq.toList stats)
                    } |> db.GetConnection().InsertOrReplaceAsync
                ()

            let returnStats = statsJob.GetReturnStats()
            let! _ =
                delete {
                    for s in db.PlayerReturnStats do
                    where (s.GameId = id)
                } |> db.GetConnection().DeleteAsync
            if not (List.isEmpty returnStats) then
                let! _ =
                    insert {
                        into db.PlayerReturnStats
                        values returnStats
                    } |> db.GetConnection().InsertAsync
                ()
            
            let now = DateTime.Now
            
            let! percentileRows, playTimePercentileTable = PlayTimePercentileTableJob.Run(db, id, now)
            do! DbCache.set db PlayTimePercentileTableJob.Cache id playTimePercentileTable
            
            if Seq.length percentileRows > 0 then
                let! _ =
                    delete {
                        for s in db.PlayTimePercentile do
                        where (s.GameId = id)
                    } |> db.GetConnection().DeleteAsync
                let! _ =
                    insert {
                        into db.PlayTimePercentile
                        values (Seq.toList percentileRows)
                    } |> db.GetConnection().InsertOrReplaceAsync
                ()
                
            let! _ =
                db.GetConnection().ExecuteAsync(
                    """
                    update Game
                    set UpdateTouchedAt = @now,
                        UpdateStartedAt = coalesce(UpdateStartedAt, @now),
                        UpdateFinishedAt = @now,
                        UpdateVersion = @version,
                        FetchAttempts = 0
                    where id = @id
                    """,
                    {| now = now
                       id = id
                       // Stamped only here, once everything is fetched, so a fetch that dies partway gets retried
                       version = Game.CURRENT_VERSION |})
            ()
        }
        
    member this.Start (stoppingToken: CancellationToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                try
                    let! id, priority = playJobChannel.ReadAsync(stoppingToken)
                    jobTracker.SetStage(id, FetchingPlays)

                    // Fresh scope per job so nothing resolved here outlives the job
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()
                    
                    let finalize () =
                        DbError.retryWhileLocked stoppingToken (fun () -> finalizePlays dbContext id)

                    // BGG counts pages from 1, and answers page 0 with page 1's plays
                    let mutable page = 1
                    let mutable status = FetchNextPage(0, 0L)
                    
                    try
                        let! canStopEarly = hasFinishedBefore dbContext id

                        while (not stoppingToken.IsCancellationRequested && status <> FetchDone) do
                            let! playXml = fetchPlayPage id priority page

                            // Failing here would mean fetching all of the game's plays from BGG again
                            let prevStatus = status
                            let! newStatus =
                                DbError.retryWhileLocked stoppingToken (fun () ->
                                    writePlayPage dbContext id playXml prevStatus)
                            page <- page + 1
                            status <- newStatus
                            
                            match status with
                            | FetchDone ->
                                do! finalize ()
                            | FetchNextPage(_, duplicates) when canStopEarly && duplicates > 1000 ->
                                status <- FetchDone
                                do! finalize ()
                            | _ -> ()
                    finally
                        // If there's a failure, we don't want the system to think the job's still active
                        jobTracker.CloseJob(id) |> ignore
                    ()
                with
                | :? OperationCanceledException -> ()
        }

