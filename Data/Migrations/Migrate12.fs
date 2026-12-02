module GameTime.Data.Migrations.Migrate12

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 12L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()
                
            let! _ =
                """
                    drop table CacheItem
                """
                |> conn.ExecuteAsync
            
            let! _ =
                """
                create table CacheItem
                (
                    Id text primary key not null,
                    Version int not null,
                    Data blob not null
                )
                """
                |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 12L }
                } |> conn.InsertAsync
            
            transaction.Commit()

        return ()
    }
