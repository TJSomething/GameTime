module GameTime.Tests.FetchMetricsTests

open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Threading.Tasks
open Prometheus
open Xunit

open GameTime.Services.Internal

type StubHandler(respond: unit -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    override _.SendAsync(_, _) = task { return respond () }

let exportMetrics () =
    task {
        use stream = new MemoryStream()
        do! Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream)
        return Encoding.UTF8.GetString(stream.ToArray())
    }

[<Fact>]
let ``BGG requests are counted by priority and status, starting from zero`` () =
    task {
        let get isUserRequested respond =
            task {
                use client = new HttpClient(new StubHandler(respond))
                return! FetchMetrics.getFromBgg client "https://bgg.invalid/" isUserRequested
            }

        use! response = get true (fun () -> new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode)

        let! _ =
            Assert.ThrowsAsync<HttpRequestException>(fun () ->
                get false (fun () -> raise (HttpRequestException "refused")) :> Task)

        let! metrics = exportMetrics ()
        Assert.Contains("gametime_bgg_requests_total{priority=\"user\",status=\"429\"} 1\n", metrics)
        Assert.Contains("gametime_bgg_requests_total{priority=\"background\",status=\"429\"} 0\n", metrics)
        Assert.Contains("gametime_bgg_requests_total{priority=\"background\",status=\"error\"} 1\n", metrics)
    }
