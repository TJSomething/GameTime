namespace GameTime.Controllers

open System.Collections.Generic
open GameTime.Services.Internal
open GameTime.Views
open Microsoft.AspNetCore.Http

open Giraffe.ViewEngine

open GameTime.Data
open GameTime.Services
open Microsoft.Extensions.Logging

type LookUpController(dbContext: DbContext, config: AppConfig, logger: ILogger<LookUpController>) =
    member this.Index() =
        task {
            let! gameCount =
                DbCache.getOrCreate
                    dbContext
                    HomeDashboardService.GameCountCache
                    ()
                    (fun () -> HomeDashboardQuery(dbContext).gameCount())
            
            let lists =
                [ RecentGames
                  RandomGames
                  for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                      MostPopularNow playerCount ]

            let! results = DbCache.getMany dbContext HomeDashboardService.ListCache lists

            try 
                let recentGames = results[RecentGames]
                let randomGames = results[RandomGames]

                let mutable mostPopularNow = Map.empty

                for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                    mostPopularNow <- mostPopularNow.Add(playerCount, results[MostPopularNow playerCount].Games)
                
                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content = (
                            LookUpView.Render(
                                pathBase = config.PathBase,
                                gameCount = gameCount.Count,
                                recentGames = recentGames.Games,
                                randomGames = randomGames.Games,
                                mostPopularNowGames = mostPopularNow,
                                bggToken = config.BggFrontendToken
                            )
                            |> RenderView.AsString.htmlDocument)
                    )
            with :? KeyNotFoundException ->
                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content = (
                            BaseView.Render config.PathBase "Look up a game - GameTime" [p [] [ str "Starting up..." ]]
                            |> RenderView.AsString.htmlDocument)
                    )
        }
