/// <summary>
/// the XML BGG last sent for each game, for reading fields that aren't in Game without fetching it again
/// </summary>
module GameTime.Data.GameXml

open System
open System.Collections.Concurrent
open System.Data
open System.Xml.Linq

// This can't be opened before Data or the app crashes (see GameFinderQuery)
open Dapper

/// Dictionaries never change once stored, so each is read once
let private dictionaries = ConcurrentDictionary<int, byte array>()

let private getDictionary (db: DbContext) (txn: IDbTransaction) (id: int) =
    task {
        match dictionaries.TryGetValue id with
        | true, data -> return data
        | false, _ ->
            let! data =
                db.GetConnection().QuerySingleAsync<byte array>(
                    "select Data from XmlDictionary where Id = @Id",
                    {| Id = id |},
                    txn)

            dictionaries[id] <- data
            return data
    }

/// <summary>
/// replaces the XML stored for a game, or deletes it when BGG didn't return the game, so what's stored always matches
/// the rest of the game's info
/// </summary>
/// <param name="item">the game's item element, or null when BGG didn't return the game</param>
let replace (db: DbContext) (txn: IDbTransaction) (gameId: int) (item: XElement) =
    task {
        let conn = db.GetConnection()

        if isNull item then
            let! _ = conn.ExecuteAsync("delete from GameXml where GameId = @GameId", {| GameId = gameId |}, txn)
            ()
        else
            let! dictionary = getDictionary db txn GameXmlCodec.CURRENT_DICTIONARY

            let! _ =
                conn.ExecuteAsync(
                    """
                    insert or replace into GameXml (GameId, DictionaryId, FetchedAt, Data)
                    values (@GameId, @DictionaryId, @FetchedAt, @Data)
                    """,
                    {| GameId = gameId
                       DictionaryId = GameXmlCodec.CURRENT_DICTIONARY
                       FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                       Data = GameXmlCodec.pack dictionary item |},
                    txn)
            ()
    }

/// <summary>
/// the item element BGG last sent for a game, or None if it isn't stored
/// </summary>
let tryGet (db: DbContext) (gameId: int) =
    task {
        let! rows =
            db.GetConnection().QueryAsync<struct (int64 * byte array)>(
                "select DictionaryId, Data from GameXml where GameId = @GameId",
                {| GameId = gameId |})

        match Seq.tryHead rows with
        | None -> return None
        | Some(dictionaryId, data) ->
            let! dictionary = getDictionary db null (int dictionaryId)
            return Some(GameXmlCodec.unpack dictionary data)
    }
