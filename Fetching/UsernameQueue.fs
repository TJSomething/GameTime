namespace GameTime.Fetching

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// <summary>
/// fetches something for one BGG user at a time, in the order they were asked for
/// </summary>
/// <param name="what">what's fetched, for the log</param>
type UsernameQueue(what: string, logger: ILogger, fetch: string -> Task<unit>, onFailed: unit -> unit) =
    let queue = ListableQueue<string>()
    let mutable current: string option = None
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
                    let! username = queue.ReadAsync(stoppingToken)
                    current <- Some username
                    do! tryFetch username
                    current <- None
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
            queue.Enqueue(username)
            true
        else
            false

    /// The number of users queued but not started
    member this.Length = queue.Count

    /// The user being fetched, if any, then those waiting, each with whether they're the one being fetched
    member this.GetUsers() =
        // The queue goes first, or a user taken from it in between would be in neither
        let waiting = queue.ToArray() |> Array.toList
        let fetching = current

        [ match fetching with
          | Some username -> username, true
          | None -> ()
          for username in waiting do
              if Some username <> fetching then username, false ]
