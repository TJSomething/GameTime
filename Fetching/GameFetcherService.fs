namespace GameTime.Fetching

open System
open System.Threading.Channels
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Common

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

    override this.Workers =
        [ "Game info fetcher", gameInitializationProcessor.Start
          "Play fetcher", playFetchProcessor.Start
          "Idle game picker", gameIdleProcessor.Start
          "Collection fetcher", collectionFetchProcessor.Start
          "User plays fetcher", userPlaysFetchProcessor.Start ]
