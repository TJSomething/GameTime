module GameTime.Tests.ErrorReportingTests

open System
open System.IO
open System.Text
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Sentry
open Sentry.AspNetCore
open Sentry.Extensibility
open Sentry.Protocol.Envelopes
open Xunit

open GameTime.Services.ErrorReporting

[<Fact>]
let ``a repeated error is sent once per interval, separately from other errors`` () =
    let filter = RepeatFilter(TimeSpan.FromHours 1.0)
    let now = DateTimeOffset.UnixEpoch
    let key (message: string) = repeatKey (SentryEvent(Exception message, Logger = "worker"))

    Assert.True(filter.ShouldSend(key "a", now))
    Assert.False(filter.ShouldSend(key "a", now.AddMinutes 59.0))
    Assert.True(filter.ShouldSend(key "b", now.AddMinutes 59.0))
    Assert.True(filter.ShouldSend(key "a", now.AddMinutes 61.0))

[<Fact>]
let ``query strings and headers that could be private are removed`` () =
    let event = SentryEvent()
    event.Request.QueryString <- "?code=secret"
    event.Request.Headers["referer"] <- "https://example.com/?code=secret"
    event.Request.Headers["X-Forwarded-For"] <- "203.0.113.7"
    event.Request.Headers["User-Agent"] <- "test"

    removePrivateData event

    Assert.Null event.Request.QueryString
    Assert.Equal<string list>([ "User-Agent" ], List.ofSeq event.Request.Headers.Keys)

/// Keeps what would be sent to Sentry
type RecordingTransport() =
    let sent = StringBuilder()
    member _.Sent = lock sent (fun () -> sent.ToString())

    interface ITransport with
        member _.SendEnvelopeAsync(envelope: Envelope, cancellationToken) =
            task {
                use stream = new MemoryStream()
                do! envelope.SerializeAsync(stream, null, cancellationToken)
                lock sent (fun () -> sent.Append(Encoding.UTF8.GetString(stream.ToArray())) |> ignore)
            }

[<Fact>]
let ``errors are sent without the information logged before them`` () =
    task {
        let transport = RecordingTransport()
        let builder = WebApplication.CreateSlimBuilder()
        configure builder.WebHost "http://key@sentry.invalid/1"
        builder.Services.PostConfigure<SentryAspNetCoreOptions>(fun (o: SentryAspNetCoreOptions) -> o.Transport <- transport)
        |> ignore
        use app = builder.Build()

        // FakeEmailSender logs links like this one
        app.Logger.LogInformation("Password reset link: secret-link")
        app.Logger.LogWarning("a warning")
        app.Logger.LogError(Exception "broken", "It failed")
        do! app.Services.GetRequiredService<IHub>().FlushAsync(TimeSpan.FromSeconds 5.0)

        Assert.Contains("It failed", transport.Sent)
        Assert.Contains("a warning", transport.Sent)
        Assert.DoesNotContain("secret-link", transport.Sent)
    }

[<Fact>]
let ``each status from BGG is sent once, whatever the URL`` () =
    task {
        let transport = RecordingTransport()
        let builder = WebApplication.CreateSlimBuilder()
        configure builder.WebHost "http://key@sentry.invalid/1"
        builder.Services.PostConfigure<SentryAspNetCoreOptions>(fun (o: SentryAspNetCoreOptions) -> o.Transport <- transport)
        |> ignore
        use app = builder.Build()

        // The same message as XmlFetcher's
        for status, url in [ 500, "https://bgg.invalid/a"; 500, "https://bgg.invalid/b"; 401, "https://bgg.invalid/c" ] do
            app.Logger.LogError("BGG returned status {StatusCode} for {Url}", status, url)

        do! app.Services.GetRequiredService<IHub>().FlushAsync(TimeSpan.FromSeconds 5.0)

        // Only the tags count: a skipped error still shows up among the log lines before the next one
        let sentFor url = transport.Sent.Contains $"\"Url\":\"{url}\""
        Assert.True(sentFor "https://bgg.invalid/a")
        Assert.False(sentFor "https://bgg.invalid/b")
        Assert.True(sentFor "https://bgg.invalid/c")
    }
