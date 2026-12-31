namespace GameTime.Fetching

open System
open System.Threading.Channels
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Common

/// What's being fetched from BGG and what's waiting, each in the order it will be done
type FetchQueues =
    { /// Getting their info or plays now
      GamesInProgress: ActiveJob list
      GamesWaitingForInfo: ActiveJob list
      GamesWaitingForPlays: ActiveJob list
      /// BGG users whose collections were asked for, with whether each is being fetched now
      Collections: (string * bool) list
      /// The same, for users' latest plays
      UserPlays: (string * bool) list }

module FetchQueues =
    /// <param name="queued">the games queued but not started. A game's page queues it on every visit until its fetch
    /// starts, so repeats are left out, keeping the first place and the highest priority.</param>
    let create (queued: (int * FetchPriority) list) (jobs: ActiveJob list) collections userPlays =
        let waitingForPlays, inProgress = jobs |> List.partition (fun j -> j.Stage = WaitingForPlays)

        { GamesInProgress = inProgress
          GamesWaitingForInfo =
            queued
            |> List.groupBy fst
            |> List.map (fun (id, repeats) ->
                { Id = id; Priority = repeats |> List.map snd |> List.min; Stage = FetchingInfo })
          GamesWaitingForPlays = waitingForPlays
          Collections = collections
          UserPlays = userPlays }

type GameFetcherService(serviceProvider: IServiceProvider, logger: ILogger<GameFetcherService>, config: AppConfig) =
    inherit SupervisedService(logger)

    let fetcher = XmlFetcher(logger, config)
    let jobTracker = ActiveJobTracker()
    let playFetchQueue: (int * FetchPriority) Channel = Channel.CreateUnbounded()

    let gameInitializationProcessor =
        GameInitializationProcessor(
            serviceProvider = serviceProvider,
            logger = serviceProvider.GetRequiredService<ILogger<GameInitializationProcessor>>(),
            fetcher = fetcher,
            playFetchChannel = playFetchQueue.Writer,
            jobTracker = jobTracker
        )

    let playFetchProcessor =
        PlayFetchProcessor(
            download = (fun url priority -> fetcher.downloadXmlAsync(url, priority)),
            serviceProvider = serviceProvider,
            playJobChannel = playFetchQueue.Reader,
            jobTracker = jobTracker
        )
        
    let gameIdleProcessor =
        GameIdleProcessor(
            serviceProvider = serviceProvider,
            enqueue = (fun id kind ->
                FetchMetrics.gameQueuedByIdle ()
                gameInitializationProcessor.Enqueue(id, kind)),
            getActiveJobCount = jobTracker.GetJobCount,
            download = (fun url priority -> fetcher.downloadXmlAsync(url, priority))
        )

    let collectionFetchProcessor =
        CollectionFetchProcessor(
            fetcher = fetcher,
            logger = serviceProvider.GetRequiredService<ILogger<CollectionFetchProcessor>>(),
            enqueueGame = (fun id kind ->
                FetchMetrics.gameQueuedByCollection ()
                gameInitializationProcessor.Enqueue(id, kind)),
            serviceProvider = serviceProvider
        )

    let userPlaysFetchProcessor =
        UserPlaysFetchProcessor(
            fetcher = fetcher,
            logger = serviceProvider.GetRequiredService<ILogger<UserPlaysFetchProcessor>>(),
            enqueueGame = (fun id kind ->
                FetchMetrics.gameQueuedByUserPlays ()
                gameInitializationProcessor.Enqueue(id, kind)),
            serviceProvider = serviceProvider
        )

    do
        FetchMetrics.watchQueue "games" (fun () -> gameInitializationProcessor.QueueLength)
        FetchMetrics.watchQueue "plays" (fun () -> playFetchQueue.Reader.Count)
        FetchMetrics.watchQueue "collections" (fun () -> collectionFetchProcessor.QueueLength)
        FetchMetrics.watchQueue "user_plays" (fun () -> userPlaysFetchProcessor.QueueLength)

    /// <summary>
    /// queues a game to be fetched because its page was visited without the data to show
    /// </summary>
    /// <param name="id">the BGG game ID</param>
    member this.EnqueueFetch(id: int) =
        FetchMetrics.gameQueuedByPage ()
        gameInitializationProcessor.EnqueueFetch(id)

    /// <summary>
    /// queues a game to be fetched again because a visitor asked for that
    /// </summary>
    /// <param name="id">the BGG game ID</param>
    member this.EnqueueRefresh(id: int) =
        FetchMetrics.gameQueuedByRefresh ()
        gameInitializationProcessor.EnqueueFetch(id)

    /// <summary>
    /// queues a BGG user's owned games to be fetched into DbCache, unless that's already under way; the games GameTime
    /// doesn't have yet are then queued as background fetches
    /// </summary>
    /// <param name="username">a BGG username, as BggCollection.normalizeUsername returns it</param>
    member this.StartCollectionFetch(username: string) =
        if collectionFetchProcessor.Enqueue(username) then
            FetchMetrics.collectionMissed ()
        else
            FetchMetrics.collectionPending ()

    /// <summary>
    /// queues a BGG user's latest plays to be fetched into DbCache, unless that's already under way; the games in them
    /// that GameTime doesn't have yet are then queued as background fetches
    /// </summary>
    /// <param name="username">a BGG username, as BggCollection.normalizeUsername returns it</param>
    member this.StartUserPlaysFetch(username: string) =
        if userPlaysFetchProcessor.Enqueue(username) then
            FetchMetrics.userPlaysMissed ()
        else
            FetchMetrics.userPlaysPending ()

    /// <summary>
    /// checks the number of games processing ahead of the game given in the queue
    /// </summary>
    /// <param name="id">the BGG game ID</param>
    member this.GetJobOrder(id: int) = jobTracker.GetJobOrder(id)

    /// Lists what's being fetched and what's waiting
    member this.GetQueues() =
        FetchQueues.create
            (gameInitializationProcessor.GetQueued())
            (jobTracker.GetJobs())
            (collectionFetchProcessor.GetUsers())
            (userPlaysFetchProcessor.GetUsers())

    override this.Workers =
        [ "Game info fetcher", gameInitializationProcessor.Start
          "Play fetcher", playFetchProcessor.Start
          "Idle game picker", gameIdleProcessor.Start
          "Collection fetcher", collectionFetchProcessor.Start
          "User plays fetcher", userPlaysFetchProcessor.Start ]
