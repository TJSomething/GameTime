module GameTime.Tests.XmlFetcherTests

open System
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Text
open System.Xml.Linq
open GameTime.Common
open GameTime.Fetching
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

/// BGG has sent control characters raw, which XML doesn't allow even with CheckCharacters off. Play 52686658 of game
/// 329873 (2021-07-08) had a 0x1D in a player's color. BGG's copy has since been fixed, so this is a reconstruction.
[<Fact>]
let ``characters that XML doesn't allow are removed, so the page loads the first time`` () =
    task {
        let url = $"http://localhost:{freePort ()}/"
        use server = new HttpListener()
        server.Prefixes.Add url
        server.Start()

        let config =
            { PathBase = ""; BggFrontendToken = ""; BggBackendToken = "test"; BggRequestDelay = 200; ReadOnly = false }

        let forbidden =
            [ yield! [ '\u0000' .. '\u001F' ] |> List.except [ '\t'; '\n'; '\r' ]
              '\uFFFE'
              '\uFFFF' ]
            |> List.toArray
            |> String

        let page =
            $"<plays><play id=\"52686658\"><comments>a{forbidden}\tb\nc</comments>"
            + "<players><player color=\"50\u201354 Ja\u001Dffa-bulous\"/></players></play></plays>"

        let download = XmlFetcher(NullLogger.Instance, config).downloadXmlAsync (url, FetchPriority.Background)
        let! context = server.GetContextAsync()
        context.Response.Close(Encoding.UTF8.GetBytes page, true)

        // A page that doesn't parse is requested again forever
        let! doc = download.WaitAsync(TimeSpan.FromSeconds 10.0)
        let play = doc.Root.Element(XName.Get "play")
        Assert.Equal("a\tb\nc", play.Element(XName.Get "comments").Value)

        Assert.Equal(
            "50\u201354 Jaffa-bulous",
            play.Element(XName.Get "players").Element(XName.Get "player").Attribute(XName.Get "color").Value)
    }
