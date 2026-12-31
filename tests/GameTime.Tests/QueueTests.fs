/// The fetch queues, and how the account page lists them
module GameTime.Tests.QueueTests

open System
open System.Threading
open System.Threading.Tasks
open Giraffe.ViewEngine
open Microsoft.Extensions.Logging.Abstractions
open Xunit

open GameTime.Accounts
open GameTime.Fetching

[<Fact>]
let ``a queue keeps its order, can be listed, and loses nothing to a cancelled read`` () =
    task {
        let queue = ListableQueue<int>()
        use cancelled = new CancellationTokenSource()
        let abandoned = queue.ReadAsync(cancelled.Token)
        cancelled.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> abandoned :> Task)

        let waiting = queue.ReadAsync(CancellationToken.None)
        Assert.False(waiting.IsCompleted)

        for n in 1..4 do
            queue.Enqueue n

        let! first = waiting.WaitAsync(TimeSpan.FromSeconds 5.0)
        Assert.Equal(1, first)
        Assert.Equal<int array>([| 2; 3; 4 |], queue.ToArray())
        Assert.Equal(3, queue.Count)
        Assert.Equal<int option list>([ Some 2; Some 3; Some 4; None ], [ for _ in 1..4 -> queue.TryRead() ])
    }

[<Fact>]
let ``jobs are listed in order with their stage`` () =
    let jobs = ActiveJobTracker()
    Assert.True(jobs.StartJob(30, FetchPriority.Background))
    Assert.True(jobs.StartJob(10, FetchPriority.UserRequested))
    Assert.True(jobs.StartJob(20, FetchPriority.Background))
    Assert.False(jobs.StartJob(10, FetchPriority.Background))

    jobs.SetStage(10, WaitingForPlays)
    jobs.SetStage(99, FetchingPlays)
    Assert.Equal(Some 2, jobs.GetJobOrder 20)
    Assert.True(jobs.CloseJob 30)

    Assert.Equal<ActiveJob list>(
        [ { Id = 10; Priority = FetchPriority.UserRequested; Stage = WaitingForPlays }
          { Id = 20; Priority = FetchPriority.Background; Stage = FetchingInfo } ],
        jobs.GetJobs())
    Assert.Equal((Some 0, Some 1, None), (jobs.GetJobOrder 10, jobs.GetJobOrder 20, jobs.GetJobOrder 30))

[<Fact>]
let ``users are listed with the one being fetched first`` () =
    task {
        let finish = TaskCompletionSource()
        use stop = new CancellationTokenSource()
        let queue = UsernameQueue("test", NullLogger.Instance, (fun _ -> task { do! finish.Task }), ignore)

        Assert.True(queue.Enqueue "ann")
        Assert.True(queue.Enqueue "bob")
        Assert.False(queue.Enqueue "ANN")
        Assert.Equal<(string * bool) list>([ "ann", false; "bob", false ], queue.GetUsers())

        let running = queue.Start stop.Token
        do! LockedDatabaseTests.waitUntil "the first is being fetched" (TimeSpan.FromSeconds 5.0) (fun () -> queue.Length = 1)
        Assert.Equal<(string * bool) list>([ "ann", true; "bob", false ], queue.GetUsers())

        finish.SetResult()
        do! LockedDatabaseTests.waitUntil "both are done" (TimeSpan.FromSeconds 5.0) (fun () -> queue.GetUsers().IsEmpty)
        stop.Cancel()
        do! running
    }

[<Fact>]
let ``the page lists games once, limits long lists and escapes usernames`` () =
    let queued =
        [ 1, FetchPriority.Background
          2, FetchPriority.Background
          1, FetchPriority.UserRequested
          yield! [ for id in 3..25 -> id, FetchPriority.Background ] ]

    let jobs = [ { Id = 50; Priority = FetchPriority.Background; Stage = FetchingPlays } ]
    let queues = FetchQueues.create queued jobs [ "<b>ann", true ] []

    Assert.Equal<int array>([| 50; yield! [ 1..20 ] |], QueueView.ShownGameIds queues)

    let page = QueueView.Render("/gt", queues, Map [ 1, "Chess & Co" ]) |> RenderView.AsString.htmlNode
    Assert.Contains("Games waiting for info (25)", page)
    Assert.Contains("""<a href="/gt/game/1">Chess &amp; Co</a><small> (requested by a visitor)</small>""", page)
    Assert.Contains("""<a href="/gt/game/50">Game #50</a><small> (getting plays)</small>""", page)
    Assert.Contains("and 5 more", page)
    Assert.DoesNotContain("/game/21", page)
    Assert.Contains("&lt;b&gt;ann<small> (being fetched)</small>", page)
    Assert.Contains("Users&#39; plays (0)", page)
