namespace GameTime.LookUp

open System
open System.Threading
open System.Threading.Tasks
open GameTime.Common
open GameTime.Data
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

type HomeDashboardService(serviceProvider: IServiceProvider, logger: ILogger<HomeDashboardService>) =
    inherit SupervisedService(logger)
    
    // Neither expires: they're rewritten every REFRESH_INTERVAL
    static member GameCountCache: DbCache.CacheEntry<unit, GameCountReport> =
        { Key = fun () -> "dashboard-report:game-count"
          Version = 2
          Ttl = None }

    static member ListCache: DbCache.CacheEntry<DashboardList, GameListReport> =
        { Key =
            function
            | RecentGames -> "dashboard-report:recent-games"
            | RandomGames -> "dashboard-report:random-games"
          Version = 2
          Ttl = None }

    static member REFRESH_INTERVAL = TimeSpan.FromMinutes 1.0

    override this.Workers =
        [ "Dashboard refresh", this.Repeat(HomeDashboardService.REFRESH_INTERVAL, this.RefreshCountAndGames) ]

    /// Refreshes at once, then after each interval
    member private this.Repeat
        (interval: TimeSpan, refresh: DbContext -> Task<unit>)
        : CancellationToken -> Task<unit> =
        fun stoppingToken ->
            task {
                while not stoppingToken.IsCancellationRequested do
                    do! this.InScope refresh
                    do! Task.Delay(interval, stoppingToken)
            }

    /// Closes the database connection before the wait that follows
    member private this.InScope(refresh: DbContext -> Task<unit>) : Task<unit> =
        task {
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()
            do! refresh dbContext
        }

    member private this.RefreshCountAndGames(dbContext: DbContext) : Task<unit> =
        task {
            let queries = HomeDashboardQuery(dbContext)

            let! gameCount = queries.gameCount()
            let! recentGames = queries.recentGames()
            let! randomGames = queries.randomGames()

            do! DbCache.set dbContext HomeDashboardService.GameCountCache () gameCount
            do! DbCache.set dbContext HomeDashboardService.ListCache RecentGames recentGames
            do! DbCache.set dbContext HomeDashboardService.ListCache RandomGames randomGames
            logger.LogDebug("Home refreshed")
        }
