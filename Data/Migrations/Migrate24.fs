module GameTime.Data.Migrations.Migrate24

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Deletes the cached game lists of a dashboard report that was removed, most popular now.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 24L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    delete from CacheItem where Id glob 'dashboard-report:popular-now:players:*';
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 24L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
