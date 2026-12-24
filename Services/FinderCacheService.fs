namespace GameTime.Services

open System
open System.Threading
open System.Threading.Tasks
open GameTime.Data
open GameTime.Services.Internal
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

/// <summary>
/// keeps the results of the finder's default search cached, since that's what the front page shows; only registered
/// when the database is writable
/// </summary>
type FinderCacheService(serviceProvider: IServiceProvider, logger: ILogger<FinderCacheService>) =
    inherit SupervisedService(logger)

    let refresh () =
        task {
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            let! report = FinderCacheService.RunDefaultSearch dbContext
            do! DbCache.set dbContext FinderCacheService.Cache () report
            logger.LogDebug("Default finder search refreshed")
        }

    /// Results only change as games are refetched, and they rank a year of plays, so they can be a little old
    static member REFRESH_INTERVAL = TimeSpan.FromMinutes 10.0

    /// The default search's results. They normally get replaced long before they expire; if they stop being, requests
    /// go back to searching. Bump the version if GameFinderSearch.Default changes too.
    static member Cache: DbCache.CacheEntry<unit, GameFinderReport> =
        { Key = fun () -> "finder-default-search"
          Version = 1
          Ttl = Some(TimeSpan.FromHours 1.0) }

    static member RunDefaultSearch(dbContext: DbContext) =
        task {
            let! results = GameFinderQuery(dbContext).Search(GameFinderSearch.Default, None)
            return { Results = List.toArray results }
        }

    override this.Workers =
        [ "Finder cache refresh",
          fun (stoppingToken: CancellationToken) ->
              task {
                  while not stoppingToken.IsCancellationRequested do
                      do! refresh ()
                      do! Task.Delay(FinderCacheService.REFRESH_INTERVAL, stoppingToken)
              } ]
