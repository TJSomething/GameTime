namespace GameTime.Data

open System
open System.Data
open System.Threading
open System.Threading.Tasks
open Dapper
open Dapper.FSharp.SQLite
open GameTime.Data.Entities
open GameTime.Services.Identity
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Configuration

type DbSettings =
    { ConnectionString: string
      /// nothing may write to the database: set by ReadOnly, and always on when reading from a Litestream replica
      ReadOnly: bool
      /// the replica being read through the Litestream VFS, if any
      LitestreamReplicaUrl: string option }

module DbError =
    /// Matches the error for a write that gave up waiting for another write, such as Litestream's
    let (|DatabaseLocked|_|) (ex: exn) =
        match ex with
        | :? SqliteException as e when e.SqliteErrorCode = 5 -> Some()
        | _ -> None

    /// <summary>
    /// repeats a write for as long as the database is locked. Background work is normally left to fail and restart, so
    /// this is only for when that would throw away a lot of work; the write must be safe to repeat.
    /// </summary>
    let retryWhileLocked (stoppingToken: CancellationToken) (write: unit -> Task<'T>) =
        task {
            let mutable result = ValueNone

            while result.IsNone do
                try
                    let! value = write ()
                    result <- ValueSome value
                with DatabaseLocked ->
                    do! Task.Delay(100, stoppingToken)

            return result.Value
        }

module DbSettings =
    /// How long a write waits for another to finish, unless the connection string says. It's short because waiting
    /// blocks the thread: workers get restarted, and requests should fail while someone's still there.
    let LOCK_TIMEOUT_SECONDS = 5

    /// the entry point of the Litestream VFS extension, as its releases build it
    let private LitestreamVfsEntryPoint = "sqlite3_litestreamvfs_init"
    
    // Holds the connection that loaded the Litestream VFS. SQLite unloads an extension's library when the connection
    // that loaded it closes, but the VFS it registered stays registered for every connection, so this never closes.
    let mutable private vfsLoader: SqliteConnection option = None
    
    let private loadLitestreamVfs (extensionPath: string) =
        let loader = new SqliteConnection("Data Source=:memory:;Pooling=False")
        loader.Open()
        
        try
            loader.LoadExtension(extensionPath, LitestreamVfsEntryPoint)
        with ex ->
            loader.Dispose()
            raise (InvalidOperationException($"Couldn't load the Litestream VFS extension from {extensionPath}", ex))
        
        vfsLoader <- Some loader
    
    // Read once instead of rebuilding configuration for every DbContext (one per request)
    let private settings =
        lazy (
            let conf =
                ConfigurationBuilder()
                    .AddJsonFile("settings.json", optional = true)
                    .AddEnvironmentVariables("GAMETIME_")
                    .Build()
            let connStr = conf["sqliteConnectionString"]
            let replicaUrl = conf["LitestreamReplicaUrl"] |> Option.ofObj |> Option.filter (String.IsNullOrWhiteSpace >> not)
            let extensionPath =
                conf["LitestreamVfsExtension"]
                |> Option.ofObj
                |> Option.defaultWith (fun () -> IO.Path.Combine(AppContext.BaseDirectory, "litestream.so"))
            let vfsOptions = conf["LitestreamVfsOptions"] |> Option.ofObj |> Option.defaultValue ""
            // The VFS can write, but that's experimental, so a replica is only ever read
            let readOnly = conf.GetValue<bool>("ReadOnly", false) || replicaUrl.IsSome
            match box conf with
            | :? IDisposable as d -> d.Dispose()
            | _ -> ()
            
            let builder = SqliteConnectionStringBuilder(connStr)
            
            match replicaUrl with
            | Some url ->
                loadLitestreamVfs extensionPath
                
                // The file name only names the database to the VFS: the pages come from the replica. Each connection
                // gets its own replica client this way, rather than through LITESTREAM_REPLICA_URL, which the VFS reads
                // from the native environment, where .NET can't set it.
                let options = vfsOptions.TrimStart('&', '?')
                builder.DataSource <-
                    $"file:gametime.db?vfs=litestream&replica_url={Uri.EscapeDataString(url)}"
                    + (if options = "" then "" else $"&{options}")
            | None -> ()
            
            if not (builder.ShouldSerialize "Default Timeout") then
                builder.DefaultTimeout <- LOCK_TIMEOUT_SECONDS

            if readOnly then
                // Let SQLite itself refuse any write that slips past the app's read-only checks
                builder.Mode <- SqliteOpenMode.ReadOnly
            
            { ConnectionString = builder.ToString()
              ReadOnly = readOnly
              LitestreamReplicaUrl = replicaUrl })
    
    /// <summary>
    /// the database settings, which loads the Litestream VFS the first time when reading from a replica
    /// </summary>
    let current () = settings.Value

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
    member this.IsReadOnly = DbSettings.current().ReadOnly

    member this.GetConnection() =
        match connection with
        | Some conn when conn.State = ConnectionState.Open -> conn
        | old ->
            // Dispose a closed/broken connection before replacing it so its native handle isn't left to the finalizer
            old |> Option.iter _.Dispose()
            let settings = DbSettings.current ()
            let newConn = new SqliteConnection(settings.ConnectionString)
            newConn.Open()
            // Changing the journal mode is a write
            if not settings.ReadOnly then
                newConn.Execute("PRAGMA journal_mode = WAL;") |> ignore
            connection <- Some newConn
            newConn

    interface IDisposable with
        member this.Dispose() =
            connection |> Option.iter _.Dispose()
            connection <- None
