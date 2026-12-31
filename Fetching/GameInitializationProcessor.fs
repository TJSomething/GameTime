namespace GameTime.Fetching

open System
open System.Collections.Generic
open System.Data
open System.Threading
open System.Threading.Channels
open System.Xml.Linq
open System.Xml.XPath

open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching.XmlUtils

open Dapper
open Dapper.FSharp.SQLite

type FetchKind =
    /// Refetch the game's BGG info, votes, expansion links, XML and every play, then recalculate its stats
    | Full
    /// Refetch only the game's BGG info, votes, expansion links and XML, leaving plays and stats alone
    | InfoOnly

type GameInitializationProcessor
    (
        fetcher: XmlFetcher,
        logger: ILogger,
        playFetchChannel: ChannelWriter<int * FetchPriority>,
        jobTracker: ActiveJobTracker,
        serviceProvider: IServiceProvider
    ) =
    let jobQueue = ListableQueue<int * FetchKind * FetchPriority>()

    /// Counts a fetch as it starts, so one that fails still counts toward Game.MAX_FETCH_ATTEMPTS
    let countFetchAttempt (db: DbContext) (id: int) =
        task {
            let! _ =
                db.GetConnection().ExecuteAsync(
                    "update Game set FetchAttempts = FetchAttempts + 1 where Id = @id",
                    {| id = id |})
            ()
        }

    let initializeJob (db: DbContext) (id: int) =
        task {
            let! gameResult =
                select {
                    for g in db.Game do
                        where (g.Id = id)
                }
                |> db.GetConnection().SelectAsync<Game>

            match Seq.tryHead gameResult with
            | None ->
                let! _ =
                    insert {
                        into db.Game
                        value
                            { Id = id
                              AddedAt = DateTime.Now
                              Title = None
                              FetchedPlays = 0
                              TotalPlays = 0
                              UpdateFinishedAt = None
                              UpdateTouchedAt = DateTime.Now
                              UpdateStartedAt = None
                              YearPublished = None
                              BoxMinPlayTime = None
                              BoxPlayTime = None
                              BoxMaxPlayTime = None
                              BoxMinPlayers = None
                              BoxMaxPlayers = None
                              UsersRated = None
                              AverageRating = None
                              BayesAverageRating = None
                              StdDevRating = None
                              Owned = None
                              NumWeights = None
                              AverageWeight = None
                              ItemType = None
                              // Set once the fetch finishes, so a fetch that dies partway gets retried
                              UpdateVersion = None
                              FetchAttempts = 1 }
                    }
                    |> db.GetConnection().InsertAsync

                return ()
            | Some _ ->
                let! _ =
                    update {
                        for g in db.Game do
                            setColumn g.UpdateStartedAt (Some DateTime.Now)
                            setColumn g.UpdateFinishedAt None
                            setColumn g.UpdateTouchedAt DateTime.Now
                            setColumn g.FetchedPlays 0
                            setColumn g.TotalPlays 0
                            where (g.Id = id)
                    }
                    |> db.GetConnection().UpdateAsync

                do! countFetchAttempt db id
                return ()
        }

    /// <summary>
    /// fetches the BGG info of up to THING_BATCH_SIZE games in one request, returning each game's item element by ID;
    /// a game BGG won't return (a video game, a deleted entry) has none
    /// </summary>
    let fetchGames (ids: int list) (priority: FetchPriority) =
        task {
            let idList = ids |> List.map string |> String.concat ","
            let url = $"https://boardgamegeek.com/xmlapi2/thing?id={idList}&type=boardgame,boardgameexpansion&stats=1"

            let! xml = fetcher.downloadXmlAsync(url, priority)
            let items = Dictionary<int, XElement>()

            if not (isNull xml.Root) then
                for item in xml.Root.Elements(XName.Get "item") do
                    match attrInt "." "id" item with
                    | Some id -> items[id] <- item
                    | None -> ()

            return items
        }
    
    /// Paths are relative to the game's item element, which is null when BGG didn't return the game: every value is
    /// then None, as when a single-game response came back empty
    let writeGameInfo (db: DbContext) (txn: IDbTransaction) (id: int) (item: XElement) =
        task {
            let conn = db.GetConnection()
            let itemType = attrStr "." "type" item
            let name = attrStr "name[@value]" "value" item
            let year = attrInt "yearpublished[@value]" "value" item
            let minPlayers = attrInt "minplayers[@value]" "value" item
            let maxPlayers = attrInt "maxplayers[@value]" "value" item
            let playTime = attrInt "playingtime[@value]" "value" item
            let minPlayTime = attrInt "minplaytime[@value]" "value" item
            let maxPlayTime = attrInt "maxplaytime[@value]" "value" item
            let usersRated = attrInt "statistics/ratings/usersrated[@value]" "value" item
            let average = attrDouble "statistics/ratings/average[@value]" "value" item
            let bayesAverage = attrDouble "statistics/ratings/bayesaverage[@value]" "value" item
            let stdDev = attrDouble "statistics/ratings/stddev[@value]" "value" item
            let owned = attrInt "statistics/ratings/owned[@value]" "value" item
            let numWeights = attrInt "statistics/ratings/numweights[@value]" "value" item
            let averageWeight = attrDouble "statistics/ratings/averageweight[@value]" "value" item

            // BGG sends no name for items it won't return, and the play fetch fills the title from plays, so keep that
            let! _ =
                conn.ExecuteAsync(
                    """
                    update Game
                    set Title = coalesce(@title, Title),
                        ItemType = @itemType,
                        YearPublished = @year,
                        BoxPlayTime = @playTime,
                        BoxMinPlayTime = @minPlayTime,
                        BoxMaxPlayTime = @maxPlayTime,
                        BoxMinPlayers = @minPlayers,
                        BoxMaxPlayers = @maxPlayers,
                        UsersRated = @usersRated,
                        AverageRating = @average,
                        BayesAverageRating = @bayesAverage,
                        StdDevRating = @stdDev,
                        Owned = @owned,
                        NumWeights = @numWeights,
                        AverageWeight = @averageWeight
                    where Id = @id
                    """,
                    {| id = id
                       title = name
                       itemType = itemType
                       year = year
                       playTime = playTime
                       minPlayTime = minPlayTime
                       maxPlayTime = maxPlayTime
                       minPlayers = minPlayers
                       maxPlayers = maxPlayers
                       usersRated = usersRated
                       average = average
                       bayesAverage = bayesAverage
                       stdDev = stdDev
                       owned = owned
                       numWeights = numWeights
                       averageWeight = averageWeight |},
                    txn)
            ()
        }
    
    let getPlayerCountVotes (id: int) (item: XElement) =
        item
        |> Option.ofObj
        |?> _.XPathSelectElements("poll[@name=\"suggested_numplayers\"]/results")
        |> Option.toList
        |> Seq.concat
        |> Seq.collect (fun elem ->
            let playerCount = attrInt "." "numplayers" elem
            let best = attrInt "result[@value=\"Best\"]" "numvotes" elem
            let recommended = attrInt "result[@value=\"Recommended\"]" "numvotes" elem
            let notRecommended = attrInt "result[@value=\"Not Recommended\"]" "numvotes" elem
            
            match best, recommended, notRecommended with
            | Some b, Some r, Some n ->
                [{ GameId = id
                   PlayerCount = playerCount
                   Best = b
                   Recommended = r
                   NotRecommended = n }]
            | _ -> [])
        
    /// Replaces the game's votes, clearing them when BGG sent none so stale or duplicate rows can't outlive a refetch
    let replacePlayerCountVotes (db: DbContext) (txn: IDbTransaction) (id: int) (votes: PlayerCountVote list) =
        task {
            let conn = db.GetConnection()
            let! _ =
                delete {
                    for v in db.PlayerCountVote do
                    where (v.GameId = id)
                } |> fun q -> conn.DeleteAsync(q, txn)
            if not votes.IsEmpty then
                let! _ =
                    insert {
                        into db.PlayerCountVote
                        values votes
                    }
                    |> fun q -> conn.InsertAsync(q, txn)
                ()
        }

    /// Writes the game's fetched BGG info, votes, expansion links and XML in one transaction, so a failure leaves none
    /// half done
    let writeGameInfoAndVotes (db: DbContext) (id: int) (item: XElement) (stampVersion: bool) =
        task {
            let votes = getPlayerCountVotes id item |> Seq.toList
            let conn = db.GetConnection()
            use txn = conn.BeginTransaction()
            do! writeGameInfo db txn id item
            do! replacePlayerCountVotes db txn id votes
            do! ExpansionLinks.replaceBaseGames db txn id (ExpansionLinks.getBaseGameIds item)
            do! GameXml.replace db txn id item
            if stampVersion then
                let! _ =
                    update {
                        for g in db.Game do
                            setColumn g.UpdateVersion (Some Game.CURRENT_VERSION)
                            setColumn g.FetchAttempts 0
                            where (g.Id = id)
                    }
                    |> fun q -> conn.UpdateAsync(q, txn)
                ()
            txn.Commit()
        }

    /// Takes up to count more jobs that are already queued, without waiting for any
    let takeQueued count =
        let rec loop n acc =
            if n = 0 then
                List.rev acc
            else
                match jobQueue.TryRead() with
                | Some job -> loop (n - 1) (job :: acc)
                | None -> List.rev acc

        loop count []

    /// Starts the job's game ahead of its batched fetch: false if the game is already in progress, or if starting it
    /// failed, which closes it again
    let tryStartJob (dbContext: DbContext) (id: int, kind: FetchKind, priority: FetchPriority) =
        task {
            if not (jobTracker.StartJob(id, priority)) then
                return false
            else
                try
                    match kind with
                    | Full ->
                        logger.LogInformation("Fetching game #{Game}", id)
                        do! initializeJob dbContext id
                    | InfoOnly ->
                        logger.LogInformation("Fetching info for game #{Game}", id)
                        do! countFetchAttempt dbContext id

                    return true
                with ex ->
                    jobTracker.CloseJob(id) |> ignore
                    logger.LogError(ex, "Error starting the fetch of game {Game}", id)
                    return false
        }

    /// The number of games queued but not started
    member this.QueueLength = jobQueue.Count

    /// The games queued but not started, first to last, with the priority they were queued with. A game can be in it
    /// more than once.
    member this.GetQueued() =
        jobQueue.ToArray() |> Array.map (fun (id, _, priority) -> id, priority) |> Array.toList

    /// BGG's thing API takes at most this many IDs per request
    static member THING_BATCH_SIZE = 20

    member this.Start(stoppingToken: CancellationToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                try
                    // Wait for one job, then take whatever else is already queued, so a backlog shares requests while
                    // a lone job goes out at once
                    let! first = jobQueue.ReadAsync(stoppingToken)
                    let queued = first :: takeQueued (GameInitializationProcessor.THING_BATCH_SIZE - 1)

                    // Fresh scope per batch so nothing resolved here outlives it
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

                    // Skips games already in progress, including a game queued twice in this batch
                    let mutable started = []

                    for job in queued do
                        let! ok = tryStartJob dbContext job
                        if ok then started <- job :: started

                    // Back in queue order, which the play fetches and logs follow
                    let started = List.rev started

                    if not started.IsEmpty then
                        let ids = started |> List.map (fun (id, _, _) -> id)
                        // A visitor's game shouldn't wait behind background work because of what it's batched with
                        let batchPriority = started |> List.map (fun (_, _, p) -> p) |> List.min

                        let! items =
                            task {
                                try
                                    return! fetchGames ids batchPriority
                                with ex ->
                                    for id in ids do
                                        jobTracker.CloseJob(id) |> ignore

                                    return raise (Exception($"Error in fetching games {ids}", ex))
                            }

                        if List.length started > 1 then
                            logger.LogInformation("Fetched info for {Count} games in one request", List.length started)

                        // By index because looping over the list itself gives warning FS3511 in Release builds
                        for i in 0 .. started.Length - 1 do
                            let id, kind, priority = started[i]

                            let item =
                                match items.TryGetValue(id) with
                                | true, item -> item
                                | false, _ -> null

                            match kind with
                            | Full ->
                                let! written =
                                    task {
                                        try
                                            // The play fetch stamps the version once it finishes
                                            do! writeGameInfoAndVotes dbContext id item false
                                            return true
                                        with ex ->
                                            jobTracker.CloseJob(id) |> ignore
                                            logger.LogError(ex, "Error in fetching game {Game}", id)
                                            return false
                                    }

                                if written then
                                    jobTracker.SetStage(id, WaitingForPlays)
                                    do! playFetchChannel.WriteAsync((id, priority), stoppingToken)
                            | InfoOnly ->
                                try
                                    try
                                        do! writeGameInfoAndVotes dbContext id item true
                                    with ex ->
                                        logger.LogError(ex, "Error in fetching info for game {Game}", id)
                                finally
                                    jobTracker.CloseJob(id) |> ignore
                with :? OperationCanceledException ->
                    ()
        }

    /// <summary>
    /// queues a game the idle processor picked, behind anything a visitor asked for
    /// </summary>
    member this.Enqueue(id: int, kind: FetchKind) =
        jobQueue.Enqueue((id, kind, FetchPriority.Background))

    /// <summary>
    /// queues a full fetch of a game a visitor asked for, whose BGG requests go before background ones
    /// </summary>
    member this.EnqueueFetch(id: int) =
        jobQueue.Enqueue((id, Full, FetchPriority.UserRequested))
