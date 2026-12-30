module GameTime.Data.Migrations.Migrate22

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data
open GameTime.Data.Entities

/// Adds GameXml, the XML BGG sent for each game, so fields that GameTime doesn't read yet can be added later without
/// refetching every game, and sets up the version 6 upgrade that fills it in.
///
/// - It's packed by GameXmlCodec with a dictionary from XmlDictionary, which is kept in the database so that a copy of
///   the database can be read by itself.
/// - FetchedAt is unix seconds, UTC, like CacheItem.ExpiresAt. The dates in Game are local time without saying so.
/// - It's apart from Game so that reading games doesn't have to skip over it.
/// - BGG sends nothing for games without an ItemType, so there's nothing to refetch them for.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 22L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create table XmlDictionary
                    (
                        Id integer primary key not null,
                        Data blob not null
                    );

                    create table GameXml
                    (
                        GameId integer primary key not null,
                        DictionaryId int not null references XmlDictionary (Id),
                        FetchedAt int not null,
                        Data blob not null
                    );
                """
                |> conn.ExecuteAsync

            // The number is spelled out because this has to stay the first dictionary when CURRENT_DICTIONARY changes
            let! _ =
                conn.ExecuteAsync(
                    "insert into XmlDictionary (Id, Data) values (1, @Data)",
                    {| Data = GameXmlCodec.bundledDictionary 1 |})

            let! _ =
                "update Game set UpdateVersion = 6 where UpdateVersion = 5 and ItemType is null;"
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 22L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
