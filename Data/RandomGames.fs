module GameTime.Data.RandomGames

open GameTime.Data

// This can't be opened before Data or the app crashes
open Dapper

/// <summary>
/// picks different games at random, as if by drawing random plays until there are enough games, so a game with twice the
/// plays is twice as likely to come first. There are fewer when not enough games have plays.
/// </summary>
/// <param name="onlyBoardGames">leaves out what the finder does: anything but board games and expansions, and BGG's
/// entry for unpublished prototypes</param>
let pickByPlays (db: DbContext) (count: int) (onlyBoardGames: bool) =
    task {
        // Play is grouped by game, so it has no row numbers to draw from. This reads every game instead, which takes tens
        // of milliseconds. Sorting by -ln(u) / weight, with u random from 0 to 1, draws by weight without repeats
        // (Efraimidis and Spirakis). Shifting random() right by 11 bits leaves 53, which a double holds exactly.
        let! ids =
            db.GetConnection().QueryAsync<int>(
                """
                select Id
                from (
                    select Id
                    from Game
                    where FetchedPlays > 0
                        and (not @OnlyBoardGames or (ItemType is not null and Id <> @PrototypeId))
                    order by -ln((((random() >> 11) & 0x1FFFFFFFFFFFFF) + 1) / 9007199254740992.0) / FetchedPlays
                ) as Shuffled
                -- FetchedPlays includes plays logged without a length, which aren't stored
                where exists (select 1 from Play where Play.GameId = Shuffled.Id)
                limit @Count
                """,
                {| Count = count
                   OnlyBoardGames = onlyBoardGames
                   PrototypeId = Entities.Game.UNPUBLISHED_PROTOTYPE_ID |})

        return List.ofSeq ids
    }
