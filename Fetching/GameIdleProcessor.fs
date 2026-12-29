namespace GameTime.Fetching

open System
open System.Linq
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open System.Xml.XPath

open Dapper
open Dapper.FSharp.SQLite

open Microsoft.Extensions.DependencyInjection

open GameTime.Data
open GameTime.Data.Entities
open GameTime.Fetching.XmlUtils

/// Games on a list from BGG that are worth fetching, in the list's order
type private Candidates =
    { /// GameTime doesn't have these
      New: int list
      /// GameTime has these, but no fetch of them finished in the last 30 days
      Stale: int list }

type GameIdleProcessor
    (
        enqueue: int -> FetchKind -> unit,
        getActiveJobCount: unit -> int,
        serviceProvider: IServiceProvider,
        download: string -> FetchPriority -> Task<XDocument>
    ) =
    
    /// How many plays BGG puts on a page
    let PLAYS_PAGE_SIZE = 100

    let extractGameIds (xmlDoc: XDocument) =
        xmlDoc
        |> Option.ofObj
        |?> _.XPathSelectElements("//items/item[@id]")
        |?> Seq.collect (fun e ->
            e.Attribute(XName.Get("id"))
            |> Option.ofObj
            |?> _.Value
            |> Option.toList)
        |> Option.toList
        |> Seq.concat
        |> Seq.map int
        |> Seq.toList
        
    /// <summary>
    /// downloads a random page of the plays at the URL, or None if there aren't any
    /// </summary>
    /// <param name="urlPrefix">the URL of the plays, without a page</param>
    /// <param name="knownTotal">how many plays there are, if that's known, which saves downloading the first page to
    /// find out</param>
    let getRandomPlaysPage (urlPrefix: string) (knownTotal: int option) =
        task {
            // BGG counts pages from 1
            let randomPage total = Random.Shared.Next(1, (total + PLAYS_PAGE_SIZE - 1) / PLAYS_PAGE_SIZE + 1)
            let downloadPage (page: int) = download $"{urlPrefix}&page={page}" FetchPriority.Background

            match knownTotal with
            | Some total when total > 0 ->
                let! page = downloadPage (randomPage total)
                return Some page
            | _ ->
                let! firstPage = downloadPage 1

                match firstPage |> attrInt "/plays" "total" with
                | Some total when total > 0 ->
                    match randomPage total with
                    | 1 -> return Some firstPage
                    | n ->
                        let! page = downloadPage n
                        return Some page
                | _ -> return None
        }

    let findCandidates (dbContext: DbContext) (ids: int list) =
        task {
            let! existingGames =
                select {
                    for game in dbContext.Game do
                    where (isIn game.Id ids)
                } |> dbContext.GetConnection().SelectAsync<Game>

            let staleBefore = DateTime.Now.AddDays(-30)
            let isStale =
                existingGames
                |> Seq.map (fun g -> g.Id, g.UpdateFinishedAt |> Option.forall (fun d -> d <= staleBefore))
                |> dict

            let distinctIds = List.distinct ids
            return
                { New = distinctIds |> List.filter (isStale.ContainsKey >> not)
                  Stale = distinctIds |> List.filter (fun id -> isStale.ContainsKey id && isStale[id]) }
        }

    /// Looks through up to MAX_TRIES random lists of games for one with new games, and returns those. If none has any,
    /// it's one of the stale games they had, rather than searching again for those.
    let pickFromRandomLists
        (dbContext: DbContext)
        (stoppingToken: CancellationToken)
        (getRandomList: DbContext -> Task<int list>)
        =
        task {
            let mutable newGames = []
            let mutable stale = []
            let mutable tries = 0

            while newGames.IsEmpty && tries < GameIdleProcessor.MAX_TRIES && not stoppingToken.IsCancellationRequested do
                let! ids = getRandomList dbContext
                let! candidates = findCandidates dbContext ids
                newGames <- candidates.New |> List.randomShuffle
                stale <- candidates.Stale @ stale
                tries <- tries + 1

            return
                if newGames.IsEmpty then
                    stale |> List.randomShuffle |> List.truncate 1
                else
                    newGames
        }

    let getListFromSearch (dbContext: DbContext) =
        task {
            // Pick a random 3 letter prefix of a previously fetched game
            let! gameCountResult =
                select {
                    for game in dbContext.Game do
                    count "*" "Value"
                } |> dbContext.GetConnection().SelectAsync<{| Value: int64 |}>
            PreserveRecordFields<{| Value: int64 |}>
                
            let gameCount = gameCountResult |> Seq.head |> _.Value |> int
            
            let randomOffset = Random.Shared.Next(gameCount)
                
            let! randomGame =
                select {
                    for game in dbContext.Game do
                    take randomOffset 1
                } |> dbContext.GetConnection().SelectAsync<Game>
            
            // Take the first three letters of a random word
            let searchString =
                randomGame
                |> Seq.tryHead
                |> Option.bind _.Title
                |> Option.map _.Split(" ")
                |> Option.map Seq.randomChoice
                |> Option.filter (fun word -> word.Length >= 3)
                |> Option.map _.Substring(0, 3)
                |> Option.defaultValue "the"
            
            // Search BGG for that prefix
            let! resultXml = download $"https://boardgamegeek.com/xmlapi2/search?query={searchString}&type=boardgame" FetchPriority.Background
            
            return extractGameIds resultXml
        }
        
    
    /// Get a random list of games from BGG that's approximately weighted by plays, by:
    ///
    /// 1. Fetch a random play from the database.
    /// 2. Fetch a random page of plays for that play's game from BGG.
    /// 3. Find a random username in that page.
    /// 4. Fetch a random page of plays for that user from BGG.
    /// 5. Take all game IDs on that page.
    let getListFromUserPlayHistory (dbContext: DbContext) =
        task {
            let conn = dbContext.GetConnection()
            
            // Fetch a random play from the DB
            // language=sql
            let! randomPlays =
                """
with row_count as (
    -- max(rowid) doesn't require a table scan like count(*)
    select max(rowid) as max_rowid from Play
),
random_play_loop(play_id, next_rowid, count) as (
    select
        null,
        abs(random() % (select max_rowid from row_count)) + 1 as next_row_id,
        0
    union all
    select
        case
            when (
                select count(*)
                from Play
                where Play.rowid = next_rowid
            ) = 0 then
                null
            else
                (select Id from Play where Play.rowid = next_rowid)
            end,
        abs(random() % (select max_rowid from row_count)) + 1,
        count + 1
    from random_play_loop
    where
        play_id is null
        and count < 1000
)
select Play.*
from random_play_loop
join Play
    on Play.Id = random_play_loop.play_id;
            """ |> conn.QueryAsync<Play>
            PreserveRecordFields<Play>
            
            // 
            let gameIdOpt = randomPlays |> Seq.tryHead |> Option.map _.GameId
            
            let! randomGamePlaysPage =
                match gameIdOpt with
                | None ->
                    task { return None }
                | Some gameId ->
                    task {
                        // BGG's total from the game's last fetch, or 0 if one is unfinished
                        let! total =
                            conn.ExecuteScalarAsync<int>(
                                "select TotalPlays from Game where Id = @id",
                                {| id = gameId |})

                        return!
                            getRandomPlaysPage $"https://boardgamegeek.com/xmlapi2/plays?id=%d{gameId}" (Some total)
                    }
                
            let randomUsername =
                match randomGamePlaysPage with
                | Some page ->
                    let usernames =
                        page
                        |> Option.ofObj
                        |?> _.XPathSelectElements("//plays/play/players/player[string-length(@username) > 0]")
                        |> Option.toList
                        |> Seq.concat
                        |> Seq.collect (fun elem ->
                            attrStr "." "username" elem
                            |> Option.toList)
                    
                    if usernames.Count() > 0 then
                        usernames |> Seq.randomChoice |> Some
                    else
                        None
                | _ -> None
            
            let! randomUserPlaysPage =
                match randomUsername with
                | Some name ->
                    getRandomPlaysPage $"https://boardgamegeek.com/xmlapi2/plays?username=%s{name}" None
                | _ ->
                    task { return None }
            
            return
                randomUserPlaysPage
                // Relative to each item: a bare //subtype searches the whole page, which let through every
                // item, video games included, whenever any play on the page was a board game. Expansions also
                // carry the boardgame subtype, so they still match.
                |?> _.XPathSelectElements("//item[subtypes/subtype[@value = \"boardgame\"]]")
                |> Option.toList
                |> Seq.concat
                |> Seq.collect (fun elem -> attrInt "." "objectid" elem |> Option.toList)
                |> Seq.toList
        }
    
    /// The IDs on BGG's list of the hottest games, and when they were downloaded
    let mutable hotList: (int list * DateTime) option = None

    /// The hottest games, from a list up to HOT_LIST_MAX_AGE old
    let getHotGames (dbContext: DbContext) =
        task {
            let! ids =
                match hotList with
                | Some(ids, downloadedAt) when DateTime.UtcNow - downloadedAt < GameIdleProcessor.HOT_LIST_MAX_AGE ->
                    Task.FromResult ids
                | _ ->
                    task {
                        let! xml =
                            download "https://boardgamegeek.com/xmlapi2/hot?type=boardgame" FetchPriority.Background

                        let ids = extractGameIds xml
                        hotList <- Some(ids, DateTime.UtcNow)
                        return ids
                    }

            // Not kept with the list, since games on it get fetched
            return! findCandidates dbContext ids
        }

    /// Runs these in order until one finds games
    let rec firstFound (pickers: (unit -> Task<int list>) list) =
        task {
            match pickers with
            | [] -> return []
            | pick :: rest ->
                match! pick () with
                | [] -> return! firstFound rest
                | ids -> return ids
        }

    /// How many random lists of games to look through for a new one, at up to 3 requests each, before settling for a
    /// stale one
    static member MAX_TRIES = 3

    /// The hot list changes slowly, and it's looked at for every pick
    static member HOT_LIST_MAX_AGE = TimeSpan.FromHours 1.0

    /// The most games to pick at once: as many as share a request for their info. A search can turn up hundreds of new
    /// games, and visitors' games would wait behind them.
    static member MAX_PICKED = GameInitializationProcessor.THING_BATCH_SIZE

    /// <summary>
    /// picks what to fetch when there's nothing else to do: the first of these that there is
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>A game that was unfinished but fetched at least some plays, or that hasn't been touched in an hour (its
    /// fetch died before reaching plays, say in a restart)</item>
    /// <item>A finished game that used an old version of the fetcher, or several that only lack
    /// info, which share a request for it</item>
    /// <item>BGG's list of the hottest games: the new ones, or else a stale one</item>
    /// <item>Games from random users' play histories: the new ones, or else a stale one</item>
    /// <item>Games from searching for random strings: the new ones, or else a stale one</item>
    /// <item>The least recently updated game</item>
    /// </list>
    /// New games are picked up to MAX_PICKED at a time, since most take only a couple of requests to fetch.
    /// The first two skip games that have failed Game.MAX_FETCH_ATTEMPTS fetches in a row.
    /// </remarks>
    member this.Pick(dbContext: DbContext, stoppingToken: CancellationToken) : Task<(int * FetchKind) list> =
        task {
            // Nothing is fetched while a job is active, so nothing unfinished is still in progress. The hour keeps a
            // game whose fetch keeps failing from being retried every second.
            let retryBefore = DateTime.Now.AddHours(-1)
            let maxAttempts = Game.MAX_FETCH_ATTEMPTS
            let! unfinishedGames =
                select {
                    for g in dbContext.Game do
                        where (isNullValue g.UpdateFinishedAt)
                        andWhere (g.FetchedPlays > 0 || g.UpdateTouchedAt < retryBefore)
                        andWhere (g.FetchAttempts < maxAttempts)
                        orderBy g.Id
                        take 0 1
                }
                |> dbContext.GetConnection().SelectAsync<Game>

            let version = Some Game.CURRENT_VERSION
            let! oldGames =
                select {
                    for g in dbContext.Game do
                        where (isNotNullValue g.UpdateFinishedAt)
                        andWhere (g.UpdateVersion < version || isNullValue g.UpdateVersion)
                        andWhere (g.FetchAttempts < maxAttempts)
                        // A failed info-only upgrade leaves the game finished on its old
                        // version, so put it behind the others rather than retrying it at once
                        orderBy g.FetchAttempts
                        thenBy g.Id
                        take 0 GameIdleProcessor.MAX_PICKED
                }
                |> dbContext.GetConnection().SelectAsync<Game>

            let needsOnlyInfo (g: Game) =
                g.UpdateVersion |> Option.exists (fun v -> v >= Game.INFO_ONLY_UPGRADE_FROM)

            match Seq.tryHead unfinishedGames, Seq.tryHead oldGames with
            | Some g, _ -> return [ g.Id, Full ]
            | None, Some g when needsOnlyInfo g ->
                return oldGames |> Seq.filter needsOnlyInfo |> Seq.map (fun g -> g.Id, InfoOnly) |> Seq.toList
            | None, Some g -> return [ g.Id, Full ]
            | None, None ->
                let! found =
                    firstFound [
                        fun () ->
                            task {
                                let! hot = getHotGames dbContext
                                return if hot.New.IsEmpty then List.truncate 1 hot.Stale else hot.New
                            }
                        fun () -> pickFromRandomLists dbContext stoppingToken getListFromUserPlayHistory
                        fun () -> pickFromRandomLists dbContext stoppingToken getListFromSearch
                        fun () ->
                            task {
                                let! oldestGame =
                                    select {
                                        for g in dbContext.Game do
                                            where (isNotNullValue g.UpdateFinishedAt)
                                            orderBy g.UpdateFinishedAt
                                            take 0 1
                                    }
                                    |> dbContext.GetConnection().SelectAsync<Game>

                                return oldestGame |> Seq.map _.Id |> Seq.toList
                            }
                    ]

                return found |> List.truncate GameIdleProcessor.MAX_PICKED |> List.map (fun id -> id, Full)
        }

    /// Whenever no game is being fetched, queues what Pick finds
    member this.Start(stoppingToken: CancellationToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                if getActiveJobCount() = 0 then
                    // Fresh scope per check so nothing resolved here outlives it
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

                    let! picked = this.Pick(dbContext, stoppingToken)

                    picked |> List.iter (fun (id, kind) -> enqueue id kind)

                try
                    do! Task.Delay(1000, stoppingToken)
                with :? OperationCanceledException ->
                    ()
        }
