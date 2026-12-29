module GameTime.Data.Migrations.Migrate21

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Adds GameExpansion, which games each expansion is for, so the finder can show a game at player counts that only an
/// expansion supports, and sets up the version 5 upgrade that fills it in.
///
/// - The links come from the expansions' BGG info, so only expansions need refetching. Everything else on version 4
///   would get the same answer from a version 5 refetch, so it moves straight to version 5.
/// - The primary key serves the finder's lookups by game, and the index serves replacing an expansion's links.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 21L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create table GameExpansion
                    (
                        GameId int not null,
                        ExpansionId int not null,
                        primary key (GameId, ExpansionId)
                    ) without rowid;

                    create index IX_GameExpansion_ExpansionId on GameExpansion (ExpansionId);
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    update Game set UpdateVersion = 5
                    where UpdateVersion = 4 and ItemType is not 'boardgameexpansion';
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 21L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
