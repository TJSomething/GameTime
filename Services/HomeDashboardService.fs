namespace GameTime.Services

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open GameTime.Data
open GameTime.Services.Internal
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

type HomeDashboardService(serviceProvider: IServiceProvider, logger: ILogger<HomeDashboardService>) =
    inherit BackgroundService()
    
    let jobTrigger: unit Channel = Channel.CreateUnbounded()
    
    // Neither expires: they're rewritten every REFRESH_DURATION_SECONDS
    static member GameCountCache: DbCache.CacheEntry<unit, GameCountReport> =
        { Key = fun () -> "dashboard-report:game-count"
          Version = 2
          Ttl = None }

    static member ListCache: DbCache.CacheEntry<DashboardList, GameListReport> =
        { Key =
            function
            | RecentGames -> "dashboard-report:recent-games"
            | RandomGames -> "dashboard-report:random-games"
            | MostPopularNow count -> $"dashboard-report:popular-now:players:{count}"
          Version = 2
          Ttl = None }

    static member REFRESH_DURATION_SECONDS = 60
    static member PLAYER_COUNT_MAX = 8
        
    [<Obsolete("This report has been removed but I'm keeping this key for reference.")>]
    static member getReportRecentTopGamesByPlayerCountKey (count: int) =
        $"dashboard-report:recent-most-played:players:{count}"
    
    /// <summary>
    /// triggers an update of the dashboard
    /// </summary>
    member this.TriggerUpdate() =
        // This is a fire and forget trigger
        jobTrigger.Writer.TryWrite(()) |> ignore

    override this.ExecuteAsync(stoppingToken) =
        let restartStrategy (t: unit -> Task<unit>) =
            task {
                while (not stoppingToken.IsCancellationRequested) do
                    try
                        do! t ()
                    with ex ->
                        if (not stoppingToken.IsCancellationRequested) then
                            logger.LogError(ex, "Error in DashboardUpdateService, restarting in 1 second")
                            do! Task.Delay(1000)
                        else
                            logger.LogError(ex, "Error in DashboardUpdateService during shutdown")
            }

        Task.WhenAll(
            restartStrategy (fun () -> this.TickReports(stoppingToken)),
            restartStrategy (fun () -> this.RefreshReports(stoppingToken))
        )
        
    member private this.TickReports (stoppingToken: CancellationToken) =
        task {
            let delay = TimeSpan.FromSeconds(HomeDashboardService.REFRESH_DURATION_SECONDS |> int64)
            
            this.TriggerUpdate()
               
            while (not stoppingToken.IsCancellationRequested) do
                try
                    do! Task.Delay(delay, stoppingToken)
                    this.TriggerUpdate()
                    
                    ()
                with
                | :? OperationCanceledException -> ()
        }
    
    member private this.RefreshReports (stoppingToken: CancellationToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                try
                    do! jobTrigger.Reader.ReadAsync(stoppingToken)
                    
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()
                    let queries = HomeDashboardQuery(dbContext)
                    
                    let! gameCount = queries.gameCount()
                    let! recentGames = queries.recentGames()
                    let! randomGames = queries.randomGames()
                    
                    do! DbCache.set dbContext HomeDashboardService.GameCountCache () gameCount
                    do! DbCache.set dbContext HomeDashboardService.ListCache RecentGames recentGames
                    do! DbCache.set dbContext HomeDashboardService.ListCache RandomGames randomGames
                    
                    for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                        let! games = queries.mostPopularNowByPlayerCount(playerCount)
                        do! DbCache.set dbContext HomeDashboardService.ListCache (MostPopularNow playerCount) games
                            
                    logger.LogDebug("Home refreshed")
                    
                    ()
                with
                | :? OperationCanceledException -> ()
        }
