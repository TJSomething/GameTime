namespace GameTime.Accounts

open System.Security.Claims
open System.Text.Json
open System.Threading.Tasks
open GameTime.Common
open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Http

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

[<CLIMutable>]
type GameTitle = { Id: int; Title: string }

type LoginController
    (config: AppConfig, forgeryService: IAntiforgery, dbContext: DbContext, gameFetcher: GameFetcherService) =
    /// The titles of the games that have one yet
    let getTitles (ids: int array) =
        task {
            // language=sql
            let! titles =
                dbContext.GetConnection().QueryAsync<GameTitle>(
                    "SELECT Id, Title FROM Game WHERE Id IN (SELECT value FROM json_each(@Ids)) AND Title IS NOT NULL",
                    {| Ids = JsonSerializer.Serialize(ids) |})

            PreserveRecordFields<GameTitle>
            return titles |> Seq.map (fun t -> t.Id, t.Title) |> Map.ofSeq
        }

    let renderQueues () =
        task {
            if config.ReadOnly then
                return QueueView.RenderReadOnly()
            else
                let queues = gameFetcher.GetQueues()
                let! titles = getTitles (QueueView.ShownGameIds queues)
                return QueueView.Render(config.PathBase, queues, titles)
        }

    member this.Form(context: HttpContext) : Task<IResult> =
        task {
            let tokens = forgeryService.GetAndStoreTokens(context)

            if context.User.Identity.IsAuthenticated then
                let! queues = renderQueues ()

                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content = (
                            LoginView.RenderAccount(
                                pathBase = config.PathBase,
                                email = context.User.FindFirstValue(ClaimTypes.Email),
                                antiforgeryToken = tokens.RequestToken,
                                queues = queues
                            )
                            |> RenderView.AsString.htmlDocument)
                    )
            else
                let isLoggedOut = context.Request.Query.ContainsKey("logout")

                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content = (
                            LoginView.RenderLoginForm(
                                pathBase = config.PathBase,
                                message = (if isLoggedOut then "Logged out successfully." else ""),
                                antiforgeryToken = tokens.RequestToken
                            )
                            |> RenderView.AsString.htmlDocument)
                    )
        }
