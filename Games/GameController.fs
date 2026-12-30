namespace GameTime.Games

open System
open System.Globalization

open System.Threading.Tasks
open GameTime.Common
open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching
open GameTime.Fetching.PlayStats
open GameTime.LookUp
open Microsoft.AspNetCore.Http

open Dapper.FSharp.SQLite


type GameController(dbContext: DbContext, gameFetcher: GameFetcherService, config: AppConfig) =
    let getOrMakeGameStats (db: DbContext) (id: int) (gameModifiedDateTime: DateTime) =
        task {
            let create () =
                task {
                    let! _, table = PlayTimePercentileTableJob.Run(db, id, gameModifiedDateTime)
                    return table
                }
            let! cached = DbCache.getOrCreate dbContext PlayTimePercentileTableJob.Cache id create

            // Reset cache entry if we have newer data
            if cached.ModifiedAt < gameModifiedDateTime then
                let! newStats = create ()
                do! DbCache.trySet dbContext PlayTimePercentileTableJob.Cache id newStats
                return newStats
            else
                return cached
        }
    
    let getMonthlyStats (db: DbContext) (id: int) (updatedAt: DateTime)  =
        task {
            let lastMonth = updatedAt |> DateOnly.FromDateTime |> dateToMonth
            let firstMonth = Some (lastMonth - 12)
            
            let! stats = 
                select {
                    for s in db.PlayAmountStats do
                        where (s.GameId = id)
                        andWhere (isNotNullValue s.Month)
                        andWhere (s.Month > firstMonth)
                }
                |> db.GetConnection().SelectAsync<PlayAmountStats>
            
            if stats |> Seq.length > 0 then
                let split = splitStats stats
                let playerCounts =
                    split.ByPlayerCountAndMonth
                    |> Seq.map (fun x -> fst x.Key)
                    |> Seq.distinct
                    |> Seq.sort
                
                let byPlay =
                    seq {
                        // Corner cell
                        yield seq {
                            yield "Players"
                            
                            for month in lastMonth - 11 .. lastMonth do
                                yield (monthToFirstDate month).ToString("MMM \"'\"yy", CultureInfo.InvariantCulture)
                        }
                        
                        for playerCount in playerCounts do
                            yield seq {
                                yield $"{playerCount}"
                                
                                for month in lastMonth - 11 .. lastMonth do
                                    let plays =
                                        match split.ByPlayerCountAndMonth.TryGetValue((playerCount, month)) with
                                        | true, stat ->
                                            stat.PlayCount
                                        | false, _ -> 0
                                    
                                    yield $"{plays}"
                            }
                    }
                
                return byPlay
            else
                return "No data available" |> Seq.singleton |> Seq.singleton
        }

    member this.Listing(id: int) =
        task {
            let conn = dbContext.GetConnection()

            let! gameResult =
                select {
                    for g in dbContext.Game do
                        where (g.Id = id)
                }
                |> conn.SelectAsync<Game>

            let! playerCountRatingResults =
                select {
                    for g in dbContext.PlayerCountVote do
                        where (g.GameId = id)
                }
                |> conn.SelectAsync<PlayerCountVote>

            let! expansions = LinkedGamesQuery.getExpansions dbContext id
            let! baseGames = LinkedGamesQuery.getBaseGames dbContext id

            let game = Seq.tryHead gameResult
            let gameOrder = gameFetcher.GetJobOrder(id)

            let! statResultTask =
                Task.WhenAny(
                        task {
                            match (game, gameOrder) with
                            | _ when config.ReadOnly && not (game |> Option.exists _.UpdateFinishedAt.IsSome) ->
                                // Nothing will fetch it, so there's nothing to wait for
                                return (Seq.empty, Seq.empty, 0.0)
                            | None, _ ->
                                // Start if no data
                                gameFetcher.EnqueueFetch(id)
                                return (Seq.empty, Seq.empty, 0.0)
                            | Some g, None when g.UpdateFinishedAt.IsNone ->
                                // If there is incomplete data, but no job, then assume that the job failed
                                gameFetcher.EnqueueFetch(id)
                                return (Seq.empty, Seq.empty, 0.0)
                            | _, Some _ ->
                                // Don't start but don't report any plays if a job is in progress
                                return (Seq.empty, Seq.empty, 0.0)
                            | Some g, None ->
                                let! result = getOrMakeGameStats dbContext id g.UpdateTouchedAt
                                let! byMonth = getMonthlyStats dbContext g.Id g.UpdateTouchedAt
                                return (result.PercentileTable, byMonth, result.Average)
                        },
                        task {
                            do! Task.Delay 20_000
                            let loading = "Loading..." |> Seq.singleton |> Seq.singleton
                            return (loading, loading, 0.0)
                        }
                    )
                
            let! percentileTable, monthlyPlayTable, average = statResultTask

            let status, title, fetchedCount, totalPlays, timeLeft =
                match (game, gameOrder) with
                | _ when config.ReadOnly && not (game |> Option.exists _.UpdateFinishedAt.IsSome) ->
                    let title = game |> Option.bind _.Title |> Option.defaultValue $"Game #{id}"
                    ("Unavailable", title, 0, 0, None)
                | Some g, Some _ ->
                    match (g.Title, g.UpdateStartedAt, g.UpdateFinishedAt) with
                    | Some t, Some st, None ->
                        let eta =
                            match g.FetchedPlays with
                            | 0 -> None
                            | validatedPlays ->
                                let timeSpent = DateTime.Now - st
                                let timePerItem = timeSpent / (float validatedPlays)
                                let itemsLeft = g.TotalPlays - g.FetchedPlays
                                Some(timePerItem * (float itemsLeft))

                        ("Loading", t, g.FetchedPlays, g.TotalPlays, eta)
                    | Some t, _, Some _ -> ("Loaded", t, g.TotalPlays, g.TotalPlays, None)
                    | Some t, None, _ -> ("Loading", t, 0, 0, None)
                    | None, _, _ -> ("Initial", $"Game #{id}", 0, 0, None)

                | Some g, None ->
                    match (g.Title, g.UpdateFinishedAt) with
                    | Some t, Some _ -> ("Loaded", t, g.TotalPlays, g.TotalPlays, None)
                    | None, Some _ -> ("Loaded", "Game not found", g.FetchedPlays, g.TotalPlays, None)
                    | _, None -> ("Initial", $"Game #{id}", 0, 0, None)
                | _, None
                | None, _ -> ("Initial", $"Game #{id}", 0, 0, None)
            
            let year = game |> Option.bind _.YearPublished
            let minPlayers = game |> Option.bind _.BoxMinPlayers
            let maxPlayers = game |> Option.bind _.BoxMaxPlayers
            let bayesAverageRating = game |> Option.bind _.BayesAverageRating
            let numRatings = game |> Option.bind _.UsersRated
            let weight = game |> Option.bind _.AverageWeight
            
            let playerCountRatingTable =
                playerCountRatingResults
                // Workaround the fact that I'm not upserting rating votes by filtering the row with the most votes
                |> Seq.groupBy _.PlayerCount
                |> Seq.map (fun (_, rs) -> rs |> Seq.maxBy (fun r -> r.Best + r.Recommended + r.NotRecommended))
                // Null player count means more than any player cout listed
                |> Seq.sortBy (fun p ->
                    match p.PlayerCount with
                    | Some n -> (0, n)
                    | None -> (1, 0))
                |> Seq.map (fun p ->
                    let total = p.Best + p.NotRecommended + p.Recommended
                    
                    let playerCountText =
                        p.PlayerCount
                        |> Option.map _.ToString()
                        |> Option.defaultValue "More"
                        
                    let ratingsCells =
                        [p.Best; p.Recommended; p.NotRecommended]
                        |> List.map (fun n ->
                                    let percent = (float n) / (float total) * 100.0
                                    $"%.1f{percent}%% (%i{n})")
                        
                    [
                        [playerCountText]
                        ratingsCells
                        [$"{total}"]
                    ]
                    |> Seq.concat)
                |> Seq.insertAt 0 [""; "Best"; "Recommended"; "Not recommended"; "Vote count"]
            
            let updatedAt =
                game
                |> Option.map _.UpdateTouchedAt.ToUniversalTime().ToString("o")
                |> Option.defaultValue "Never"

            let view =
                ListingView.Render(
                    id = id,
                    pathBase = config.PathBase,
                    status = status,
                    title = title,
                    year = year,
                    updatedAt = updatedAt,
                    minPlayers = minPlayers,
                    maxPlayers = maxPlayers,
                    playCount = fetchedCount,
                    totalPlays = totalPlays,
                    averagePlayTime = average,
                    timeLeft = timeLeft,
                    percentileTable = percentileTable,
                    monthlyPlayTable = monthlyPlayTable,
                    otherGamesAheadOfThisOne = gameOrder,
                    playerCountRatingTable = playerCountRatingTable,
                    usersRated = numRatings,
                    bayesAverageRating = bayesAverageRating,
                    averageWeight = weight,
                    expansions = expansions,
                    baseGames = baseGames
                )

            return
                Results.Content(
                    statusCode = 200,
                    contentType = "text/html",
                    content = Giraffe.ViewEngine.RenderView.AsString.htmlDocument view
                )
        }

    /// The look-up page's result for a search by ID, as a list item. Only reads the database: a game that isn't loaded
    /// yet is listed by its number, and opening it fetches it.
    member this.SearchResult(id: int) =
        task {
            let! games =
                select {
                    for g in dbContext.Game do
                        where (g.Id = id)
                }
                |> dbContext.GetConnection().SelectAsync<Game>

            match Seq.tryHead games with
            | _ when id <= 0 || id = Game.UNPUBLISHED_PROTOTYPE_ID -> return Results.NotFound()
            // It can't be fetched
            | game when config.ReadOnly && not (game |> Option.exists _.UpdateFinishedAt.IsSome) ->
                return Results.NotFound()
            // Board games and expansions only, like the finder
            | Some game when game.UpdateFinishedAt.IsSome && game.ItemType.IsNone -> return Results.NotFound()
            | game ->
                return
                    Results.Content(
                        statusCode = 200,
                        contentType = "text/html",
                        content =
                            LookUpView.RenderSearchResult(
                                id,
                                game |> Option.bind _.Title,
                                game |> Option.bind _.YearPublished))
        }

    member this.ListingHead(id: int) =
        task {
            let conn = dbContext.GetConnection()

            let! gameResult =
                select {
                    for g in dbContext.Game do
                        where (g.Id = id)
                }
                |> conn.SelectAsync<Game>
            
            let gameOpt = gameResult |> Seq.tryHead
            let gameOrder = gameFetcher.GetJobOrder(id)
            
            match gameOpt, gameOrder with
            | _ when config.ReadOnly && not (gameOpt |> Option.exists _.UpdateFinishedAt.IsSome) ->
                // It won't be fetched
                return Results.NotFound()
            | None, _ ->
                // Game not fetched yet
                gameFetcher.EnqueueFetch(id)
                return Results.Accepted()
            | Some game, None ->
                match game.Title, game.UpdateFinishedAt with
                | Some _, Some _ ->
                    // Game ready
                    return Results.Ok()
                | None, Some _ ->
                    // Game fetched but invalid
                    return Results.NotFound()
                | _, None ->
                    // Game started but not running anymore, probably failed
                    gameFetcher.EnqueueFetch(id)
                    return Results.Accepted()
            | _, Some _ ->
                // The job is in progress
                return Results.Accepted()
        }
