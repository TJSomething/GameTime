namespace GameTime.Services

open System.Threading
open System.Threading.Tasks
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Primitives

open GameTime.Views

/// <summary>
/// a small server that answers in GameTime's place while its database is being migrated. It's separate from the real
/// one so that nothing in the real one has to handle a database that isn't ready.
/// </summary>
module MaintenanceServer =
    let REFRESH_SECONDS = 10

    let private page (pathBase: string) =
        BaseView.Render pathBase "GameTime is being updated" [
            h1 [] [ str "GameTime is being updated" ]
            p [] [ str "It should be back in a few minutes. This page will reload by itself until then." ]
        ]
        |> RenderView.AsString.htmlDocument

    let private respond (html: string) (context: HttpContext) : Task =
        // Status checks use HEAD. If they failed, the proxy would stop sending visitors here to see the page.
        if HttpMethods.IsHead context.Request.Method then
            Task.CompletedTask
        else
            let response = context.Response
            response.StatusCode <- StatusCodes.Status503ServiceUnavailable
            response.ContentType <- "text/html; charset=utf-8"
            response.Headers.RetryAfter <- StringValues(string REFRESH_SECONDS)
            response.Headers["Refresh"] <- StringValues(string REFRESH_SECONDS)
            response.Headers.CacheControl <- StringValues "no-store"
            response.WriteAsync html

    /// The usual lifetime catches SIGTERM and asks the host to stop, which wouldn't stop the work. Without it, a signal
    /// ends the process, as it does at any other point before the real server starts.
    let private ignoreSignals =
        { new IHostLifetime with
            member _.WaitForStartAsync _ = Task.CompletedTask
            member _.StopAsync _ = Task.CompletedTask }

    /// <summary>
    /// does the work with the maintenance page up, on the addresses the real server will use, and frees them afterwards
    /// </summary>
    let runDuring (args: string array) (pathBase: string) (work: unit -> unit) =
        let builder = WebApplication.CreateSlimBuilder args
        builder.Services.AddSingleton<IHostLifetime> ignoreSignals |> ignore
        // Browsers can hold connections open, and the real server is waiting for the address
        builder.WebHost.UseShutdownTimeout(System.TimeSpan.FromSeconds 2.0) |> ignore

        let app = builder.Build()
        // For the page's stylesheet
        app.UseStaticFiles() |> ignore
        app.Run(RequestDelegate(respond (page pathBase)))

        app.Logger.LogWarning "Showing the maintenance page"
        app.StartAsync().GetAwaiter().GetResult()

        try
            work ()
        finally
            app.StopAsync(CancellationToken.None).GetAwaiter().GetResult()
            (app :> System.IDisposable).Dispose()
