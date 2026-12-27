namespace GameTime.Services.Internal

open System
open System.Collections.Generic
open System.Text.Json

open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Data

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
    let fetchCollection (username: string) =
        task {
            let! xml = fetcher.downloadXmlAsync(BggCollection.url username, FetchPriority.UserRequested)
            let collection = BggCollection.parse username xml
            FetchMetrics.collectionFetched collection.Found

            // Fresh scope per collection so nothing resolved here outlives it
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            do! DbCache.set dbContext BggCollection.Cache username collection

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

    let queue = UsernameQueue("collection", logger, fetchCollection, FetchMetrics.collectionFailed)

    member this.Start = queue.Start

    /// <summary>
    /// queues a collection to be fetched, unless it's already queued or being fetched; false if it was
    /// </summary>
    /// <param name="username">a BGG username, as BggCollection.normalizeUsername returns it</param>
    member this.Enqueue(username: string) = queue.Enqueue(username)

    /// The number of collections queued but not started
    member this.QueueLength = queue.Length
