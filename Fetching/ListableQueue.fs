namespace GameTime.Fetching

open System.Collections.Concurrent
open System.Threading

/// <summary>
/// a first in, first out queue that can be listed without taking anything from it, which Channel can't
/// </summary>
type ListableQueue<'T>() =
    let items = ConcurrentQueue<'T>()
    /// Counts the items that nobody has claimed yet. It's only released after adding an item, so claiming one means
    /// there's an item to take.
    let unclaimed = new SemaphoreSlim(0)

    let take () =
        match items.TryDequeue() with
        | true, item -> item
        | false, _ -> failwith "A claimed item was missing from the queue"

    member this.Enqueue(item: 'T) =
        items.Enqueue(item)
        unclaimed.Release() |> ignore

    /// Takes the first item, waiting for one if there isn't any
    member this.ReadAsync(token: CancellationToken) =
        task {
            do! unclaimed.WaitAsync(token)
            return take ()
        }

    /// Takes the first item if there is one
    member this.TryRead() =
        if unclaimed.Wait(0) then Some(take ()) else None

    member this.Count = items.Count

    /// What's queued at this moment, first to last
    member this.ToArray() = items.ToArray()
