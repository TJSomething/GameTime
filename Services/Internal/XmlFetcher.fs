namespace GameTime.Services.Internal

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open System.Xml
open System.Xml.Linq
open GameTime.Services
open Microsoft.Extensions.Logging

/// <summary>
/// which BGG requests go first when several are waiting
/// </summary>
type FetchPriority =
    /// For a game a visitor asked for
    | UserRequested = 0
    /// Idle discovery, and games it found
    | Background = 1

/// <summary>
/// lets one holder in at a time, like SemaphoreSlim(1, 1), but hands it to the waiter with the highest priority, first
/// come first served within a priority
/// </summary>
type PriorityGate() =
    let waiters = PriorityQueue<TaskCompletionSource, struct (FetchPriority * int64)>()
    let mutable isHeld = false
    let mutable nextArrival = 0L

    member this.WaitAsync(priority: FetchPriority) : Task =
        lock waiters (fun () ->
            if not isHeld then
                isHeld <- true
                Task.CompletedTask
            else
                let waiter = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                waiters.Enqueue(waiter, struct (priority, nextArrival))
                nextArrival <- nextArrival + 1L
                waiter.Task)

    member this.Release() =
        lock waiters (fun () ->
            match waiters.TryDequeue() with
            // Pass it straight on, so it stays held and nobody can cut in
            | true, next, _ -> next.SetResult()
            | false, _, _ -> isHeld <- false)

type XmlFetcher(logger: ILogger, config: AppConfig) =
    let mutable requestDelay = config.BggRequestDelay
    let mutable lastRequestCompletion = DateTime.UnixEpoch
    let requestGate = PriorityGate()

    let xmlSettings = XmlReaderSettings(CheckCharacters = false)
    let client =
        let c = new HttpClient()
        c.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", config.BggBackendToken)
        c

    let handle (url: string) (priority: FetchPriority) =
        let mutable gotSemaphore = false

        let release () =
            if gotSemaphore then
                requestGate.Release()
                gotSemaphore <- false

        let tryFetchTask () =
            task {
                try
                    do! requestGate.WaitAsync(priority)
                    gotSemaphore <- true

                    let safeRequestWait =
                        (lastRequestCompletion + TimeSpan.FromMilliseconds(requestDelay)) - DateTime.Now

                    if (safeRequestWait.TotalMilliseconds > 0.0) then
                        do! Task.Delay(safeRequestWait) // Throttle the request with a delay

                    use! response = FetchMetrics.getFromBgg client url (priority = FetchPriority.UserRequested)

                    match response.StatusCode with
                    | System.Net.HttpStatusCode.OK ->
                        let! rawXmlString = response.Content.ReadAsStringAsync()
                        let replacedXmlString = Regex.Replace(rawXmlString, @"[\x00-\x08\x0B\x0C\x0E-\x19\uFFFE\uFFFF]", "")
                        use xmlStream = new StringReader(replacedXmlString)
                        use xmlReader = XmlReader.Create(xmlStream, xmlSettings)
                        return Some(XDocument.Load(xmlReader))
                    | System.Net.HttpStatusCode.TooManyRequests ->
                        // Handle 429 errors by increasing the delay and retrying
                        requestDelay <- requestDelay * 2

                        logger.LogWarning(
                            "Received 429 Too Many Requests. Retrying with backoff (delay: {Delay} ms)...",
                            requestDelay
                        )

                        return None
                    | System.Net.HttpStatusCode.Accepted ->
                        // BGG queues some requests, like collections, and answers 202 until they're ready. That's
                        // expected, so it's retried like any other status, just not logged as an error.
                        logger.LogInformation("BGG queued {Url}, retrying", url)

                        return None
                    | _ ->
                        // Handle other status codes (e.g., 500, 404) don't require increased delay
                        logger.LogError("BGG returned status {StatusCode} for {Url}", int response.StatusCode, url)

                        return None
                finally
                    release ()
            }

        // We are running a Task inside an Async inside a Task because
        // we want infinite retry without blowing up the stack, which we
        // can only get with Async but all the HTTP client stuff wants to
        // use a Task.
        let rec go () =
            async {
                try
                    let! result = Async.AwaitTask(tryFetchTask ())
                    lastRequestCompletion <- DateTime.Now
                    release ()

                    match result with
                    | Some success -> return success
                    | None -> return! go ()
                with ex ->
                    logger.LogError(ex, "Unexpected error fetching {Url}", url)
                    lastRequestCompletion <- DateTime.Now
                    release ()
                    return! go ()

            }

        Async.StartAsTask(go ())

    /// <summary>
    /// fetches url once it's this request's turn: by priority, then in arrival order
    /// </summary>
    member this.downloadXmlAsync(url: string, priority: FetchPriority) = handle url priority
