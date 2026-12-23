namespace GameTime.Services

open System
open System.Threading
open System.Threading.Tasks
open GameTime.Data
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging

/// <summary>
/// deletes expired DbCache entries at startup and then hourly; only registered when the database is writable
/// </summary>
type DbCacheCleanupService(serviceProvider: IServiceProvider, logger: ILogger<DbCacheCleanupService>) =
    inherit SupervisedService(logger)

    let purge () =
        task {
            use scope = serviceProvider.CreateAsyncScope()
            use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

            let! deleted = DbCache.purgeExpired dbContext
            logger.LogDebug("Deleted {Count} expired cache entries", deleted)
        }

    static member PURGE_INTERVAL = TimeSpan.FromHours 1.0

    override this.Workers =
        [ "Cache cleanup",
          fun stoppingToken ->
              task {
                  while not stoppingToken.IsCancellationRequested do
                      do! purge ()
                      do! Task.Delay(DbCacheCleanupService.PURGE_INTERVAL, stoppingToken)
              } ]
