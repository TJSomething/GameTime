[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.FinderCacheTests

open System
open System.Threading
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.HttpResults
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Xunit

open GameTime.Common
open GameTime.Data
open GameTime.Fetching
open GameTime.Finder

/// Not in the database, so it can only come from the cache
let marker =
    { Id = 9999
      Title = "Only In The Cache"
      YearPublished = Some 2020
      PlayTime = 60
      PlayCount = 50
      UniquePlayers = 40
      RecentPlayers = 30
      LatestPlayers = 20
      Best = None
      Recommended = None
      NotRecommended = None
      ReturnEligibleUsers = Some 10
      ReturnedUsers = Some 5
      AverageWeight = Some 2.5
      BayesAverageRating = None
      ExpansionId = Some 9998
      ExpansionTitle = Some "Its Expansion" }

[<Fact>]
let ``the finder's default search is cached and refreshed, and other searches aren't served from it`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()
        do! DbCache.set db FinderCacheService.Cache () { Results = [| marker |] }

        let config = { PathBase = ""; BggFrontendToken = ""; BggBackendToken = ""; BggRequestDelay = 2000; ReadOnly = false }
        let controller = FinderController(db, Unchecked.defaultof<GameFetcherService>, config)

        let showsMarker (query: string) =
            task {
                let context = DefaultHttpContext()
                context.Request.QueryString <- QueryString query
                let! result = controller.Page context
                return (result :?> ContentHttpResult).ResponseContent.Contains marker.Title
            }

        let form = "?players=4&speed=typical&min=30&max=90&sort=popular&expansions=on&collection="

        for query, expected in
            [ "", true
              form, true
              "?players=3", false
              "?speed=slow", false
              "?min=35", false
              "?max=95", false
              "?sort=trending", false
              "?expansions=off", false ] do
            let! actual = showsMarker query
            Assert.True((actual = expected), $"'{query}' from the cache: {actual}")

        let! page = controller.Page(DefaultHttpContext())
        Assert.Contains(
            "4 players with <a href=\"/game/9998\">Its Expansion</a>",
            (page :?> ContentHttpResult).ResponseContent)

        let services = ServiceCollection()
        services.AddScoped<DbContext>() |> ignore
        use provider = services.BuildServiceProvider()
        use service = new FinderCacheService(provider, NullLogger<FinderCacheService>.Instance)
        do! service.StartAsync CancellationToken.None

        let cached () = (DbCache.tryGet db FinderCacheService.Cache ()).Result

        do! LockedDatabaseTests.waitUntil "the cache is refreshed" (TimeSpan.FromSeconds 10.0) (fun () ->
            cached () <> Some { Results = [| marker |] })

        do! service.StopAsync CancellationToken.None
        let! expected = FinderCacheService.RunDefaultSearch db
        Assert.Equal(Some expected, cached ())
    }
