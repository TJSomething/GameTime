module GameTime.Data.Migrations.Migrate19

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Adds CacheItem.ExpiresAt (unix seconds, UTC; null means it never expires). DbCache treats an expired row as a miss,
/// and DbCacheCleanupService deletes them; the partial index serves that delete.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 19L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    alter table CacheItem add column ExpiresAt integer null;
                """
                |> conn.ExecuteAsync

            let! _ =
                """
                    create index CacheItem_ExpiresAt on CacheItem (ExpiresAt) where ExpiresAt is not null;
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 19L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
