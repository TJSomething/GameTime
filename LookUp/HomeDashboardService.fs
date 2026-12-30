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
    
    // Neither expires: they're rewritten every REFRESH_INTERVAL or POPULAR_REFRESH_INTERVAL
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

    static member REFRESH_INTERVAL = TimeSpan.FromMinutes 1.0

    /// The popular lists average whole months, so they hardly change within an hour, and making them takes seconds of CPU.
    /// Doing that every minute used up most of a small server's share.
    static member POPULAR_REFRESH_INTERVAL = TimeSpan.FromHours 1.0

    static member PLAYER_COUNT_MAX = 8

    override this.Workers =
        [ "Dashboard refresh", this.Repeat(HomeDashboardService.REFRESH_INTERVAL, this.RefreshCountAndGames)
          "Popular games refresh", this.Repeat(HomeDashboardService.POPULAR_REFRESH_INTERVAL, this.RefreshPopular) ]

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

    member private this.RefreshPopular(dbContext: DbContext) : Task<unit> =
        task {
            let queries = HomeDashboardQuery(dbContext)

            for playerCount in [1..HomeDashboardService.PLAYER_COUNT_MAX] do
                let! games = queries.mostPopularNowByPlayerCount(playerCount)
                do! DbCache.set dbContext HomeDashboardService.ListCache (MostPopularNow playerCount) games

            logger.LogDebug("Popular games refreshed")
        }
