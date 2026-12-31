namespace GameTime.Accounts

open GameTime.Fetching
open Giraffe.ViewEngine

/// Shows what's being fetched from BGG and what's waiting
type QueueView =
    /// The most entries to show from each list, since one collection can queue thousands of games
    static member MAX_SHOWN = 20

    /// The games that will be shown, which are the ones to look up titles for
    static member ShownGameIds(queues: FetchQueues) =
        [ queues.GamesInProgress; queues.GamesWaitingForInfo; queues.GamesWaitingForPlays ]
        |> List.collect (List.truncate QueueView.MAX_SHOWN)
        |> List.map _.Id
        |> List.distinct
        |> List.toArray

    /// <param name="titles">the titles that are known, by game ID</param>
    static member Render(pathBase: string, queues: FetchQueues, titles: Map<int, string>) =
        let renderList (heading: string) (entries: 'T list) (renderEntry: 'T -> XmlNode list) =
            let hidden = entries.Length - QueueView.MAX_SHOWN

            [ h3 [] [ str $"{heading} ({entries.Length})" ]
              if entries.IsEmpty then
                  p [] [ str "None" ]
              else
                  ol [] [ for entry in List.truncate QueueView.MAX_SHOWN entries -> li [] (renderEntry entry) ]
              if hidden > 0 then
                  p [] [ str $"and {hidden} more" ] ]

        let renderGame (showStage: bool) (job: ActiveJob) =
            let notes =
                [ if showStage then
                      if job.Stage = FetchingInfo then "getting info" else "getting plays"
                  if job.Priority = FetchPriority.UserRequested then "requested by a visitor" ]

            [ a [ _href $"{pathBase}/game/{job.Id}" ] [
                  str (titles |> Map.tryFind job.Id |> Option.defaultValue $"Game #{job.Id}")
              ]
              if not notes.IsEmpty then
                  small [] [ str $""" ({String.concat ", " notes})""" ] ]

        let renderUser (username: string, isFetching: bool) =
            [ str username
              if isFetching then small [] [ str " (being fetched)" ] ]

        section [ _id "queues"; _style "margin-top: calc(2 * var(--pico-spacing))" ] [
            h2 [] [ str "Fetch queues" ]
            p [] [
                str "What GameTime is fetching from BoardGameGeek, as of when this page loaded. "
                a [ _href $"{pathBase}/login" ] [ str "Refresh" ]
            ]
            yield! renderList "Games being fetched" queues.GamesInProgress (renderGame true)
            yield! renderList "Games waiting for info" queues.GamesWaitingForInfo (renderGame false)
            yield! renderList "Games waiting for plays" queues.GamesWaitingForPlays (renderGame false)
            yield! renderList "Collections" queues.Collections renderUser
            yield! renderList "Users' plays" queues.UserPlays renderUser
        ]

    static member RenderReadOnly() =
        section [ _id "queues"; _style "margin-top: calc(2 * var(--pico-spacing))" ] [
            h2 [] [ str "Fetch queues" ]
            p [] [ str "Nothing is fetched in read-only mode." ]
        ]
