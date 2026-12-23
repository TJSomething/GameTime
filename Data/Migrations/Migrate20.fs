module GameTime.Data.Migrations.Migrate20

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Deletes the cached game lists of a dashboard report that was removed, "recent most played" by player count. They
/// never expire, so DbCacheCleanupService leaves them.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 20L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    delete from CacheItem where Id glob 'dashboard-report:recent-most-played:players:*';
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 20L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
