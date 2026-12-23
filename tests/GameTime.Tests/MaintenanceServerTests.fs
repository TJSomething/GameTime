module GameTime.Tests.MaintenanceServerTests

open System
open System.Net
open System.Net.Http
open System.Net.Sockets
open Xunit

open GameTime.Services

let freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    (listener.LocalEndpoint :?> IPEndPoint).Port

let send (address: string) (method: HttpMethod) (path: string) =
    use client = new HttpClient()
    use request = new HttpRequestMessage(method, address + path)
    use response = client.Send request
    let body = response.Content.ReadAsStringAsync().Result
    int response.StatusCode, body, response.Headers.Contains "Retry-After"

[<Fact>]
let ``visitors get the maintenance page during the work, and status checks pass`` () =
    let address = $"http://127.0.0.1:{freePort ()}"
    let mutable worked = false

    let work () =
        for method, path in [ HttpMethod.Get, "/"; HttpMethod.Get, "/game/13"; HttpMethod.Post, "/login" ] do
            let status, body, retryAfter = send address method path
            Assert.Equal(503, status)
            Assert.Contains("GameTime is being updated", body)
            Assert.True retryAfter

        let status, _, _ = send address HttpMethod.Head "/"
        Assert.Equal(200, status)
        worked <- true

    MaintenanceServer.runDuring [| "--urls"; address |] "" work
    Assert.True worked

    // The address has to be free for the real server
    use listener = new TcpListener(IPAddress.Loopback, Uri(address).Port)
    listener.Start()

[<Fact>]
let ``work that fails still stops the server from starting`` () =
    let address = $"http://127.0.0.1:{freePort ()}"

    let error =
        Assert.ThrowsAny<Exception>(fun () ->
            MaintenanceServer.runDuring [| "--urls"; address |] "" (fun () -> failwith "migration failed"))

    Assert.Equal("migration failed", error.Message)
