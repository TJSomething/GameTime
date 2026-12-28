namespace GameTime.Reporting

open System
open System.Collections.Generic
open System.Linq
open System.Text.Json
open System.Threading
open Microsoft.Extensions.DependencyInjection
open System.Threading.Tasks
open Dapper.FSharp.SQLite
open GameTime.Common
open GameTime.Data
open GameTime.Data.Entities
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Logging

type MutList<'T> = List<'T>

type ReportProcessor(logger: ILogger<ReportProcessor>, serviceProvider: IServiceProvider, reportManager: ReportManager) =
    inherit SupervisedService(logger)
    
    let lockJob (dbContext: DbContext) =
        task {
            let connection = dbContext.GetConnection()
            use txn = connection.BeginTransaction()
            
            let! jobResult =
                let q =
                    select {
                        for r in dbContext.Report do
                            where (r.Status = "new")
                            orderBy r.CreatedAt
                            take 0 1
                    }
                
                connection.SelectAsync<Report>(q, txn)
            
            let jobOpt = jobResult |> Seq.tryHead
            
            let! jobsLockedCount =
                match jobOpt with
                | None ->
                    Task.FromResult(0)
                | Some job ->
                    let q =
                        update {
                            for r in dbContext.Report do
                                setColumn r.Status "pending"
                                where (r.Id = job.Id && r.Status = "new")
                        }
                    
                    connection.UpdateAsync(q, txn)
            
            if jobsLockedCount > 0 then
                txn.Commit()
                return jobOpt
            else
                txn.Rollback()
                return None
        }
    
    let runJob (dbContext: DbContext) (query: string) (cancellationToken: CancellationToken) =
        task {
            let connection = dbContext.GetConnection()
            use command = connection.CreateCommand()
            command.CommandText <- query
                
            let rows = MutList<MutList<string>>()
            
            try
                use! reader = command.ExecuteReaderAsync(cancellationToken)
                
                let mutable hasResult = reader.Read()
                
                let header = MutList<string>()
                for i in 0 .. (reader.FieldCount - 1) do
                     header.Add(reader.GetName(i))
                rows.Add(header)
                        
                let mutable rowCount = 0

                while hasResult && rowCount < ReportProcessor.MAX_RESULT_ROWS do
                    let row = Array.create<obj> reader.FieldCount null
                    reader.GetValues(row) |> ignore
                    
                    rows.Add(MutList(row |> Seq.ofArray |> Seq.map _.ToString()))
                    rowCount <- rowCount + 1
                    
                    hasResult <- reader.Read()

                // Don't hold arbitrarily large result sets in memory
                if hasResult then
                    rows.Add(MutList([$"Truncated at {ReportProcessor.MAX_RESULT_ROWS} rows"]))
            with
            | :? SqliteException as e ->
                rows.Add(MutList(["SQLite Error"]))
                rows.Add(MutList([e.Message]))
            | :? TaskCanceledException
            | :? OperationCanceledException ->
                rows.Add(MutList(["Error"]))
                rows.Add(MutList(["Timeout"]))
            
            return rows.AsEnumerable() |> Seq.map _.AsEnumerable()
        }
    
    /// <summary>
    /// Fails reports that were running when the server or this worker stopped. They aren't rerun, since a query that
    /// never finished might never finish. Reports that hadn't started yet are still "new", so they run as usual.
    /// </summary>
    let failInterruptedReports (dbContext: DbContext) =
        task {
            let! interrupted =
                select {
                    for r in dbContext.Report do
                        where (r.Status = "pending")
                } |> dbContext.GetConnection().SelectAsync<Report>

            let result =
                JsonSerializer.Serialize(
                    [ [ "Error" ]
                      [ "This report was interrupted before it finished. Run it again to retry." ] ])

            for report in interrupted do
                let! _ =
                    update {
                        for r in dbContext.Report do
                            setColumn r.UpdatedAt DateTime.UtcNow
                            setColumn r.Result (Some result)
                            setColumn r.Status "error"
                            where (r.Id = report.Id)
                    } |> dbContext.GetConnection().UpdateAsync

                logger.LogWarning("Marked interrupted report {Id} as failed", report.Id)
                reportManager.FulfillSubscription(report.Id) |> ignore
        }

    /// Runs the oldest new report, returning whether there was one
    let runNextReport (cancellationToken: CancellationToken) =
        task {
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            match! lockJob dbContext with
            | None -> return false
            | Some job ->
                let! result = runJob dbContext job.Query cancellationToken
                let serialized = JsonSerializer.Serialize(result)

                let! _ =
                    update {
                        for r in dbContext.Report do
                            setColumn r.UpdatedAt DateTime.UtcNow
                            setColumn r.Result (Some serialized)
                            setColumn r.Status "done"
                            where (r.Id = job.Id)
                    } |> dbContext.GetConnection().UpdateAsync

                reportManager.FulfillSubscription(job.Id) |> ignore
                return true
        }

    static member MAX_RESULT_ROWS = 10_000

    override this.Workers = [ "Report runner", this.RunReports ]

    member private this.RunReports(cancellationToken: CancellationToken) =
        task {
            do! this.FailInterruptedReports()

            while not cancellationToken.IsCancellationRequested do
                // The queue only signals that there may be new reports. The table says which, so none are lost with
                // the signals when the server or this worker restarts.
                let! ranReport = runNextReport cancellationToken

                if not ranReport then
                    let! _ = reportManager.ReadJob(cancellationToken)
                    ()
        }

    member private this.FailInterruptedReports() =
        task {
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()
            do! failInterruptedReports dbContext
        }
