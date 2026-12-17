namespace GameTime.Controllers

open System
open GameTime.Data
open GameTime.Services
open GameTime.Services.Internal
open GameTime.Views
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Http

type FinderController(dbContext: DbContext, config: AppConfig) =
    static let DEFAULT_PLAYERS = 4
    static let DEFAULT_MIN = 30
    static let DEFAULT_MAX = 90
    static let MAX_PLAYERS = 12
    static let MAX_MINUTES = 24 * 60

    static let parseForm (q: IQueryCollection) =
        let intParam (name: string) (d: int) =
            match Int32.TryParse(string q[name]) with
            | true, v -> v
            | _ -> d

        let players = intParam "players" DEFAULT_PLAYERS |> max 1 |> min MAX_PLAYERS
        let minTime = intParam "min" DEFAULT_MIN |> max 0 |> min MAX_MINUTES
        let maxTime = intParam "max" DEFAULT_MAX |> max 0 |> min MAX_MINUTES
        let speed = string q["speed"]
        let sort = string q["sort"]
        // On unless the form says otherwise: it sends "off" from a hidden field, then "on" if the box is checked
        let includeExpansions =
            let values = q["expansions"]
            values.Count = 0 || values |> Seq.contains "on"

        let speed =
            FinderView.Speeds
            |> List.tryFind (fun s -> s.Key = speed)
            |> Option.defaultWith (fun () -> FinderView.Speeds |> List.find (fun s -> s.Key = "typical"))

        let sort =
            FinderView.SortOptions
            |> List.tryFind (fun o -> o.Key = sort)
            |> Option.defaultValue (List.head FinderView.SortOptions)

        { Players = players
          Speed = speed
          Sort = sort
          MinTime = min minTime maxTime
          MaxTime = max minTime maxTime
          IncludeExpansions = includeExpansions }

    member private this.Search(query: FinderForm) =
        GameFinderQuery(dbContext).Search(query.Players, query.Speed.Percentile, query.MinTime, query.MaxTime, query.Sort.Sort, query.IncludeExpansions)

    member this.Page(context: HttpContext) =
        task {
            let query = parseForm context.Request.Query
            let! results = this.Search(query)

            return
                Results.Content(
                    statusCode = 200,
                    contentType = "text/html",
                    content = (FinderView.Render(config.PathBase, query, results) |> RenderView.AsString.htmlDocument))
        }

    member this.Results(context: HttpContext) =
        task {
            let query = parseForm context.Request.Query
            let! results = this.Search(query)

            return
                Results.Content(
                    statusCode = 200,
                    contentType = "text/html",
                    content = (FinderView.RenderResults(config.PathBase, query, results) |> RenderView.AsString.htmlNode))
        }
