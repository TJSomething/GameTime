namespace GameTime.Services

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

module Supervisor =
    let MIN_RESTART_DELAY = TimeSpan.FromSeconds 1.0
    let MAX_RESTART_DELAY = TimeSpan.FromSeconds 15.0
    /// A worker that ran for this long before failing starts over from the shortest delay
    let HEALTHY_AFTER = TimeSpan.FromMinutes 1.0

    /// <summary>
    /// runs a worker until the server stops, restarting it whenever it fails, with a growing delay between failures in
    /// quick succession
    /// </summary>
    let supervise (logger: ILogger) (name: string) (work: CancellationToken -> Task<unit>) (stoppingToken: CancellationToken) =
        task {
            // SQLite's async methods really block, so without this the worker would hold up the server's start
            do! Task.Yield()

            let mutable restartDelay = MIN_RESTART_DELAY

            while not stoppingToken.IsCancellationRequested do
                let elapsed = Stopwatch.StartNew()

                try
                    do! work stoppingToken
                with
                | _ when stoppingToken.IsCancellationRequested -> ()
                | ex ->
                    if elapsed.Elapsed >= HEALTHY_AFTER then
                        restartDelay <- MIN_RESTART_DELAY

                    logger.LogError(ex, "{Worker} failed, restarting in {Seconds} seconds", name, restartDelay.TotalSeconds)

                    // Cancelled only when stopping, which ends the loop
                    let! _ = Task.WhenAny(Task.Delay(restartDelay, stoppingToken))
                    restartDelay <- min (restartDelay * 2.0) MAX_RESTART_DELAY
        }

/// <summary>
/// a background service made of workers that are left to fail and get restarted, whatever the cause, such as Litestream
/// locking the database. So a worker can stop at any point, and starting it again has to be safe: it should find its
/// unfinished work in the database rather than rely on what it had in memory.
/// </summary>
[<AbstractClass>]
type SupervisedService(logger: ILogger) =
    inherit BackgroundService()

    /// The workers by name. Each runs until its token is cancelled.
    abstract Workers: (string * (CancellationToken -> Task<unit>)) list

    override this.ExecuteAsync(stoppingToken) =
        this.Workers
        |> List.map (fun (name, work) -> Supervisor.supervise logger name work stoppingToken :> Task)
        |> Task.WhenAll
