namespace GameTime.Views

open GameTime.Data.Entities
open Giraffe.ViewEngine

type HomeView =
    static let renderGame (id: int) (title: string option) (year: int option) =
        li
            []
            [ a
                  [ _href $"game/{id}" ]
                  [ match title, year with
                    | Some t, Some 0
                    | Some t, None -> str t
                    | Some t, Some y -> str $"{t} ({y})"
                    | None, _ -> str $"Game #{id}" ] ]

    static let renderGameList (games: Game seq) =
        games
        |> Seq.map (fun g -> renderGame g.Id g.Title g.YearPublished)
        |> Seq.toList
        
    /// One game as a list item, for index.js to put in the search results
    static member RenderSearchResult(id: int, title: string option, year: int option) =
        renderGame id title year |> RenderView.AsString.htmlNode

    static member Render
        (
            pathBase: string,
            gameCount: int64,
            recentGames: Game seq,
            randomGames: Game seq,
            mostPopularNowGames: Map<int, Game seq>,
            bggToken: string) =
        let popularNowSection =
            seq {
                let sectioned =
                    mostPopularNowGames
                    |> Map.toList
                    |> List.chunkBySize 2
                    
                for sectionData in sectioned do
                    yield
                        sectionData
                        |> List.map (fun (count, games) ->
                            let playerHeader =
                                if count = 1 then
                                    "1 player"
                                else
                                    $"{count} players"
                            
                            let list = games |> Seq.truncate 10
                                
                            div [] [
                                h3 [] [ str playerHeader ]
                                ul [] (renderGameList list)
                            ])
                        |> div [ _class "grid" ]
                    
            }
            |> Seq.toList
        
        BaseView.Render
            pathBase
            "GameTime"
            ([
              p [] [ str "Search for a board game:" ]
              input [ _type "search"; _id "search" ]
              ul [ _id "results" ] []
              h2 [] [ str "Games most popular now" ]
              p [] [ str "These games have had the most unique users playing them over the last three complete \
                     months of data that we have on record. Due to API limits, many games may be more than a month \
                     out of date." ]
              ] @ popularNowSection @ [
              div [ _class "grid" ] [
                  div [] [
                      h2 [] [ str "Recently loaded games" ]
                      ul [] (renderGameList recentGames)
                  ]
                  div [] [
                      h2 [] [ str "Random most played" ]
                      ul [] (renderGameList randomGames)]]
              h2 [] [ str "Statistics" ]
              p [] [ str $"Games loaded: {gameCount:N0}" ]
              script [ _data "token" bggToken; _data "path-base" pathBase; _src $"{pathBase}/js/index.js" ] [] ])
