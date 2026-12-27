module GameTime.Tests.XmlFetcherTests

open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Text
open GameTime.Services
open GameTime.Services.Internal
open Microsoft.Extensions.Logging.Abstractions
open Xunit

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    (listener.LocalEndpoint :?> IPEndPoint).Port

[<Fact>]
let ``requests are spaced by the configured delay, which a 429 doubles`` () =
    task {
        let url = $"http://localhost:{freePort ()}/"
        use server = new HttpListener()
        server.Prefixes.Add url
        server.Start()

        let config =
            { PathBase = ""; BggFrontendToken = ""; BggBackendToken = "test"; BggRequestDelay = 200; ReadOnly = false }

        let fetcher = XmlFetcher(NullLogger.Instance, config)

        /// Answers the next request and returns when it arrived
        let answer (status: int) =
            task {
                let! context = server.GetContextAsync()
                let arrived = Stopwatch.GetTimestamp()
                context.Response.StatusCode <- status
                context.Response.Close(Encoding.UTF8.GetBytes "<items/>", true)
                return arrived
            }

        let first = fetcher.downloadXmlAsync (url, FetchPriority.Background)
        let! firstArrived = answer 200
        let! _ = first

        let second = fetcher.downloadXmlAsync (url, FetchPriority.Background)
        let! secondArrived = answer 429
        let! retryArrived = answer 200
        let! _ = second

        // Only the upper bound on the first gap depends on the machine's speed; the default delay would exceed it
        let gap = Stopwatch.GetElapsedTime(firstArrived, secondArrived).TotalMilliseconds
        Assert.InRange(gap, 190.0, 1500.0)
        Assert.InRange(Stopwatch.GetElapsedTime(secondArrived, retryArrived).TotalMilliseconds, 390.0, 1700.0)
    }
