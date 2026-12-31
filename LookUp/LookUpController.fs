namespace GameTime.LookUp

open System.Collections.Generic
open GameTime.Common
open GameTime.Data
open Microsoft.AspNetCore.Http

open Giraffe.ViewEngine

open Microsoft.Extensions.Logging

type LookUpController(dbContext: DbContext, config: AppConfig, logger: ILogger<LookUpController>) =
    member this.Index() =
        task {
            let! gameCount =
                DbCache.getOrCreate dbContext HomeDashboardService.GameCountCache () (fun () ->
                    HomeDashboardQuery(dbContext).gameCount ())

            let lists = [ RecentGames; RandomGames ]

            let! results = DbCache.getMany dbContext HomeDashboardService.ListCache lists

            try
                let recentGames = results[RecentGames]
                let randomGames = results[RandomGames]

                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content =
                            (LookUpView.Render(
                                pathBase = config.PathBase,
                                gameCount = gameCount.Count,
                                recentGames = recentGames.Games,
                                randomGames = randomGames.Games,
                                bggToken = config.BggFrontendToken
                             )
                             |> RenderView.AsString.htmlDocument)
                    )
            with :? KeyNotFoundException ->
                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content =
                            (BaseView.Render
                                config.PathBase
                                "Look up a game - GameTime"
                                [ p [] [ str "Starting up..." ] ]
                             |> RenderView.AsString.htmlDocument)
                    )
        }
