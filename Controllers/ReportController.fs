namespace GameTime.Controllers

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open GameTime.Data
open GameTime.Data.Entities
open GameTime.Services
open GameTime.Views
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Http
open Giraffe.ViewEngine

type MutList<'T> = System.Collections.Generic.List<'T>

type ReportController(
    dbContext: DbContext,
    config: AppConfig,
    antiforgeryService: IAntiforgery,
    reportManager: ReportManager
) =
    member this.RunReport(context: HttpContext) =
        match context.Request.Form.TryGetValue("query") with
        | true, query when query.Count = 1 ->
            task {
                let id = Guid.CreateVersion7()
                do! reportManager.StartReport(dbContext, id, query)
                
                let url =
                    if config.PathBase = "/" then
                        $"/report/{id}"
                    else
                        $"{config.PathBase}/report/{id}"
                        
                context.Response.Headers.Add("Location", url)
                return Results.StatusCode(303)
            }
        | _ -> Task.FromResult(Results.BadRequest())
        
    member this.WaitForReport(context: HttpContext, id: Guid): Task<IResult> =
        let render (report: Report) (pending: PendingReport option) =
            let tokens = antiforgeryService.GetAndStoreTokens(context)
            
            let deserializedReportResult =
                try
                    report.Result
                    |> Option.map JsonSerializer.Deserialize<string seq seq>
                    |> Option.defaultValue Seq.empty
                with _ -> Seq.empty
            
            Results.Content(
                statusCode = 200,
                contentType = "text/html",
                content = (
                    ReportView.Render(
                        pathBase = config.PathBase,
                        antiforgeryToken = tokens.RequestToken,
                        antiforgeryFormField = tokens.FormFieldName,
                        lastReportQuery = report.Query,
                        report = deserializedReportResult,
                        ?pending = pending
                    )
                    |> RenderView.AsString.htmlDocument))
        
        let isFinished (r: Report) = r.Status = "done" || r.Status = "error"
        
        task {
            let! report1 = reportManager.GetReport(dbContext, id)
            
            // Wait a bit to see if a running report wraps up, so quick reports skip the loading page
            match report1 with
            | Some r when not (isFinished r) ->
                // Cancel the timeout once we're done waiting so its timer doesn't linger
                use timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
                let timeout = Task.Delay(5000, timeoutCts.Token)
                let! _ = Task.WhenAny(reportManager.SubscribeToReport(id), timeout)
                timeoutCts.Cancel()
            | _ -> ()
            
            let! report2 =
                match report1 with
                | Some r when not (isFinished r) -> reportManager.GetReport(dbContext, id)
                | _ -> Task.FromResult(report1)
            
            match report2 with
            | None ->
                return Results.NotFound()
            | Some r when isFinished r ->
                return render r None
            | Some r ->
                // Still running: show a loading page, which reloads itself to wait again
                let createdAt = DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)
                let elapsed = max 0 (int (DateTime.UtcNow - createdAt).TotalSeconds)
                return render r (Some { Status = r.Status; ElapsedSeconds = elapsed })
        }
        
    member this.ReportForm(context: HttpContext) =
        let tokens = antiforgeryService.GetAndStoreTokens(context)
        
        Results.Content(
            statusCode = 200,
            contentType = "text/html",
            content = (
                ReportView.Render(
                    pathBase = config.PathBase,
                    antiforgeryToken = tokens.RequestToken,
                    antiforgeryFormField = tokens.FormFieldName,
                    lastReportQuery = "",
                    report = Seq.empty
                )
                |> RenderView.AsString.htmlDocument)
        )
