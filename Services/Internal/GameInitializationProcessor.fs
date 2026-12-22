namespace GameTime.Services.Internal

open System
open System.Data
open System.Threading
open System.Threading.Channels
open System.Xml.Linq
open System.Xml.XPath

open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Data
open GameTime.Data.Entities
open GameTime.XmlUtils

open Dapper
open Dapper.FSharp.SQLite

type FetchKind =
    /// Refetch the game's BGG info, votes and every play, then recalculate its stats
    | Full
    /// Refetch only the game's BGG info and votes, leaving plays and stats alone
    | InfoOnly

type GameInitializationProcessor
    (
        fetcher: XmlFetcher,
        logger: ILogger,
        playFetchChannel: ChannelWriter<int * FetchPriority>,
        jobTracker: ActiveJobTracker,
        serviceProvider: IServiceProvider
    ) =
    let jobQueue: (int * FetchKind * FetchPriority) Channel = Channel.CreateUnbounded()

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

    let rec fetchGame (id: int) (priority: FetchPriority) =
        task {
            let url = $"https://boardgamegeek.com/xmlapi2/thing?id=%d{id}&type=boardgame,boardgameexpansion&stats=1"

            return! fetcher.downloadXmlAsync(url, priority)
        }
    
    let writeGameInfo (db: DbContext) (txn: IDbTransaction) (id: int) (xmlDoc: XDocument) =
        task {
            let conn = db.GetConnection()
            let itemType = attrStr "//items/item" "type" xmlDoc
            let name = attrStr "//items/item/name[@value]" "value" xmlDoc
            let year = attrInt "//items/item/yearpublished[@value]" "value" xmlDoc
            let minPlayers = attrInt "//items/item/minplayers[@value]" "value" xmlDoc
            let maxPlayers = attrInt "//items/item/maxplayers[@value]" "value" xmlDoc
            let playTime = attrInt "//items/item/playingtime[@value]" "value" xmlDoc
            let minPlayTime = attrInt "//items/item/minplaytime[@value]" "value" xmlDoc
            let maxPlayTime = attrInt "//items/item/maxplaytime[@value]" "value" xmlDoc
            let usersRated = attrInt "//items/item/statistics/ratings/usersrated[@value]" "value" xmlDoc
            let average = attrDouble "//items/item/statistics/ratings/average[@value]" "value" xmlDoc
            let bayesAverage = attrDouble "//items/item/statistics/ratings/bayesaverage[@value]" "value" xmlDoc
            let stdDev = attrDouble "//items/item/statistics/ratings/stddev[@value]" "value" xmlDoc
            let owned = attrInt "//items/item/statistics/ratings/owned[@value]" "value" xmlDoc
            let numWeights = attrInt "//items/item/statistics/ratings/numweights[@value]" "value" xmlDoc
            let averageWeight = attrDouble "//items/item/statistics/ratings/averageweight[@value]" "value" xmlDoc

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
    
    let getPlayerCountVotes (id: int) (xmlDoc: XDocument) =
        xmlDoc
        |> Option.ofObj
        |?> _.XPathSelectElements("//items/item/poll[@name=\"suggested_numplayers\"]/results")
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

    /// Fetches the game's BGG info and votes and writes them in one transaction, so a failure leaves neither half done
    let refreshGameInfo (db: DbContext) (id: int) (priority: FetchPriority) (stampVersion: bool) =
        task {
            let! gameXml = fetchGame id priority
            let votes = getPlayerCountVotes id gameXml |> Seq.toList
            let conn = db.GetConnection()
            use txn = conn.BeginTransaction()
            do! writeGameInfo db txn id gameXml
            do! replacePlayerCountVotes db txn id votes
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
    
    member this.Start(stoppingToken: CancellationToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                try
                    let! id, kind, priority = jobQueue.Reader.ReadAsync(stoppingToken)

                    // Fresh scope per job so nothing resolved here outlives the job
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

                    if jobTracker.StartJob(id) then
                        match kind with
                        | Full ->
                            try
                                logger.LogInformation("Fetching game #{Game}", id)
                                do! initializeJob dbContext id
                                // The play fetch stamps the version once it finishes
                                do! refreshGameInfo dbContext id priority false
                            with ex ->
                                jobTracker.CloseJob(id) |> ignore
                                raise (Exception($"Error in fetching game {id}", ex))

                            do! playFetchChannel.WriteAsync((id, priority), stoppingToken)
                        | InfoOnly ->
                            try
                                try
                                    logger.LogInformation("Fetching info for game #{Game}", id)
                                    do! countFetchAttempt dbContext id
                                    do! refreshGameInfo dbContext id priority true
                                with ex ->
                                    raise (Exception($"Error in fetching info for game {id}", ex))
                            finally
                                jobTracker.CloseJob(id) |> ignore
                    else
                        ()

                    ()
                with :? OperationCanceledException ->
                    ()
        }

    /// <summary>
    /// queues a game the idle processor picked, behind anything a visitor asked for
    /// </summary>
    member this.Enqueue(id: int, kind: FetchKind) =
        jobQueue.Writer.TryWrite((id, kind, FetchPriority.Background)) |> ignore

    /// <summary>
    /// queues a full fetch of a game a visitor asked for, whose BGG requests go before background ones
    /// </summary>
    member this.EnqueueFetch(id: int) =
        jobQueue.Writer.TryWrite((id, Full, FetchPriority.UserRequested)) |> ignore
