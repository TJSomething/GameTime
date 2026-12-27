namespace GameTime.Controllers

open System
open GameTime.Data
open GameTime.Services
open GameTime.Services.Internal
open GameTime.Views
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Http

type SpeedController(dbContext: DbContext, config: AppConfig) =
    static let html (content: string) =
        Results.Content(statusCode = 200, contentType = "text/html", content = content)

    /// Reads plays written by speed.js as "13-4-120_266192-4-", which is short enough to share: a game ID, players and
    /// minutes for each, where a number that isn't filled in is blank
    static let parsePlays (q: IQueryCollection) =
        let number (max: int) (text: string) =
            match Int32.TryParse(text) with
            | true, v when v >= 1 && v <= max -> Some v
            | _ -> None

        (string q["plays"]).Split('_')
        |> Seq.truncate SpeedView.MAX_PLAYS
        |> Seq.choose (fun play ->
            match play.Split('-') with
            | [| id; players; minutes |] ->
                number Int32.MaxValue id
                |> Option.map (fun id ->
                    id, number SpeedView.MAX_PLAYERS players, number SpeedView.MAX_MINUTES minutes)
            | _ -> None)
        |> Seq.toList

    member private this.Compare(context: HttpContext) =
        task {
            let entered = parsePlays context.Request.Query
            let ids = entered |> List.map (fun (id, _, _) -> id) |> List.distinct
            let query = GroupSpeedQuery(dbContext)
            let! games = query.GetGames(ids)
            let! times = query.GetLoggedTimes(ids)

            return
                [ for id, players, minutes in entered do
                      match games.TryFind id with
                      | None -> ()
                      | Some game ->
                          let comparison =
                              match players, minutes with
                              | Some players, Some minutes ->
                                  match times.TryFind((id, players)) with
                                  | Some logged when logged.PlayCount >= GameFinderQuery.MIN_PLAYS ->
                                      match GroupSpeed.percentileOf logged.Percentiles minutes with
                                      | Some percentile ->
                                          let typical = logged.Percentiles |> List.minBy (fun (p, _) -> abs (p - 50)) |> snd
                                          Compared(percentile, typical)
                                      | None -> TooFewPlays 0
                                  | Some logged -> TooFewPlays logged.PlayCount
                                  | None -> TooFewPlays 0
                              | _ -> Incomplete

                          { Game = game; Players = players; Minutes = minutes }, comparison ]
        }

    member this.Page(context: HttpContext) =
        task {
            let! plays = this.Compare(context)
            return SpeedView.Render(config.PathBase, plays) |> RenderView.AsString.htmlDocument |> html
        }

    /// Only the results, for speed.js to swap in
    member this.Results(context: HttpContext) =
        task {
            let! plays = this.Compare(context)
            return SpeedView.RenderResults(config.PathBase, plays) |> RenderView.AsString.htmlNode |> html
        }

    member this.Games(q: string) =
        task {
            let text = (q |> Option.ofObj |> Option.defaultValue "").Trim()

            if text = "" || text.Length > 100 then
                return html ""
            else
                let! games = GroupSpeedQuery(dbContext).SearchGames(text)
                return SpeedView.RenderMatches(config.PathBase, games) |> html
        }
