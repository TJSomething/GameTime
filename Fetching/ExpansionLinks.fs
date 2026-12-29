/// Which games an expansion is for, from its BGG info
module GameTime.Fetching.ExpansionLinks

open System.Data
open System.Xml.Linq
open System.Xml.XPath

open GameTime.Data
open GameTime.Fetching.XmlUtils

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// <summary>
/// the IDs of the games an item expands. BGG links games and their expansions both ways with the same link type, and
/// marks the expansion's side as inbound.
/// </summary>
/// <param name="item">the game's item element, or null when BGG didn't return the game</param>
let getBaseGameIds (item: XElement) =
    item
    |> Option.ofObj
    |?> _.XPathSelectElements("link[@type=\"boardgameexpansion\"][@inbound=\"true\"]")
    |> Option.toList
    |> Seq.concat
    |> Seq.choose (attrInt "." "id")
    |> Seq.distinct
    |> Seq.toList

/// <summary>
/// replaces the games an expansion is linked to, so links that were removed on BGG don't outlive a refetch
/// </summary>
let replaceBaseGames (db: DbContext) (txn: IDbTransaction) (expansionId: int) (gameIds: int list) =
    task {
        let conn = db.GetConnection()

        let! _ =
            conn.ExecuteAsync(
                "delete from GameExpansion where ExpansionId = @ExpansionId",
                {| ExpansionId = expansionId |},
                txn)

        if not gameIds.IsEmpty then
            let! _ =
                conn.ExecuteAsync(
                    "insert into GameExpansion (GameId, ExpansionId) values (@GameId, @ExpansionId)",
                    [ for gameId in gameIds -> {| GameId = gameId; ExpansionId = expansionId |} ],
                    txn)
            ()
    }
