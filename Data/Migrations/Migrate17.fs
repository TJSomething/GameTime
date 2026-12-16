module GameTime.Data.Migrations.Migrate17

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Adds Game.FetchAttempts, so the idle job can stop retrying a game whose fetch keeps failing. Every game starts at 0,
/// so games already stuck get the full number of retries.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 17L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            use transaction = conn.BeginTransaction()

            let! _ = "alter table Game add column FetchAttempts int not null default 0;" |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 17L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
