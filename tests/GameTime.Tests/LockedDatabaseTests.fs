/// What happens to writes while another process, such as Litestream, holds the database's write lock
module GameTime.Tests.LockedDatabaseTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Xunit

open GameTime.Data
open GameTime.Services
open GameTime.Services.Internal

/// DbContext reads its settings once per process, so every test here shares one migrated scratch database. xUnit runs
/// a module's tests one at a time.
let connectionString =
    lazy
        (let path = Path.Combine(Directory.CreateTempSubdirectory("gametime-tests-").FullName, "test.db")
         let connectionString = $"Data Source={path}"
         Environment.SetEnvironmentVariable("GAMETIME_sqliteConnectionString", connectionString)
         use db = new DbContext()
         Assert.Equal(path, db.GetConnection().DataSource)
         MigrationRunner.safeInit (db.GetConnection())
         connectionString)

let execute (conn: SqliteConnection) sql =
    use command = conn.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let openOther () =
    let conn = new SqliteConnection(connectionString.Value)
    conn.Open()
    conn

let waitUntil (description: string) (timeout: TimeSpan) (condition: unit -> bool) =
    task {
        let elapsed = Stopwatch.StartNew()

        while not (condition ()) do
            Assert.True(elapsed.Elapsed < timeout, $"timed out waiting until {description}")
            do! Task.Delay 50
    }

[<Fact>]
let ``a worker that fails is restarted, and one that blocks doesn't hold up its service's start`` () =
    task {
        let mutable runs = 0
        use stopping = new CancellationTokenSource()
        let elapsed = Stopwatch.StartNew()

        let supervised =
            Supervisor.supervise NullLogger.Instance "test" (fun token ->
                task {
                    runs <- runs + 1
                    if runs = 1 then
                        Thread.Sleep 1000
                        failwith "first run fails"
                    do! Task.Delay(Timeout.Infinite, token)
                }) stopping.Token

        Assert.True(elapsed.ElapsedMilliseconds < 500L, "starting the worker blocked")
        do! waitUntil "the worker restarts" (TimeSpan.FromSeconds 10.0) (fun () -> runs = 2)

        stopping.Cancel()
        do! supervised.WaitAsync(TimeSpan.FromSeconds 5.0)
        Assert.Equal(2, runs)
    }

[<Fact>]
let ``a request's cache write is skipped while the database is locked`` () =
    task {
        use other = openOther ()
        use db = new DbContext()
        let collection = { Username = "Someone"; Found = true; GameIds = [| 13; 822 |] }
        let create () = Task.FromResult collection

        execute other "begin immediate"
        let elapsed = Stopwatch.StartNew()
        let! value = DbCache.getOrCreate db BggCollection.Cache "someone" create
        Assert.Equal(collection, value)
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds 4.0, $"took {elapsed.Elapsed}")
        let! cached = DbCache.tryGet db BggCollection.Cache "someone"
        Assert.Equal(None, cached)

        execute other "rollback"
        let! _ = DbCache.getOrCreate db BggCollection.Cache "someone" create
        let! cached = DbCache.tryGet db BggCollection.Cache "someone"
        Assert.Equal(Some collection, cached)
    }

[<Fact>]
let ``retryWhileLocked repeats a locked write but not one that fails otherwise`` () =
    task {
        let mutable attempts = 0

        let! result =
            DbError.retryWhileLocked CancellationToken.None (fun () ->
                task {
                    attempts <- attempts + 1
                    if attempts < 3 then raise (SqliteException("database is locked", 5))
                    return "written"
                })

        Assert.Equal("written", result)
        Assert.Equal(3, attempts)

        let! _ =
            Assert.ThrowsAsync<SqliteException>(fun () ->
                DbError.retryWhileLocked CancellationToken.None (fun () ->
                    task { return raise (SqliteException("no such table", 1)) }))
        ()
    }

[<Fact>]
let ``a report worker that dies mid-report fails that report and runs the next`` () =
    task {
        use other = openOther ()

        // Slow enough to lock the database while it runs
        let slowQuery =
            "with recursive n(i) as (select 1 union all select i + 1 from n where i < 5000000) select count(*) from n"

        let services = ServiceCollection()
        services.AddScoped<DbContext>() |> ignore
        use provider = services.BuildServiceProvider()
        let manager = ReportManager()
        use processor = new ReportProcessor(NullLogger<ReportProcessor>.Instance, provider, manager)
        use db = new DbContext()

        let status id =
            let report = manager.GetReport(db, id).Result
            report.Value.Status

        let interrupted, next = Guid.CreateVersion7(), Guid.CreateVersion7()
        do! manager.StartReport(db, interrupted, slowQuery)
        let subscription = manager.SubscribeToReport interrupted
        do! processor.StartAsync CancellationToken.None

        do! waitUntil "the report is running" (TimeSpan.FromSeconds 10.0) (fun () -> status interrupted = "pending")
        // Written without its signal, as if the signal were lost with the worker
        execute other
            $"insert into Report (Id, CreatedAt, UpdatedAt, Status, Query)
              select '{next.ToString().ToUpperInvariant()}', CreatedAt, UpdatedAt, 'new', 'select 1' from Report"
        execute other "begin immediate"

        // The worker gives up on saving the result after LOCK_TIMEOUT_SECONDS
        do! Task.Delay(TimeSpan.FromSeconds(float DbSettings.LOCK_TIMEOUT_SECONDS + 4.0))
        Assert.Equal("pending", status interrupted)
        Assert.Equal("new", status next)
        execute other "rollback"

        do! waitUntil "the next report is done" (TimeSpan.FromSeconds 30.0) (fun () -> status next = "done")
        Assert.Equal("error", status interrupted)
        do! subscription.WaitAsync(TimeSpan.FromSeconds 1.0)
        do! processor.StopAsync CancellationToken.None
    }
