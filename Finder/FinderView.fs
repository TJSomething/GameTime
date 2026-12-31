namespace GameTime.Finder

open System.Globalization
open GameTime.Common
open GameTime.Fetching
open Giraffe.ViewEngine

type FinderSpeed =
    { Key: string
      Label: string
      Percentile: int }

type FinderSortOption =
    { Key: string
      Label: string
      Description: string
      Sort: GameFinderSort
      Details: string }

type FinderForm =
    {
        Players: int
        Speed: FinderSpeed
        MinTime: int
        MaxTime: int
        Sort: FinderSortOption
        IncludeExpansions: bool
        /// A BGG username whose owned games the results are limited to
        Collection: string option
    }

/// <summary>
/// where the collection filter stands, which decides what the results area says
/// </summary>
type FinderCollection =
    | NoCollection
    /// In DbCache: how many games the user owns, and how many of those GameTime hasn't fetched
    | CollectionLoaded of username: string * owned: int * notLoaded: int
    /// Not cached, and now being fetched from BGG
    | CollectionPending of username: string
    | CollectionNotFound of username: string
    /// Not cached, and read-only mode can't fetch it
    | CollectionUnavailable of username: string

type FinderView =
    /// Best, Recommended and Not recommended segment colors: distinct in lightness as well as hue
    static member VoteColors =
        [ "Best", "#3730a3"; "Recommended", "#a5b4fc"; "Not recommended", "#ea6a1f" ]

    static member Speeds =
        [ { Key = "veryfast"
            Label = "Very fast"
            Percentile = 10 }
          { Key = "fast"
            Label = "Fast"
            Percentile = 25 }
          { Key = "typical"
            Label = "Typical"
            Percentile = 50 }
          { Key = "slow"
            Label = "Slow"
            Percentile = 75 }
          { Key = "veryslow"
            Label = "Very slow"
            Percentile = 90 } ]

    static member SortOptions =
        [ { Key = "popular"
            Label = "Most played lately"
            Description = "most played lately at this count"
            Sort = Popular
            Details = "This counts the number of unique players per month, totaled over the last 12 months." }
          { Key = "trending"
            Label = "Trending"
            Description = "trending at this count"
            Sort = Trending
            Details =
              "This sort considers the number of unique players per month for each of the last 12 months. Games are \
               scored by how many more players they got in the last 3 months, compared to the 9 months before that. \
               This uses Bayesian weighting, so games with few players will be ranked lower." }
          { Key = "alltime"
            Label = "Most played all-time"
            Description = "most played all-time at this count"
            Sort = PopularAllTime
            Details = "This is the total unique players of this game, ever." }
          { Key = "rating"
            Label = "Highest rated"
            Description = "highest rated"
            Sort = Rating
            Details = "This uses BoardGameGeek's Bayesian BGG Rating." }
          { Key = "fit"
            Label = "Best at this count"
            Description = "best suited to this count"
            Sort = Fit
            Details =
              "This is the percentage of votes that are best or recommended, though recommended votes only count for \
               half. This uses Bayesian weighting, so games with few votes will be ranked lower." }
          { Key = "replayed"
            Label = "Most replayed"
            Description = "most replayed at this count"
            Sort = Replayable
            Details =
              "This is the percentage of players who played a game, then played it again more than 6 months later. \
               This uses Bayesian weighting, so games with few players will be ranked lower." } ]

    static member RenderResults
        (
            pathBase: string,
            query: FinderForm,
            collection: FinderCollection,
            results: GameFinderResult list
        ) =
        let playersText =
            if query.Players = 1 then
                "1 player"
            else
                $"{query.Players} players"

        let collectionText =
            match collection with
            | CollectionLoaded(username, _, _) -> $" from {username}'s collection"
            | _ -> ""

        // Games the user owns that can't be in the results because GameTime hasn't fetched them
        let notLoadedNote =
            match collection with
            | CollectionLoaded(username, owned, notLoaded) when notLoaded > 0 ->
                let games = if owned = 1 then "game" else "games"
                let isntLoaded, they = if notLoaded = 1 then "isn't", "it" else "aren't", "they"

                [ p
                      []
                      [ small
                            []
                            [ str
                                  $"{notLoaded:N0} of the {owned:N0} {games} {username} owns {isntLoaded} loaded in GameTime \
                                yet, so {they} can't show up here." ] ] ]
            | _ -> []

        match collection with
        | CollectionPending username ->
            // find.js polls again while this marker is on the page
            p
                [ _data "collection-pending" "true" ]
                [ str
                      $"Fetching {username}'s collection from BoardGameGeek. Results will show here when it's ready, \
                      which can take a minute. "
                  noscript [] [ str "Reload the page in a minute to see them." ] ]
        | CollectionNotFound username ->
            p
                []
                [ str
                      $"BoardGameGeek has no user named {username}. Check the spelling, or clear the field to search \
                         all games." ]
        | CollectionUnavailable username ->
            p [] [ str $"{username}'s collection can't be fetched right now. Clear the field to search all games." ]
        | CollectionLoaded(username, 0, _) ->
            p [] [ str $"BoardGameGeek lists no owned games for {username}. Their collection may be empty or private." ]
        | _ when List.isEmpty results ->
            div
                []
                [ p
                      []
                      [ str
                            $"No games{collectionText} match {playersText} in {query.MinTime}–{query.MaxTime} minutes. \
                             Try widening the range or changing speed." ]
                  yield! notLoadedNote ]
        | _ ->
            let optFloat (fmt: string) (value: double option) =
                value |> Option.map (fun v -> v.ToString(fmt)) |> Option.defaultValue "—"

            // A stacked bar of each answer's share, with the total so a thin poll stands out
            let votes (r: GameFinderResult) =
                match r.Best, r.Recommended, r.NotRecommended with
                | Some b, Some rec', Some nr when b + rec' + nr > 0 ->
                    let total = b + rec' + nr
                    // Invariant culture: this goes into CSS, which needs a "." decimal separator
                    let share (n: int) =
                        (100.0 * float n / float total).ToString("0.#", CultureInfo.InvariantCulture)

                    let summary = $"{b:N0} best, {rec':N0} recommended, {nr:N0} not recommended"

                    div
                        [ _class "votes" ]
                        [ div
                              [ attr "role" "img"
                                attr "aria-label" summary
                                _title summary
                                _class "votes__bar" ]
                              [ for n, (_, color) in List.zip [ b; rec'; nr ] FinderView.VoteColors do
                                    span [ _style $"width: {share n}%%; background: {color}" ] [] ]
                          small [ _class "votes__total" ] [ str $"{total:N0} votes" ] ]
                | _ -> str "—"

            let expansionsNote =
                if query.IncludeExpansions then
                    ""
                else
                    ", leaving out expansions"

            div
                []
                [ p
                      [ _class "results__summary" ]
                      [ str
                            $"{List.length results} games{collectionText} for {playersText} in {query.MinTime}–{query.MaxTime} minutes \
                            at a {query.Speed.Label.ToLowerInvariant()} pace, {query.Sort.Description} first{expansionsNote}. {query.Sort.Details}" ]
                  yield! notLoadedNote
                  p
                      [ _class "votes-key" ]
                      [ str $"Votes for {playersText}:"
                        for label, color in FinderView.VoteColors do
                            span
                                [ _class "votes-key__answer" ]
                                [ span
                                      [ attr "aria-hidden" "true"
                                        _class "votes-key__color"
                                        _style $"background: {color}" ]
                                      []
                                  str label ] ]
                  figure
                      [ _class "overflow-auto" ]
                      [ table
                            [ _class "striped" ]
                            [ thead
                                  []
                                  [ tr
                                        []
                                        [ th [] [ str "Game" ]
                                          th [] [ str "Est. time" ]
                                          th
                                              [ _title
                                                    $"Share of BGG poll votes for Best, Recommended and Not recommended at {playersText}" ]
                                              [ str "Votes" ]
                                          th [] [ str "Weight" ]
                                          th [] [ str "Rating" ]
                                          th
                                              [ _title
                                                    $"The part of Recent players from the last {GameFinderQuery.LATEST_MONTHS} of its \
                                             {GameFinderQuery.RECENT_MONTHS} months. Trending compares these with the months before." ]
                                              [ str $"Last {GameFinderQuery.LATEST_MONTHS} months" ]
                                          th
                                              [ _title
                                                    $"BGG users who logged a play with {playersText}, counted once per month, \
                                             over the {GameFinderQuery.RECENT_MONTHS} months before the game's plays were last fetched" ]
                                              [ str "Recent players" ]
                                          th
                                              [ _title $"Distinct BGG users who ever logged a play with {playersText}" ]
                                              [ str "All-time players" ]
                                          th
                                              [ _title
                                                    $"Share of BGG users who logged a play with {playersText} again at least 6 months \
                                             after their first, among those whose first was over a year before the last fetch" ]
                                              [ str "Back after 6 mo" ]
                                          th [ _title $"Logged plays with {playersText}" ] [ str "Plays" ] ] ]
                              tbody
                                  []
                                  [ for r in results do
                                        tr
                                            []
                                            [ td
                                                  []
                                                  [ a
                                                        [ _href $"{pathBase}/game/{r.Id}" ]
                                                        [ match r.YearPublished with
                                                          | Some y when y <> 0 -> str $"{r.Title} ({y})"
                                                          | _ -> str r.Title ]
                                                    match r.ExpansionId, r.ExpansionTitle with
                                                    | Some id, Some title ->
                                                        br []

                                                        small
                                                            []
                                                            [ str $"{playersText} with "
                                                              a [ _href $"{pathBase}/game/{id}" ] [ str title ] ]
                                                    | _ -> () ]
                                              td [] [ str $"{r.PlayTime} min" ]
                                              td [] [ votes r ]
                                              td [] [ str (optFloat "0.00" r.AverageWeight) ]
                                              td [] [ str (optFloat "0.0" r.BayesAverageRating) ]
                                              td [] [ str $"{r.LatestPlayers:N0}" ]
                                              td [] [ str $"{r.RecentPlayers:N0}" ]
                                              td [] [ str $"{r.UniquePlayers:N0}" ]
                                              td
                                                  []
                                                  [ match r.ReturnedUsers, r.ReturnEligibleUsers with
                                                    | Some returned, Some eligible when eligible > 0 ->
                                                        str (
                                                            (100.0 * float returned / float eligible)
                                                                .ToString("0", CultureInfo.InvariantCulture)
                                                            + "%"
                                                        )
                                                    | _ -> str "—" ]
                                              td [] [ str $"{r.PlayCount:N0}" ] ] ] ] ] ]

    static member Render
        (
            pathBase: string,
            query: FinderForm,
            collection: FinderCollection,
            results: GameFinderResult list
        ) =
        let numberInput (name: string) (labelText: string) (value: int) (attrs: XmlAttribute list) =
            label
                []
                [ str labelText
                  input ([ _type "number"; _name name; _value (string value); _required ] @ attrs) ]

        BaseView.Render
            pathBase
            "Find a game - GameTime"
            [ h2 [] [ str "Find a game for your time slot" ]
              p
                  []
                  [ str
                        "Estimates are based on play lengths logged on BoardGameGeek for the chosen player count. \
                       Group speed picks which share of logged plays finished within the time: a typical group is the \
                       50th percentile (the median), a slow group the 75th percentile, etc. "
                    str $"Only games with at least {GameFinderQuery.MIN_PLAYS} logged plays at that count are shown." ]
              p
                  []
                  [ str "Already have a game in mind? "
                    a [ _href $"{pathBase}/lookup" ] [ str "Look up its play times" ]
                    str ". Not sure of your group's speed? "
                    a [ _href $"{pathBase}/speed" ] [ str "Estimate it from a few plays" ]
                    str "." ]
              form
                  [ _method "get"; _action $"{pathBase}/"; _id "finder"; _class "finder" ]
                  [ div
                        [ _class "grid" ]
                        [ numberInput "players" "Players" query.Players [ _min "1"; _max "12" ]
                          label
                              []
                              [ str "Group speed"
                                select
                                    [ _name "speed" ]
                                    [ for s in FinderView.Speeds do
                                          option
                                              [ _value s.Key
                                                if s.Key = query.Speed.Key then
                                                    _selected ]
                                              [ str $"{s.Label} ({s.Percentile}th percentile)" ] ] ]
                          numberInput "min" "Min minutes" query.MinTime [ _min "0"; _max "1440"; _step "5" ]
                          numberInput "max" "Max minutes" query.MaxTime [ _min "0"; _max "1440"; _step "5" ]
                          label
                              []
                              [ str "Sort by"
                                select
                                    [ _name "sort" ]
                                    [ for o in FinderView.SortOptions do
                                          option
                                              [ _value o.Key
                                                if o.Key = query.Sort.Key then
                                                    _selected ]
                                              [ str o.Label ] ] ] ]
                    // An unchecked box isn't submitted, so this says it was unchecked rather than left out of the link,
                    // which means on. find.js sends one value instead of both.
                    input [ _type "hidden"; _name "expansions"; _value "off" ]
                    label
                        []
                        [ input
                              [ _type "checkbox"
                                _name "expansions"
                                _value "on"
                                if query.IncludeExpansions then
                                    _checked ]
                          str "Include expansions" ]
                    label
                        [ _id "finder-collection-label"
                          _class "finder__collection-label"
                          _for "finder-collection" ]
                        [ str "Only games owned by" ]
                    // find.js searches when this is submitted rather than on each keystroke, so a half-typed name
                    // doesn't fetch someone else's collection. The button says so, and find.js fills it in while
                    // there's a name to apply.
                    div
                        [ _id "finder-collection-group"; attr "role" "group" ]
                        [ input
                              [ _type "text"
                                _id "finder-collection"
                                _name "collection"
                                _placeholder "BoardGameGeek username (optional)"
                                _maxlength (string BggCollection.MAX_USERNAME_LENGTH)
                                _autocomplete "off"
                                attr "spellcheck" "false"
                                attr "aria-describedby" "finder-collection-help"
                                _value (query.Collection |> Option.defaultValue "") ]
                          // Only find.js can clear the field, so it shows this while there's a name to clear
                          button
                              [ _type "button"
                                _id "finder-collection-clear"
                                _class "secondary outline"
                                _hidden ]
                              [ str "Clear" ]
                          button [ _type "submit"; _id "finder-collection-apply"; _class "outline" ] [ str "Apply" ] ]
                    small
                        [ _id "finder-collection-help"; _class "finder__help" ]
                        [ str "Press Enter or Apply to filter by this collection." ]
                    noscript [] [ button [ _type "submit" ] [ str "Search" ] ] ]
              // find.js marks the results stale while the form describes another search than the one they're for
              div
                  [ _class "results-frame" ]
                  [
                    // find.js marks this aria-busy while loading, so Pico draws its spinner here
                    span [ _id "results-status"; _class "results-frame__status" ] []
                    div
                        [ _id "results"; _class "results"; attr "aria-live" "polite" ]
                        [ FinderView.RenderResults(pathBase, query, collection, results) ] ]
              script
                  [ _data "path-base" pathBase
                    _type "module"
                    _src $"{pathBase}/js/find.js?v=4" ]
                  [] ]
