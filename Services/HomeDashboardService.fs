namespace GameTime.Services

open System
open System.Threading
open System.Threading.Tasks
open GameTime.Data
open GameTime.Services.Internal
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

type HomeDashboardService(serviceProvider: IServiceProvider, logger: ILogger<HomeDashboardService>) =
    inherit SupervisedService(logger)
    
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
    
    override this.Workers = [ "Dashboard refresh", this.RefreshReports ]

    member private this.RefreshReports(stoppingToken: CancellationToken) =
        task {
            while not stoppingToken.IsCancellationRequested do
                do! this.Refresh()
                do! Task.Delay(TimeSpan.FromSeconds(float HomeDashboardService.REFRESH_DURATION_SECONDS), stoppingToken)
        }

    member private this.Refresh() =
        task {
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
        }
