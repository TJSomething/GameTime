namespace GameTime.Reporting

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Dapper.FSharp.SQLite
open GameTime.Data
open GameTime.Data.Entities

type ReportManager() =
    // Each item is only a wake-up signal: the processor picks the oldest "new" row itself.
    let jobQueue: Guid Channel = Channel.CreateUnbounded()
    let subscriptions = ConcurrentDictionary<Guid, TaskCompletionSource>()
    
    /// <summary>
    /// waits for a report job signal and consumes it
    /// </summary>
    member this.ReadJob (token: CancellationToken) =
        jobQueue.Reader.ReadAsync(token)
        
    member this.FulfillSubscription (id: Guid) =
        match subscriptions.TryRemove(id) with
        | true, taskSource ->
            taskSource.TrySetResult() |> ignore
            true
        | false, _ ->
            false
            
    member this.StartReport(dbContext: DbContext, id: Guid, query: string) =
        task {
            let now = DateTime.UtcNow
            
            let! _ =
                insert {
                    into dbContext.Report
                    value {
                        Id = id
                        CreatedAt = now
                        UpdatedAt = now
                        Status = "new"
                        Query = query
                        Result = None }
                } |> dbContext.GetConnection().InsertAsync
            
            // Register before signalling so the processor can't finish before the subscription exists
            subscriptions.TryAdd(id, TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            |> ignore
            
            jobQueue.Writer.TryWrite(id) |> ignore
            
            return ()
        }
    
    member this.SubscribeToReport(id: Guid) =
        match subscriptions.TryGetValue(id) with
        | true, taskSource ->
            taskSource.Task
        | false, _ ->
            Task.CompletedTask
    
    member this.GetReport(dbContext: DbContext, id: Guid) =
        task {
            let conn = dbContext.GetConnection()
            
            let! result =
                select {
                    for r in dbContext.Report do
                        where (r.Id = id)
                } |> conn.SelectAsync<Report>
            
            return result |> Seq.tryHead
        }
