namespace GameTime.LookUp

open GameTime.Common
open GameTime.Data.Entities
open Giraffe.ViewEngine

/// The game look-up page
type LookUpView =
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
            bggToken: string
        ) =

        BaseView.Render
            pathBase
            "Look up a game - GameTime"
            [ h2 [] [ str "Look up a game" ]
              p
                  []
                  [ str
                        "See how long a game takes at each player count, from play times logged on BoardGameGeek. \
                         A game that isn't loaded yet is fetched when you open it." ]
              input
                  [ _type "search"
                    _id "search"
                    _placeholder "Name or BoardGameGeek ID"
                    attr "aria-label" "Name or BoardGameGeek ID"
                    _autofocus ]
              ul [ _id "results" ] []
              div
                  [ _class "grid" ]
                  [ div [] [ h2 [] [ str "Recently loaded games" ]; ul [] (renderGameList recentGames) ]
                    div [] [ h2 [] [ str "Random most played" ]; ul [] (renderGameList randomGames) ] ]
              h2 [] [ str "Statistics" ]
              p [] [ str $"Games loaded: {gameCount:N0}" ]
              script
                  [ _data "token" bggToken
                    _data "path-base" pathBase
                    _type "module"
                    _src $"{pathBase}/js/index.js?v=2" ]
                  [] ]
