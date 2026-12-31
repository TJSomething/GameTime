[<Xunit.Collection(GameTime.Tests.ScratchDatabase.COLLECTION)>]
module GameTime.Tests.HomeDashboardTests

open System
open System.Threading
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Xunit

open GameTime.Data
open GameTime.LookUp

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

[<Fact>]
let ``starting the dashboard fills every list the look-up page needs`` () =
    task {
        ScratchDatabase.connectionString.Value |> ignore
        use db = new DbContext()

        db
            .GetConnection()
            .Execute "delete from CacheItem where Id like 'dashboard-report:%'"
        |> ignore

        let lists = [ RecentGames; RandomGames ]

        use services =
            ServiceCollection()
                .AddScoped<DbContext>(fun _ -> new DbContext())
                .BuildServiceProvider()

        use service =
            new HomeDashboardService(services, NullLogger<HomeDashboardService>.Instance)

        do! service.StartAsync CancellationToken.None

        do!
            LockedDatabaseTests.waitUntil "every list is cached" (TimeSpan.FromSeconds 20.0) (fun () ->
                let cached =
                    (DbCache.getMany db HomeDashboardService.ListCache lists)
                        .GetAwaiter()
                        .GetResult()

                let count =
                    (DbCache.tryGet db HomeDashboardService.GameCountCache ())
                        .GetAwaiter()
                        .GetResult()

                cached.Count = lists.Length && count.IsSome)

        do! service.StopAsync CancellationToken.None
    }
