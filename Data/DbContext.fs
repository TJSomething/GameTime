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
    let connectionString =
        lazy (
            let conf =
                ConfigurationBuilder()
                    .AddJsonFile("settings.json", optional = true)
                    .AddEnvironmentVariables("GAMETIME_")
                    .Build()
            let connStr = conf["sqliteConnectionString"]
            match box conf with
            | :? IDisposable as d -> d.Dispose()
            | _ -> ()
            connStr)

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

    member this.GetConnection() =
        match connection with
        | Some conn when conn.State = ConnectionState.Open -> conn
        | old ->
            // Dispose a closed/broken connection before replacing it so its native handle isn't left to the finalizer
            old |> Option.iter _.Dispose()
            let newConn = new SqliteConnection(DbConfig.connectionString.Value)
            newConn.Open()
            newConn.Execute("PRAGMA journal_mode = WAL;") |> ignore
            connection <- Some newConn
            newConn

    interface IDisposable with
        member this.Dispose() =
            connection |> Option.iter _.Dispose()
            connection <- None
