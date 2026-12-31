namespace GameTime.Fetching

open System.Collections.Generic

/// How far a game's fetch has come
type JobStage =
    | FetchingInfo
    | WaitingForPlays
    | FetchingPlays

type ActiveJob =
    { Id: int
      Priority: FetchPriority
      Stage: JobStage }

type ActiveJobTracker() =
    let mutable nextOrderNumber = 0
    let jobIdToOrderNumber = Dictionary<int, int>()
    let activeJobs = SortedDictionary<int, ActiveJob>()

    member this.StartJob(id: int, priority: FetchPriority) =
        lock this (fun () ->
            if jobIdToOrderNumber.TryAdd(id, nextOrderNumber) then
                activeJobs.Add(nextOrderNumber, { Id = id; Priority = priority; Stage = FetchingInfo })
                nextOrderNumber <- nextOrderNumber + 1
                true
            else
                false)

    /// Notes how far a job has come, if it's active
    member this.SetStage(id: int, stage: JobStage) =
        lock this (fun () ->
            match jobIdToOrderNumber.TryGetValue(id) with
            | true, order -> activeJobs[order] <- { activeJobs[order] with Stage = stage }
            | false, _ -> ())

    member this.CloseJob(id: int) =
        lock this (fun () ->
            match jobIdToOrderNumber.TryGetValue(id) with
            | true, order ->
                activeJobs.Remove(order) |> ignore
                jobIdToOrderNumber.Remove(id)
            | false, _ -> false)

    /// <summary>
    /// Gets the number of jobs ahead of the given ID
    /// </summary>
    /// <param name="id">the job ID to check</param>
    /// <returns>the position of the given ID, if that job is active</returns>
    member this.GetJobOrder(id: int) =
        lock this (fun () ->
            match jobIdToOrderNumber.TryGetValue(id) with
            | true, order -> Some(order - Seq.head activeJobs.Keys)
            | false, _ -> None)

    /// <summary>
    /// Gets the number of jobs active
    /// </summary>
    /// <returns>the number of active jobs</returns>
    member this.GetJobCount() =
        lock this (fun () -> jobIdToOrderNumber.Count)

    /// The active jobs, in the order they started
    member this.GetJobs() =
        lock this (fun () -> Seq.toList activeJobs.Values)
