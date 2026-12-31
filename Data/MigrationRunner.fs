module GameTime.Data.MigrationRunner

open System.Data

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Migrations

let mutable isAlreadyInitialized = false

/// the Id of the last migration in safeInit: raise it when adding one
let latestMigration = 24L
        
/// <summary>
/// the Id of the last migration that has run, or None for a new database
/// </summary>
let private lastApplied (conn: IDbConnection) =
    let hasTable =
        conn.ExecuteScalar<int64>("select count(*) from sqlite_master where type = 'table' and name = 'Migration'") > 0L

    if hasTable then
        conn.ExecuteScalar<System.Nullable<int64>>("select max(Id) from Migration") |> Option.ofNullable
    else
        None

/// <summary>
/// whether safeInit would change the database
/// </summary>
let needsMigration (conn: IDbConnection) =
    match lastApplied conn with
    | Some id -> id < latestMigration
    | None -> true

let safeInit (conn: IDbConnection) =
    task {
        if isAlreadyInitialized |> not then
            conn.Open()
            do! Migrate0.Run conn
            do! Migrate1.Run conn
            do! Migrate2.Run conn
            do! Migrate3.Run conn
            do! Migrate4.Run conn
            do! Migrate5.Run conn
            do! Migrate6.Run conn
            do! Migrate7.Run conn
            do! Migrate8.Run conn
            do! Migrate9.Run conn
            do! Migrate10.Run conn
            do! Migrate11.Run conn
            do! Migrate12.Run conn
            do! Migrate13.Run conn
            do! Migrate14.Run conn
            do! Migrate15.Run conn
            do! Migrate16.Run conn
            do! Migrate17.Run conn
            do! Migrate18.Run conn
            do! Migrate19.Run conn
            do! Migrate20.Run conn
            do! Migrate21.Run conn
            do! Migrate22.Run conn
            do! Migrate23.Run conn
            do! Migrate24.Run conn
            let! _ = "PRAGMA foreign_keys = ON;" |> conn.ExecuteAsync
            isAlreadyInitialized <- true
            DapperTypeHandlers.register ()
    }
    |> Async.AwaitTask
    |> Async.RunSynchronously

/// <summary>
/// sets up Dapper without migrating, for read-only mode, after checking that every migration has already run
/// </summary>
let initWithoutMigrating (conn: IDbConnection) =
    if needsMigration conn then
        let appliedText = lastApplied conn |> Option.map string |> Option.defaultValue "none"
        failwith
            $"Read-only mode needs a migrated database, but the last migration applied is {appliedText} \
              and the latest is {latestMigration}. Run once without read-only mode to migrate it."
    
    DapperTypeHandlers.register ()
