namespace GameTime.Services.Internal

open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Channels

open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Data
open GameTime.Data.DbCache

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// <summary>
/// fetches BGG users' owned games into DbCache, one collection at a time, and queues the games GameTime doesn't have
/// yet as background fetches
/// </summary>
type CollectionFetchProcessor
    (
        fetcher: XmlFetcher,
        logger: ILogger,
        enqueueGame: int -> FetchKind -> unit,
        serviceProvider: IServiceProvider
    ) =
    let queue: string Channel = Channel.CreateUnbounded()
    /// Cache keys of the collections queued or being fetched, so a finder polling for one doesn't queue it again
    let pending = HashSet<string>()

    let fetchCollection (username: string) =
        task {
            let! xml = fetcher.downloadXmlAsync(BggCollection.url username, FetchPriority.UserRequested)
            let collection = BggCollection.parse username xml

            // Fresh scope per collection so nothing resolved here outlives it
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            do!
                addToCache
                    dbContext
                    (BggCollection.cacheKey username)
                    BggCollection.CACHE_VERSION
                    (Some BggCollection.CACHE_TTL)
                    collection

            if collection.GameIds.Length > 0 then
                // language=sql
                let! known =
                    dbContext.GetConnection().QueryAsync<int>(
                        "SELECT Id FROM Game WHERE Id IN (SELECT value FROM json_each(@Ids))",
                        {| Ids = JsonSerializer.Serialize(collection.GameIds) |})
                let known = HashSet<int>(known)
                let missing = collection.GameIds |> Array.filter (known.Contains >> not)

                for id in missing do
                    enqueueGame id Full

                logger.LogInformation(
                    "Fetched {Username}'s collection: {Count} games, {Missing} queued",
                    username, collection.GameIds.Length, missing.Length)
            else
                logger.LogInformation(
                    "Fetched {Username}'s collection: found {Found}, no games", username, collection.Found)
        }

    /// A failed fetch is logged rather than stopping the loop: the finder asks again on its next poll
    let tryFetchCollection (username: string) =
        task {
            try
                do! fetchCollection username
            with ex ->
                logger.LogError(ex, "Error fetching {Username}'s collection", username)
        }

    member this.Start(stoppingToken: CancellationToken) =
        task {
            while not stoppingToken.IsCancellationRequested do
                try
                    let! username = queue.Reader.ReadAsync(stoppingToken)
                    do! tryFetchCollection username
                    lock pending (fun () -> pending.Remove(BggCollection.cacheKey username) |> ignore)
                with :? OperationCanceledException ->
                    ()
        }

    /// <summary>
    /// queues a collection to be fetched, unless it's already queued or being fetched
    /// </summary>
    /// <param name="username">a BGG username, as BggCollection.normalizeUsername returns it</param>
    member this.Enqueue(username: string) =
        if lock pending (fun () -> pending.Add(BggCollection.cacheKey username)) then
            queue.Writer.TryWrite(username) |> ignore
