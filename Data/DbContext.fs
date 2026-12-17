namespace GameTime.Data

open System
open System.Data
open Dapper
open Dapper.FSharp.SQLite
open GameTime.Data.Entities
open GameTime.Services.Identity
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Configuration

module private DbConfig =
    // Read once instead of rebuilding configuration for every DbContext (one per request)
    let settings =
        lazy (
            let conf =
                ConfigurationBuilder()
                    .AddJsonFile("settings.json", optional = true)
                    .AddEnvironmentVariables("GAMETIME_")
                    .Build()
            let connStr = conf["sqliteConnectionString"]
            let readOnly = conf.GetValue<bool>("ReadOnly", false)
            match box conf with
            | :? IDisposable as d -> d.Dispose()
            | _ -> ()
            
            let connStr =
                if readOnly then
                    // Let SQLite itself refuse any write that slips past the app's read-only checks
                    let builder = SqliteConnectionStringBuilder(connStr)
                    builder.Mode <- SqliteOpenMode.ReadOnly
                    builder.ToString()
                else
                    connStr
            
            connStr, readOnly)

type DbContext() =
    let mutable connection: SqliteConnection option = None
    
    member this.Game = table<Game>
    member this.Play = table<Play>
    member this.PlayerCountVote = table<PlayerCountVote>
    member this.PlayAmountStats = table<PlayAmountStats>
    member this.PlayerReturnStats = table<PlayerReturnStats>
    member this.PlayTimePercentile =
        PreserveRecordFields<PlayTimePercentile>
        table<PlayTimePercentile>
    member this.CacheItem = table<CacheItem>
    member this.AppUser =
        PreserveRecordFields<AppUser>
        table<AppUser>
    member this.Report = table<Report>
    
    /// <summary>
    /// whether the server is in read-only mode, where the database is opened read-only
    /// </summary>
    member this.IsReadOnly = snd DbConfig.settings.Value

    member this.GetConnection() =
        match connection with
        | Some conn when conn.State = ConnectionState.Open -> conn
        | old ->
            // Dispose a closed/broken connection before replacing it so its native handle isn't left to the finalizer
            old |> Option.iter _.Dispose()
            let connectionString, readOnly = DbConfig.settings.Value
            let newConn = new SqliteConnection(connectionString)
            newConn.Open()
            // Changing the journal mode is a write
            if not readOnly then
                newConn.Execute("PRAGMA journal_mode = WAL;") |> ignore
            connection <- Some newConn
            newConn

    interface IDisposable with
        member this.Dispose() =
            connection |> Option.iter _.Dispose()
            connection <- None
