/// Sends errors to Sentry when SentryDsn is set: unhandled exceptions, and whatever is logged as an error
module GameTime.Services.ErrorReporting

open System
open System.Collections.Generic
open Microsoft.AspNetCore.Hosting
open Microsoft.Extensions.Logging
open Sentry

/// <summary>
/// lets the same error through once per interval. Workers and BGG requests are retried for as long as they fail, so an
/// outage would otherwise use up Sentry's quota.
/// </summary>
type RepeatFilter(interval: TimeSpan) =
    let MAX_KEYS = 1000
    let lastSent = Dictionary<string, DateTimeOffset>()

    member this.ShouldSend(key: string, now: DateTimeOffset) =
        lock lastSent (fun () ->
            match lastSent.TryGetValue key with
            | true, sent when now - sent < interval -> false
            | _ ->
                // Messages can vary without limit, so don't remember them all
                if lastSent.Count >= MAX_KEYS then lastSent.Clear()
                lastSent[key] <- now
                true)

/// What makes two events the same error: where it was logged or requested, the exception, and the status if a request to
/// BGG got one, so that an outage doesn't hide a rejected token. Other logged values, such as URLs, don't count.
let repeatKey (event: SentryEvent) =
    let message = event.Message |> Option.ofObj |> Option.map (fun m -> m.Message |> Option.ofObj |> Option.defaultValue m.Formatted)
    let error = event.Exception |> Option.ofObj |> Option.map (fun e -> $"{e.GetType().FullName}: {e.Message}")
    // Sentry makes tags of the values logged with the error
    let status =
        match event.Tags.TryGetValue "StatusCode" with
        | true, status -> status
        | _ -> null

    String.Join("\n", [ event.Logger; event.TransactionName; Option.toObj message; Option.toObj error; status ])

/// Removes what could identify a visitor or hold a secret: the query string, which can have a password reset code, and
/// every header but User-Agent. Sentry leaves in some of those, such as the visitor's address from the proxy.
let removePrivateData (event: SentryEvent) =
    event.Request.QueryString <- null

    for name in List.ofSeq event.Request.Headers.Keys do
        if not (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) then
            event.Request.Headers.Remove name |> ignore

let configure (webHost: IWebHostBuilder) (dsn: string) =
    let repeats = RepeatFilter(TimeSpan.FromHours 1.0)

    webHost.UseSentry(fun (options: Sentry.AspNetCore.SentryAspNetCoreOptions) ->
        options.Dsn <- dsn
        options.SendDefaultPii <- false
        options.AutoSessionTracking <- false
        options.MinimumEventLevel <- LogLevel.Error
        // Events come with the log lines before them, and FakeEmailSender logs activation and password reset links as
        // information
        options.MinimumBreadcrumbLevel <- LogLevel.Warning

        options.SetBeforeSend(fun (event: SentryEvent) (_: SentryHint) ->
            if repeats.ShouldSend(repeatKey event, DateTimeOffset.UtcNow) then
                removePrivateData event
                event
            else
                null))
    |> ignore
