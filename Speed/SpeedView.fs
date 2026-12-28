namespace GameTime.Speed

open GameTime.Common
open GameTime.Fetching
open GameTime.Finder
open Giraffe.ViewEngine
open Giraffe.ViewEngine.Accessibility

/// One of the group's plays as entered. The numbers are None until they're filled in.
type SpeedPlay =
    { Game: SpeedGame
      Players: int option
      Minutes: int option }

type SpeedComparison =
    /// Players or minutes still to fill in
    | Incomplete
    /// Logged plays at that player count are too few to compare with
    | TooFewPlays of logged: int
    /// typical: the median minutes
    | Compared of percentile: float * typical: int

/// Where the list of a BGG user's plays stands
type SpeedUserPlays =
    | NoUsername
    /// Not cached, and now being fetched from BGG
    | UserPlaysPending of username: string
    | UserNotFound of username: string
    /// Not cached, and read-only mode can't fetch them
    | UserPlaysUnavailable of username: string
    /// listed: the plays that can be compared
    | UserPlaysLoaded of plays: CachedUserPlays * listed: (SpeedGame * BggUserPlay) list

/// The page that estimates a group's speed from its plays
type SpeedView =
    static let title (g: SpeedGame) =
        match g.YearPublished with
        | Some y when y <> 0 -> $"{g.Title} ({y})"
        | _ -> g.Title

    static let renderPlay (pathBase: string) (gameId: string) (name: string) (play: SpeedPlay option) =
        let numberInput (field: string) (labelText: string) (max: int) (value: int option) =
            label [] [
                str labelText
                input [ _type "number"
                        _name field
                        _min "1"
                        _max (string max)
                        attr "inputmode" "numeric"
                        _value (value |> Option.map string |> Option.defaultValue "") ]
            ]

        fieldset [ _class "play"; attr "aria-label" name ] [
            a [ _href $"{pathBase}/game/{gameId}" ] [ str name ]
            input [ _type "hidden"; _name "game"; _value gameId ]
            numberInput "players" "Players" SpeedView.MAX_PLAYERS (play |> Option.bind _.Players)
            numberInput "minutes" "Minutes" SpeedView.MAX_MINUTES (play |> Option.bind _.Minutes)
            button [ _type "button"; _class "outline another"; _title "Add another play of this game" ] [ str "Another" ]
            button [ _type "button"; _class "secondary outline remove"; _title "Remove this play" ] [ str "Remove" ]
        ]

    static member MAX_PLAYERS = 99
    static member MAX_MINUTES = 24 * 60
    static member MAX_PLAYS = 30

    /// Games to pick from, for speed.js to put under the search box
    static member RenderMatches(pathBase: string, games: SpeedGame list) =
        match games with
        | [] ->
            [ li [] [
                  str "No loaded games with enough logged plays match. "
                  a [ _href $"{pathBase}/lookup" ] [ str "Look the game up" ]
                  str " to load it."
              ] ]
        | _ ->
            [ for g in games do
                  li [] [
                      button [ _type "button"; _class "secondary outline"; _data "game" (string g.Id) ] [ str (title g) ]
                  ] ]
        |> RenderView.AsString.htmlNodes

    /// A BGG user's plays, for speed.js to put on the page and add the ticked ones from
    static member RenderUserPlays(pathBase: string, state: SpeedUserPlays) =
        match state with
        | NoUsername -> p [] [ str "Enter a BoardGameGeek username." ]
        | UserPlaysPending username ->
            // speed.js asks again while this marker is on the page
            p [ _data "pending" "true"; _ariaBusy "true" ] [
                str $"Getting {username}'s plays from BoardGameGeek. This can take a minute."
            ]
        | UserNotFound username -> p [] [ str $"BoardGameGeek has no user named {username}. Check the spelling." ]
        | UserPlaysUnavailable username -> p [] [ str $"{username}'s plays can't be fetched right now." ]
        | UserPlaysLoaded(plays, _) when plays.Total = 0 ->
            p [] [ str $"{plays.Username} has no plays logged on BoardGameGeek." ]
        | UserPlaysLoaded(plays, listed) ->
            let readText =
                if plays.Read < plays.Total then
                    $"the latest {plays.Read:N0} of {plays.Total:N0} entries in {plays.Username}'s log"
                else
                    $"the {plays.Total:N0} entries in {plays.Username}'s log"

            div [] [
                p [] [
                    str $"{listed.Length:N0} of {readText} can be compared. The rest have no length or players, cover \
                          several plays at once, or are of games with too few plays logged at that player count or not \
                          loaded in GameTime yet."
                ]
                if not listed.IsEmpty then
                    div [ _class "user-plays-tools" ] [
                        input [ _type "search"
                                _id "user-plays-filter"
                                _placeholder "Filter by game or player"
                                attr "aria-label" "Filter by game or player"
                                _autocomplete "off" ]
                        button [ _type "button"; _id "user-plays-each"; _class "secondary outline"
                                 _title "Tick the latest listed play of each game you haven't added" ] [
                            str "Tick one of each game"
                        ]
                        button [ _type "button"; _id "user-plays-none"; _class "secondary outline" ] [ str "Untick all" ]
                    ]
                    div [ _class "user-plays-list"; _tabindex "0"; attr "role" "region"; attr "aria-label" "Logged plays" ] [
                        table [ _class "striped" ] [
                            thead [] [
                                tr [] [
                                    for header in [ "Game"; "Date"; "Players"; "Minutes"; "With" ] do
                                        th [] [ str header ]
                                ]
                            ]
                            tbody [] [
                                for game, play in listed do
                                    tr [ _data "game" (string game.Id)
                                         _data "name" (title game)
                                         _data "players" (string play.Players)
                                         _data "minutes" (string play.Minutes) ] [
                                        td [] [ label [] [ input [ _type "checkbox" ]; str (title game) ] ]
                                        td [] [ str play.Date ]
                                        td [] [ str (string play.Players) ]
                                        td [] [ str (string play.Minutes) ]
                                        td [] [ str (String.concat ", " play.Names) ]
                                    ]
                            ]
                        ]
                    ]
                    button [ _type "button"; _id "user-plays-add"; _disabled ] [ str "Add plays" ]
            ]

    static member RenderResults(pathBase: string, plays: (SpeedPlay * SpeedComparison) list) =
        let compared =
            plays
            |> List.choose (function
                | play, Compared(percentile, _) -> Some(play, percentile)
                | _ -> None)

        let summary =
            match compared |> List.map (fun (play, p) -> play.Game.Id, p) |> GroupSpeed.estimate with
            | None when List.isEmpty plays ->
                [ p [] [ str "Add a play with its player count and length to see your group's speed." ] ]
            | None -> []
            | Some percentile ->
                let speed = GroupSpeed.nearest (fun (s: FinderSpeed) -> s.Percentile) FinderView.Speeds percentile
                let games = compared |> List.distinctBy (fun (play, _) -> play.Game.Id) |> List.length
                // The count they play at most; ties go to the first entered
                let players = compared |> List.choose (fun (play, _) -> play.Players) |> List.countBy id |> List.maxBy snd |> fst

                [ h3 [] [ str $"Your group's speed: {speed.Label.ToLowerInvariant()}" ]
                  p [] [
                      str $"We expect your group to take longer than about %.0f{percentile}%% of logged plays. The \
                            closest speed in the finder is {speed.Label} ({speed.Percentile}th percentile)."
                  ]
                  if games < 5 then
                      p [] [
                          small [] [
                              let count = if games = 1 then "1 game" else $"{games} games"
                              str $"This is based on {count}. Any one play can run long or short, so the estimate stays \
                                    close to typical until you add more. Different games help more than repeats."
                          ]
                      ]
                  p [] [
                      a [ _href $"{pathBase}/?players={min players 12}&speed={speed.Key}"; attr "role" "button" ] [
                          str "Find games at this speed"
                      ]
                  ] ]

        let incomplete, finished = plays |> List.partition (fun (_, comparison) -> comparison.IsIncomplete)

        // speed.js hides this as soon as the form changes, so it doesn't ask for what was just typed
        let incompleteNote =
            match incomplete |> List.map (fun (play, _) -> title play.Game) |> List.distinct with
            | [] -> []
            | titles ->
                let names = String.concat ", " titles
                [ p [ _class "incomplete" ] [ small [] [ str $"Fill in players and minutes to count: {names}" ] ] ]

        let table =
            if List.isEmpty finished then
                []
            else
                [ div [ _class "overflow-auto" ] [
                      table [ _class "striped" ] [
                          thead [] [
                              tr [] [
                                  for header in [ "Game"; "Players"; "Your time"; "Typical time"; "Your pace" ] do
                                      th [] [ str header ]
                              ]
                          ]
                          tbody [] [
                              for play, comparison in finished do
                                  let number (suffix: string) (value: int option) =
                                      str (value |> Option.map (fun v -> $"{v}{suffix}") |> Option.defaultValue "—")

                                  tr [] [
                                      td [] [ str (title play.Game) ]
                                      td [] [ number "" play.Players ]
                                      td [] [ number " min" play.Minutes ]
                                      match comparison with
                                      | Compared(percentile, typical) ->
                                          td [] [ str $"{typical} min" ]
                                          td [] [ str $"Longer than about %.0f{percentile}%% of plays" ]
                                      | TooFewPlays logged ->
                                          td [] [ str "—" ]
                                          td [] [
                                              str $"Not counted: {logged} logged at this player count, and it takes \
                                                    {GameFinderQuery.MIN_PLAYS} to compare"
                                          ]
                                      | Incomplete -> ()
                                  ]
                          ]
                      ]
                  ] ]

        div [] (summary @ incompleteNote @ table)

    static member Render(pathBase: string, plays: (SpeedPlay * SpeedComparison) list) =
        BaseView.Render
            pathBase
            "How fast is your group? - GameTime"
            [ h2 [] [ str "How fast is your group?" ]
              p [] [
                  str "Add a few games you've played together and how long they took. GameTime compares them with play \
                       times logged on BoardGameGeek at the same player counts to estimate which speed to pick when you "
                  a [ _href $"{pathBase}/" ] [ str "find a game" ]
                  str "."
              ]
              noscript [] [ p [] [ str "Adding plays needs JavaScript." ] ]
              form [ _method "get"; _action $"{pathBase}/speed"; _id "plays"; _autocomplete "off" ] [
                  for play, _ in plays do
                      renderPlay pathBase (string play.Game.Id) (title play.Game) (Some play)
              ]
              // speed.js fills in the game for each play added
              tag "template" [ _id "play-template" ] [ renderPlay pathBase "" "" None ]
              // Below the plays, so it's next to the last one however many there are
              label [ _for "game-search"; _id "game-search-label" ] [ str "Add a play" ]
              input [ _type "search"
                      _id "game-search"
                      _placeholder "Game name"
                      _autocomplete "off"
                      _maxlength "100" ]
              ul [ _id "game-matches"; attr "aria-label" "Matching games"; attr "aria-live" "polite" ] []
              details [ _id "user-plays-section" ] [
                  summary [] [ str "Or pick from plays logged on BoardGameGeek" ]
                  form [ _id "user-plays-form" ] [
                      div [ attr "role" "group" ] [
                          input [ _type "text"
                                  _name "username"
                                  _placeholder "BoardGameGeek username"
                                  attr "aria-label" "BoardGameGeek username"
                                  _maxlength (string BggCollection.MAX_USERNAME_LENGTH)
                                  _autocomplete "off"
                                  attr "spellcheck" "false"
                                  _required ]
                          button [ _type "submit" ] [ str "Get plays" ]
                      ]
                  ]
                  div [ _id "user-plays"; attr "aria-live" "polite" ] []
              ]
              // speed.js marks the results stale while the form has changes they don't show yet, like the finder's
              style [] [
                  rawText
                      "#game-matches { padding: 0 }
                       #game-matches li { list-style: none; margin-bottom: 0.25rem }
                       #game-matches button { width: 100%; margin: 0; padding: 0.4rem 0.75rem; text-align: start }
                       .play { display: grid; grid-template-columns: 1fr 7rem 7rem auto auto; gap: 0.25rem 0.5rem;
                               align-items: end; margin-bottom: 0.75rem }
                       .play > a { align-self: center }
                       .play label { margin: 0; font-size: 0.875rem }
                       .play input:not([type=hidden]), .play button {
                           height: 2.5rem; margin: 0; padding: 0.25rem 0.6rem; font-size: 1rem }
                       .play button { width: auto; font-size: 0.875rem }
                       @media (max-width: 767px) {
                           .play { grid-template-columns: 1fr 1fr auto auto }
                           .play > a { grid-column: 1 / -1 }
                       }
                       .user-plays-tools { display: flex; flex-wrap: wrap; gap: 0.5rem; margin-bottom: 0.5rem }
                       .user-plays-tools input { flex: 1 1 14rem; width: auto; height: 2.5rem; margin: 0 }
                       .user-plays-tools button { width: auto; height: 2.5rem; margin: 0; padding: 0.25rem 0.6rem; font-size: 0.875rem }
                       .user-plays-list { max-height: 24rem; overflow: auto; margin-bottom: var(--pico-spacing) }
                       .user-plays-list table { margin: 0; font-size: 0.875rem }
                       .user-plays-list td, .user-plays-list th { padding: 0.35rem 0.5rem }
                       .user-plays-list td:nth-child(2) { white-space: nowrap }
                       .user-plays-list label { display: flex; align-items: center; margin: 0; font-size: inherit }
                       .user-plays-list label input { flex: none; margin-top: 0 }
                       #user-plays-form button { white-space: nowrap }
                       #results { transition: opacity 0.15s, filter 0.15s }
                       #results.stale { opacity: 0.45; filter: grayscale(1) }
                       #results.stale .incomplete { visibility: hidden }
                       @media (prefers-reduced-motion: reduce) { #results { transition: none } }"
              ]
              div [ _style "position: relative" ] [
                  // Out of the flow, so the spinner doesn't move the results
                  span [ _id "results-status"; _style "position: absolute; top: 0; right: 0" ] []
                  div [ _id "results"; attr "aria-live" "polite" ] [ SpeedView.RenderResults(pathBase, plays) ]
              ]
              script [ _data "path-base" pathBase
                       _data "max-plays" (string SpeedView.MAX_PLAYS)
                       _type "module"; _src $"{pathBase}/js/speed.js?v=2" ] [] ]
