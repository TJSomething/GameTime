namespace GameTime.Games

open GameTime.Common
open GameTime.Games.LinkedGamesQuery
open System
open Giraffe.ViewEngine
open Giraffe.ViewEngine.Accessibility
open Humanizer

type ListingView =
    static let renderTable (cells: string seq seq) =
        [ table
              [ _class "striped" ]
              [ thead
                    []
                    [ tr
                          []
                          (seq {
                              for header in Seq.head cells do
                                  yield (th [] [ str header ])
                           }
                           |> Seq.toList) ]
                tbody
                    []
                    (seq {
                        for row in Seq.tail cells do
                            yield
                                tr
                                    []
                                    (seq {
                                        for cell in row do
                                            yield td [] [ str cell ]
                                     }
                                     |> Seq.toList)
                     }
                     |> Seq.toList) ] ]
        
    /// Shows an em dash for 0 players, which means that whoever logged the plays didn't say who played. It's done here
    /// because the percentile table is cached with the 0 in it.
    static let dashUnknownPlayers (cells: string seq seq) =
        cells
        |> Seq.map (fun row ->
            match List.ofSeq row with
            | "0" :: rest -> Seq.ofList ("\u2014" :: rest)
            | row -> Seq.ofList row)

    static let playerCountText (min: int) (max: int) =
        match min, max with
        | 1, 1 -> "1 player"
        | x, y when x = y -> $"{x} players"
        | x, y -> $"{x} to {y} players"

    /// A box's player counts, if BGG has them; it gives 0 for unknown
    static let knownRange (minPlayers: int option) (maxPlayers: int option) =
        match minPlayers, maxPlayers with
        | Some min, Some max when min > 0 && max >= min -> Some(min, max)
        | _ -> None

    /// A table of linked games, or nothing if there aren't any
    static let renderLinkedGames
        (pathBase: string)
        (heading: string)
        (note: LinkedGame -> string option)
        (games: LinkedGame list)
        =
        let gamesTable (games: LinkedGame list) =
            div [ _class "overflow-auto" ] [
                table [ _class "striped" ] [
                    thead [] [ tr [] [ th [] [ str "Game" ]; th [] [ str "Official player count" ] ] ]
                    tbody [] [
                        for g in games do
                            let title = g.Title |> Option.defaultValue $"Game #{g.Id}"

                            let players =
                                match knownRange g.BoxMinPlayers g.BoxMaxPlayers with
                                | Some(min, max) -> playerCountText min max
                                | None -> "\u2014"

                            tr [] [
                                td [] [
                                    a [ _href $"{pathBase}/game/{g.Id}" ] [
                                        match g.YearPublished with
                                        | Some y when y <> 0 -> str $"{title} ({y})"
                                        | _ -> str title
                                    ]
                                ]
                                td [] [
                                    match note g with
                                    | Some n -> str $"{players} ({n})"
                                    | None -> str players
                                ]
                            ]
                    ]
                ]
            ]

        match games with
        | [] -> []
        | _ ->
            let shown, folded = games |> List.splitAt (min games.Length ListingView.MAX_LINKED_SHOWN)

            [ h2 [] [ str heading ]
              gamesTable shown
              if not folded.IsEmpty then
                  details [] [
                      summary [] [ str $"Show {folded.Length:N0} more" ]
                      gamesTable folded
                  ] ]

    /// How many linked games to list before folding the rest
    static member MAX_LINKED_SHOWN = 10

    /// <summary>
    /// the player counts that an expansion's box covers and its base game's doesn't, such as "5–6", or None if
    /// there aren't any or either range is unknown
    /// </summary>
    static member AddedPlayerCounts(baseMin: int option, baseMax: int option, expansionMin: int option, expansionMax: int option) =
        match knownRange baseMin baseMax, knownRange expansionMin expansionMax with
        | Some(baseMin, baseMax), Some(expansionMin, expansionMax) ->
            let counts =
                [ expansionMin, min expansionMax (baseMin - 1)
                  max expansionMin (baseMax + 1), expansionMax ]
                |> List.filter (fun (first, last) -> first <= last)
                |> List.map (fun (first, last) -> if first = last then $"{first}" else $"{first}\u2013{last}")

            if counts.IsEmpty then None else Some(String.concat ", " counts)
        | _ -> None

    static member Render
        (
            id: int,
            pathBase: string,
            status: string,
            title: string,
            year: int option,
            minPlayers: int option,
            maxPlayers: int option,
            updatedAt: string,
            playCount: int,
            totalPlays: int,
            averagePlayTime: float,
            percentileTable: string seq seq,
            monthlyPlayTable: string seq seq,
            playerCountRatingTable: string seq seq,
            timeLeft: TimeSpan option,
            otherGamesAheadOfThisOne: int option,
            usersRated: int option,
            bayesAverageRating: double option,
            averageWeight: double option,
            expansions: LinkedGame list,
            baseGames: LinkedGame list
        ) =
        let expansionNote (e: LinkedGame) =
            ListingView.AddedPlayerCounts(minPlayers, maxPlayers, e.BoxMinPlayers, e.BoxMaxPlayers)
            |> Option.map (fun counts -> $"adds {counts}")

        let baseGameNote (b: LinkedGame) =
            ListingView.AddedPlayerCounts(b.BoxMinPlayers, b.BoxMaxPlayers, minPlayers, maxPlayers)
            |> Option.map (fun counts -> $"this adds {counts}")

        let statusBody =
            (match status with
             | "Loaded" ->
                 [ h1
                       []
                       [ match year with
                         | Some y when y <> 0 -> str $"{title} ({y})"
                         | _ -> str title ] ]
                 @ (match bayesAverageRating with
                    | Some rating ->
                        [ p [] [ str $"Geek rating: {rating:N2} / 10" ] ]
                    | _ -> [])
                 @ (match usersRated with
                    | Some count ->
                        [ p [] [ str $"Number of ratings: {count:N0}" ] ]
                    | _ -> [])
                 @ (match averageWeight with
                    | Some rating ->
                        [ p [] [ str $"Weight: %.2f{rating} / 5" ] ]
                    | _ -> [])
                 @ (match minPlayers, maxPlayers with
                    | Some min, Some max ->
                        [ p [] [ str $"Official player count: {playerCountText min max}" ] ]
                    | _ -> [])
                   @ [ p [] [ a [ _href $"https://boardgamegeek.com/boardgame/{id}/" ] [ str "BGG page" ] ]
                       p [] [ str $"Plays: {playCount:N0}" ]
                       p [] [ str $"Average play time: %.0f{averagePlayTime}" ]
                       h2 [] [ str "Player counts" ]
                       div [ _class "overflow-auto" ] (renderTable playerCountRatingTable)
                       h2 [] [ str "Percentiles for play time (minutes)" ]
                       div [ _class "overflow-auto" ] (percentileTable |> dashUnknownPlayers |> renderTable)
                       h2 [] [ str "Plays per month" ]
                       div [ _class "overflow-auto" ] (monthlyPlayTable |> dashUnknownPlayers |> renderTable)
                       yield! renderLinkedGames pathBase "Expansions" expansionNote expansions
                       yield! renderLinkedGames pathBase "Expansion for" baseGameNote baseGames
                       p [] [ str $"Updated at: {updatedAt}" ] ]
             | "Loading" ->
                 List.concat
                     [ [ h1 [] [ str title ] ]
                       (if totalPlays = 0 then
                            [ p [] [ str "Waiting for game to start loading plays..." ] ]
                        else
                            [ p [] [ str $"Loading plays: {playCount:N0} / {totalPlays:N0}" ] ])
                       (match otherGamesAheadOfThisOne with
                        | Some 1 -> [ p [] [ str "There is 1 game ahead of this one." ] ]
                        | None
                        | Some 0 -> []
                        | Some count -> [ p [] [ str $"There are {count} games ahead of this one." ] ])
                       (match timeLeft with
                        | Some t -> [ p [] [ str $"Time left: {t.Humanize(precision = 2)}" ] ]
                        | None -> [])
                       [ progress [ _value $"{playCount}"; _max $"{totalPlays}" ] [] ]
                       [ script [] [ rawText "setTimeout(() => location.reload(), 10000);" ] ] ]
             | "Unavailable" ->
                 [ h1 [] [ str title ]
                   p [] [ str "This game hasn't been loaded, and GameTime can't load new games right now." ] ]
             | "Initial" ->
                 [ p [] [ str "Loading..." ]
                   article [ _ariaBusy "true" ] []
                   script [] [ rawText "setTimeout(() => location.reload(), 10000);" ] ]
             | _ -> [])

        // Em dash
        BaseView.Render pathBase $"{title} \u2014 GameTime" statusBody
