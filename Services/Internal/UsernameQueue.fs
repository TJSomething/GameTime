namespace GameTime.Services.Internal

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// <summary>
/// fetches something for one BGG user at a time, in the order they were asked for
/// </summary>
/// <param name="what">what's fetched, for the log</param>
type UsernameQueue(what: string, logger: ILogger, fetch: string -> Task<unit>, onFailed: unit -> unit) =
    let queue: string Channel = Channel.CreateUnbounded()
    /// Users queued or being fetched, so a page polling for one doesn't queue it again. BGG usernames aren't
    /// case-sensitive.
    let pending = HashSet<string>(StringComparer.OrdinalIgnoreCase)

    /// A failed fetch is logged rather than stopping the loop: the page asks again on its next poll
    let tryFetch (username: string) =
        task {
            try
                do! fetch username
            with ex ->
                onFailed ()
                logger.LogError(ex, "Error fetching {Username}'s {What}", username, what)
        }

    member this.Start(stoppingToken: CancellationToken) =
        task {
            while not stoppingToken.IsCancellationRequested do
                try
                    let! username = queue.Reader.ReadAsync(stoppingToken)
                    do! tryFetch username
                    lock pending (fun () -> pending.Remove(username) |> ignore)
                with :? OperationCanceledException ->
                    ()
        }

    /// <summary>
    /// queues a user, unless they're already queued or being fetched; false if they were
    /// </summary>
    /// <param name="username">a BGG username, as BggCollection.normalizeUsername returns it</param>
    member this.Enqueue(username: string) =
        if lock pending (fun () -> pending.Add(username)) then
            queue.Writer.TryWrite(username)
        else
            false

    /// The number of users queued but not started
    member this.Length = queue.Reader.Count
