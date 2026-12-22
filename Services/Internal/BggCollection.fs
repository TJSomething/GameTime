namespace GameTime.Services.Internal

open System
open System.Xml.Linq

/// <summary>
/// the games a BGG user owns, as DbCache keeps it
/// </summary>
type CachedCollection =
    { Username: string
      /// False when BGG has no user by that name
      Found: bool
      GameIds: int array }

module BggCollection =
    /// Bump when CachedCollection changes shape
    let CACHE_VERSION = 1
    let CACHE_TTL = TimeSpan.FromHours 24.0
    let MAX_USERNAME_LENGTH = 64

    /// <summary>
    /// trims a username from the form, or None if it's blank or too long to be one
    /// </summary>
    let normalizeUsername (raw: string) =
        match raw |> Option.ofObj |> Option.map _.Trim() with
        | Some u when u <> "" && u.Length <= MAX_USERNAME_LENGTH -> Some u
        | _ -> None

    /// BGG usernames aren't case-sensitive, so neither is the key
    let cacheKey (username: string) = $"bgg-collection:{username.ToLowerInvariant()}"

    /// <summary>
    /// the BGG URL for the user's owned games: board games and expansions, brief, without stats
    /// </summary>
    let url (username: string) =
        $"https://boardgamegeek.com/xmlapi2/collection?username={Uri.EscapeDataString(username)}&own=1&brief=1"

    /// <summary>
    /// reads a collection response: BGG answers an unknown username with an errors document instead of items
    /// </summary>
    let parse (username: string) (xml: XDocument) =
        let root = xml.Root

        if isNull root || root.Name.LocalName <> "items" then
            { Username = username; Found = false; GameIds = [||] }
        else
            let ids =
                root.Elements(XName.Get "item")
                |> Seq.choose (fun item ->
                    match item.Attribute(XName.Get "objectid") with
                    | null -> None
                    | a ->
                        match Int32.TryParse(a.Value) with
                        | true, id -> Some id
                        | _ -> None)
                |> Seq.distinct
                |> Seq.toArray

            { Username = username; Found = true; GameIds = ids }
