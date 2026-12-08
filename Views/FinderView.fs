namespace GameTime.Views

open GameTime.Services.Internal
open Giraffe.ViewEngine

type FinderSpeed =
    { Key: string
      Label: string
      Percentile: int }

type FinderForm =
    { Players: int
      Speed: FinderSpeed
      MinTime: int
      MaxTime: int }

type FinderView =
    static member Speeds =
        [ { Key = "veryfast"; Label = "Very fast"; Percentile = 10 }
          { Key = "fast"; Label = "Fast"; Percentile = 25 }
          { Key = "typical"; Label = "Typical"; Percentile = 50 }
          { Key = "slow"; Label = "Slow"; Percentile = 75 }
          { Key = "veryslow"; Label = "Very slow"; Percentile = 90 } ]

    static member RenderResults(pathBase: string, query: FinderForm, results: GameFinderResult list) =
        let playersText = if query.Players = 1 then "1 player" else $"{query.Players} players"

        if List.isEmpty results then
            p [] [ str $"No games match {playersText} in {query.MinTime}–{query.MaxTime} minutes. \
                         Try widening the range or changing speed." ]
        else
            let optFloat (fmt: string) (value: double option) =
                value |> Option.map (fun v -> v.ToString(fmt)) |> Option.defaultValue "—"

            let votes (r: GameFinderResult) =
                match r.Best, r.Recommended, r.NotRecommended with
                | Some b, Some rec', Some nr -> $"{b} / {rec'} / {nr}"
                | _ -> "—"

            div [] [
                p [] [ str $"{List.length results} games for {playersText} in {query.MinTime}–{query.MaxTime} minutes \
                            at a {query.Speed.Label.ToLowerInvariant()} pace, best rated first." ]
                figure [ _class "overflow-auto" ] [
                    table [ _class "striped" ] [
                        thead [] [
                            tr [] [
                                th [] [ str "Game" ]
                                th [] [ str "Est. time" ]
                                th [ _title $"Best / Recommended / Not recommended votes for {playersText}" ] [ str "Votes" ]
                                th [] [ str "Weight" ]
                                th [] [ str "Rating" ]
                                th [ _title $"Logged plays with {playersText}" ] [ str "Plays" ]
                            ]
                        ]
                        tbody [] [
                            for r in results do
                                tr [] [
                                    td [] [
                                        a [ _href $"{pathBase}/game/{r.Id}" ] [
                                            match r.YearPublished with
                                            | Some y when y <> 0 -> str $"{r.Title} ({y})"
                                            | _ -> str r.Title
                                        ]
                                    ]
                                    td [] [ str $"{r.PlayTime} min" ]
                                    td [] [ str (votes r) ]
                                    td [] [ str (optFloat "0.00" r.AverageWeight) ]
                                    td [] [ str (optFloat "0.0" r.BayesAverageRating) ]
                                    td [] [ str $"{r.PlayCount:N0}" ]
                                ]
                        ]
                    ]
                ]
            ]

    static member Render(pathBase: string, query: FinderForm, results: GameFinderResult list) =
        let numberInput (name: string) (labelText: string) (value: int) (attrs: XmlAttribute list) =
            label [] [
                str labelText
                input ([ _type "number"; _name name; _value (string value); _required ] @ attrs)
            ]

        BaseView.Render
            pathBase
            "Find a game - GameTime"
            [ h2 [] [ str "Find a game for your time slot" ]
              p [] [
                  str "Estimates are based on play lengths logged on BoardGameGeek for the chosen player count. \
                       Speed picks which share of logged plays finished within the time: a typical group is the \
                       median, a slow group the 75th percentile, and so on. "
                  str $"Only games with at least {GameFinderQuery.MIN_PLAYS} logged plays at that count are shown."
              ]
              form [ _method "get"; _action $"{pathBase}/find"; _id "finder" ] [
                  div [ _class "grid" ] [
                      numberInput "players" "Players" query.Players [ _min "1"; _max "12" ]
                      label [] [
                          str "Group speed"
                          select [ _name "speed" ] [
                              for s in FinderView.Speeds do
                                  option
                                      [ _value s.Key; if s.Key = query.Speed.Key then _selected ]
                                      [ str $"{s.Label} ({s.Percentile}th percentile)" ]
                          ]
                      ]
                      numberInput "min" "Min minutes" query.MinTime [ _min "0"; _max "1440"; _step "5" ]
                      numberInput "max" "Max minutes" query.MaxTime [ _min "0"; _max "1440"; _step "5" ]
                  ]
                  noscript [] [ button [ _type "submit" ] [ str "Search" ] ]
              ]
              div [ _id "results"; attr "aria-live" "polite" ] [ FinderView.RenderResults(pathBase, query, results) ]
              script [ _data "path-base" pathBase; _src $"{pathBase}/js/find.js" ] [] ]
