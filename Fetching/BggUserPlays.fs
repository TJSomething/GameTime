namespace GameTime.Fetching

open System
open System.Threading.Tasks
open System.Xml.Linq
open GameTime.Data
open GameTime.Fetching.XmlUtils

/// A play a BGG user logged with a length and players
[<CLIMutable>]
type BggUserPlay =
    { GameId: int
      Players: int
      Minutes: int
      /// yyyy-MM-dd as BGG gives it
      Date: string
      /// Who played, leaving out players logged without a name
      Names: string array }

/// <summary>
/// a BGG user's latest plays, as DbCache keeps them
/// </summary>
[<CLIMutable>]
type CachedUserPlays =
    { Username: string
      /// False when BGG has no user by that name
      Found: bool
      /// Entries in the user's BGG log
      Total: int
      /// How many of those were read, latest first
      Read: int
      /// The ones read that can be used, latest first
      Plays: BggUserPlay array }

module BggUserPlays =
    /// Each page is a request that others wait behind, so stop at enough plays or this many pages
    let MAX_PAGES = 5
    let ENOUGH_PLAYS = 100
    let private PAGE_SIZE = 100

    /// Short, since people come here after logging a play, and it holds the names of who they played with
    let Cache: DbCache.CacheEntry<string, CachedUserPlays> =
        { Key = fun username -> $"bgg-user-plays:{username.ToLowerInvariant()}"
          Version = 1
          Ttl = Some(TimeSpan.FromHours 1.0) }

    let url (username: string) (page: int) =
        $"https://boardgamegeek.com/xmlapi2/plays?username={Uri.EscapeDataString(username)}&page={page}"

    /// None if it can't be compared: no length or players, unfinished, or several plays in one entry, where the length
    /// could be for one or all of them
    let private parsePlay (play: XElement) =
        let players =
            play.Elements(XName.Get "players") |> Seq.collect _.Elements(XName.Get "player") |> Seq.toArray

        match attrInt "item" "objectid" play, attrInt "." "length" play with
        | Some gameId, Some minutes when
            minutes > 0
            && players.Length > 0
            && attrInt "." "quantity" play |> Option.defaultValue 1 = 1
            && attrInt "." "incomplete" play |> Option.defaultValue 0 = 0
            ->
            Some
                { GameId = gameId
                  Players = players.Length
                  Minutes = minutes
                  Date = attrStr "." "date" play |> Option.defaultValue ""
                  Names =
                    players
                    |> Array.choose (fun p ->
                        [ "name"; "username" ]
                        |> List.tryPick (fun a -> attrStr "." a p |> Option.filter (String.IsNullOrWhiteSpace >> not))) }
        | _ -> None

    /// <summary>
    /// reads the user's latest plays, page by page
    /// </summary>
    let fetch (download: string -> Task<XDocument>) (username: string) =
        task {
            let mutable result =
                { Username = username; Found = true; Total = 0; Read = 0; Plays = [||] }
            let mutable page = 1

            while page > 0 do
                let! xml = download (url username page)
                let root = xml.Root

                // BGG answers an unknown username with an error message instead of plays
                if isNull root || root.Name.LocalName <> "plays" then
                    result <- { result with Found = result.Read > 0 }
                    page <- 0
                else
                    let entries = root.Elements(XName.Get "play") |> Seq.toArray

                    result <-
                        { result with
                            Total = attrInt "." "total" root |> Option.defaultValue 0
                            Read = result.Read + entries.Length
                            Plays = Array.append result.Plays (Array.choose parsePlay entries) }

                    page <-
                        if entries.Length < PAGE_SIZE || page = MAX_PAGES || result.Plays.Length >= ENOUGH_PLAYS then
                            0
                        else
                            page + 1

            return result
        }
