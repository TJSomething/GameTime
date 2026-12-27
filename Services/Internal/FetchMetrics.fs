namespace GameTime.Services.Internal

open System.Net.Http
open System.Runtime.ExceptionServices
open Prometheus

/// <summary>
/// what makes GameTime fetch from BGG, to spot bots by the work they cause. Labels only take a few known values:
/// each new one is another time series, so never use usernames, game IDs, addresses or user agents.
/// </summary>
module FetchMetrics =
    let private counter (name: string) (help: string) (labels: string list) (startAtZero: string list list) =
        let counter = Metrics.CreateCounter(name, help, List.toArray labels)
        // Without a zero to start from, Prometheus can't see the first increase
        for values in startAtZero do
            counter.WithLabels(List.toArray values) |> ignore
        counter

    let private gamesQueued =
        counter
            "gametime_game_fetches_queued_total"
            "Game fetches queued, by what asked for them"
            [ "source" ]
            [ [ "game_page" ]; [ "refresh" ]; [ "collection" ]; [ "user_plays" ]; [ "idle" ] ]

    let private collectionLookups =
        counter
            "gametime_collection_lookups_total"
            "Finder searches filtered by a collection: cached, missed (which queues a fetch) or pending (already queued)"
            [ "result" ]
            [ [ "cached" ]; [ "missed" ]; [ "pending" ] ]

    let private collectionFetches =
        counter
            "gametime_collection_fetches_total"
            "Collections fetched from BGG; not_found means BGG has no such user"
            [ "result" ]
            [ [ "found" ]; [ "not_found" ]; [ "failed" ] ]

    let private userPlaysLookups =
        counter
            "gametime_user_plays_lookups_total"
            "Group speed look-ups of a user's plays: cached, missed (which queues a fetch) or pending (already queued)"
            [ "result" ]
            [ [ "cached" ]; [ "missed" ]; [ "pending" ] ]

    let private userPlaysFetches =
        counter
            "gametime_user_plays_fetches_total"
            "Users' plays fetched from BGG; not_found means BGG has no such user"
            [ "result" ]
            [ [ "found" ]; [ "not_found" ]; [ "failed" ] ]

    let private bggRequests =
        counter
            "gametime_bgg_requests_total"
            "Requests to BGG by priority and HTTP status, or error if there was no response"
            [ "priority"; "status" ]
            [ for priority in [ "user"; "background" ] do
                  for status in [ "200"; "202"; "429"; "error" ] do
                      [ priority; status ] ]

    let private jobsWaiting =
        Metrics.CreateGauge("gametime_jobs_waiting", "Jobs queued but not started", [| "queue" |])

    let gameQueuedByPage () = gamesQueued.WithLabels("game_page").Inc()
    let gameQueuedByRefresh () = gamesQueued.WithLabels("refresh").Inc()
    let gameQueuedByCollection () = gamesQueued.WithLabels("collection").Inc()
    let gameQueuedByUserPlays () = gamesQueued.WithLabels("user_plays").Inc()
    let gameQueuedByIdle () = gamesQueued.WithLabels("idle").Inc()

    let collectionCached () = collectionLookups.WithLabels("cached").Inc()
    let collectionMissed () = collectionLookups.WithLabels("missed").Inc()
    let collectionPending () = collectionLookups.WithLabels("pending").Inc()

    let collectionFetched (found: bool) =
        collectionFetches.WithLabels(if found then "found" else "not_found").Inc()
    let collectionFailed () = collectionFetches.WithLabels("failed").Inc()

    let userPlaysCached () = userPlaysLookups.WithLabels("cached").Inc()
    let userPlaysMissed () = userPlaysLookups.WithLabels("missed").Inc()
    let userPlaysPending () = userPlaysLookups.WithLabels("pending").Inc()

    let userPlaysFetched (found: bool) =
        userPlaysFetches.WithLabels(if found then "found" else "not_found").Inc()
    let userPlaysFailed () = userPlaysFetches.WithLabels("failed").Inc()

    /// Reads the queue's length whenever the metrics are collected
    let watchQueue (name: string) (getLength: unit -> int) =
        Metrics.DefaultRegistry.AddBeforeCollectCallback(fun () ->
            jobsWaiting.WithLabels(name).Set(float (getLength ())))

    /// Makes a GET request to BGG and counts how it went
    let getFromBgg (client: HttpClient) (url: string) (isUserRequested: bool) =
        task {
            let count (status: string) =
                bggRequests.WithLabels((if isUserRequested then "user" else "background"), status).Inc()

            try
                let! response = client.GetAsync(url)
                count (string (int response.StatusCode))
                return response
            with ex ->
                count "error"
                ExceptionDispatchInfo.Throw ex
                return Unchecked.defaultof<_>
        }
