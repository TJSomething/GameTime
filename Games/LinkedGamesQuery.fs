/// The games on the other side of a game's expansion links
module GameTime.Games.LinkedGamesQuery

open GameTime.Data
open GameTime.Data.Entities

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// A game or expansion linked to the one being shown. Only the ID is known until GameTime has fetched it.
[<CLIMutable>]
type LinkedGame =
    { Id: int
      Title: string option
      YearPublished: int option
      BoxMinPlayers: int option
      BoxMaxPlayers: int option }

/// Lists the wanted side of the links whose other side is the game, most owned first. The column names are only ever
/// the ones below, never input.
let private getLinked (db: DbContext) (wantedColumn: string) (gameColumn: string) (gameId: int) =
    task {
        // language=sql
        let! games =
            db.GetConnection().QueryAsync<LinkedGame>(
                $"""
                select l.{wantedColumn} as Id, g.Title, g.YearPublished, g.BoxMinPlayers, g.BoxMaxPlayers
                from GameExpansion l
                left join Game g on g.Id = l.{wantedColumn}
                where l.{gameColumn} = @GameId
                order by coalesce(g.Owned, 0) desc, l.{wantedColumn}
                """,
                {| GameId = gameId |})

        PreserveRecordFields<LinkedGame>
        return Seq.toList games
    }

/// <summary>
/// the expansions for a game. Links come from the expansions' info, so this only has ones that GameTime has fetched.
/// </summary>
let getExpansions (db: DbContext) (gameId: int) = getLinked db "ExpansionId" "GameId" gameId

/// <summary>
/// the games an expansion is for, which GameTime may not have fetched
/// </summary>
let getBaseGames (db: DbContext) (expansionId: int) = getLinked db "GameId" "ExpansionId" expansionId
