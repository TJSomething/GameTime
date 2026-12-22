namespace GameTime.Controllers

open System.Collections.Generic
open GameTime.Data.DbCache
open GameTime.Services.Internal
open GameTime.Views
open Microsoft.AspNetCore.Http

open Giraffe.ViewEngine

open GameTime.Data
open GameTime.Services
open Microsoft.Extensions.Logging

type HomeController(dbContext: DbContext, config: AppConfig, logger: ILogger<HomeController>) =
    member this.Index() =
        task {
            let! gameCount =
                getOrCreateFromCache
                    dbContext
                    HomeDashboardService.REPORT_GAME_COUNT_KEY
                    HomeDashboardService.CACHE_VERSION
                    None
                    (fun () -> HomeDashboardQuery(dbContext).gameCount())
            
            let keys =
                seq {
                    yield HomeDashboardService.REPORT_RECENT_GAMES_KEY
                    yield HomeDashboardService.REPORT_RANDOM_GAMES_KEY
                    
                    for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                        yield (HomeDashboardService.getReportMostPopularNowByPlayerCountKey(playerCount))
                }
                |> Seq.toList

            let! results = bulkGetFromCache dbContext keys HomeDashboardService.CACHE_VERSION

            try 
                let recentGames = results[HomeDashboardService.REPORT_RECENT_GAMES_KEY]
                let randomGames = results[HomeDashboardService.REPORT_RANDOM_GAMES_KEY]

                let mutable mostPopularNow = Map.empty

                for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                    let key = HomeDashboardService.getReportMostPopularNowByPlayerCountKey(playerCount)
                    mostPopularNow <- mostPopularNow.Add(playerCount, results[key].Games)
                
                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content = (
                            HomeView.Render(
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
                            BaseView.Render config.PathBase "GameTime" [p [] [ str "Starting up..." ]]
                            |> RenderView.AsString.htmlDocument)
                    )
        }
