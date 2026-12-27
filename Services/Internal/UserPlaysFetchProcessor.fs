namespace GameTime.Services.Internal

open System
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

open GameTime.Data

/// <summary>
/// fetches BGG users' latest plays into DbCache, one user at a time, and queues the games in them that GameTime doesn't
/// have yet as background fetches
/// </summary>
type UserPlaysFetchProcessor
    (
        fetcher: XmlFetcher,
        logger: ILogger,
        enqueueGame: int -> FetchKind -> unit,
        serviceProvider: IServiceProvider
    ) =
    let fetchPlays (username: string) =
        task {
            let! plays =
                BggUserPlays.fetch (fun url -> fetcher.downloadXmlAsync(url, FetchPriority.UserRequested)) username
            FetchMetrics.userPlaysFetched plays.Found

            // Fresh scope per user so nothing resolved here outlives it
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            do! DbCache.set dbContext BggUserPlays.Cache username plays

            let ids = plays.Plays |> Array.map _.GameId |> Array.distinct |> Array.toList
            let! known = GroupSpeedQuery(dbContext).GetKnownIds(ids)
            let missing = ids |> List.filter (known.Contains >> not)

            for id in missing do
                enqueueGame id Full

            logger.LogInformation(
                "Fetched {Username}'s plays: found {Found}, {Count} of {Read} usable, {Missing} games queued",
                username, plays.Found, plays.Plays.Length, plays.Read, missing.Length)
        }

    let queue = UsernameQueue("plays", logger, fetchPlays, FetchMetrics.userPlaysFailed)

    member this.Start = queue.Start
    member this.Enqueue(username: string) = queue.Enqueue(username)
    member this.QueueLength = queue.Length
