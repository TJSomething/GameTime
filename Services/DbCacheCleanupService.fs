namespace GameTime.Services

open System
open System.Threading
open System.Threading.Tasks
open GameTime.Data
open GameTime.Data.DbCache
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

/// <summary>
/// deletes expired DbCache entries at startup and then hourly; only registered when the database is writable
/// </summary>
type DbCacheCleanupService(serviceProvider: IServiceProvider, logger: ILogger<DbCacheCleanupService>) =
    inherit BackgroundService()

    static member PURGE_INTERVAL = TimeSpan.FromHours 1.0

    override this.ExecuteAsync(stoppingToken) =
        task {
            while not stoppingToken.IsCancellationRequested do
                try
                    use scope = serviceProvider.CreateAsyncScope()
                    use dbContext = scope.ServiceProvider.GetRequiredService<DbContext>()

                    let! deleted = purgeExpired dbContext
                    logger.LogDebug("Deleted {Count} expired cache entries", deleted)

                    do! Task.Delay(DbCacheCleanupService.PURGE_INTERVAL, stoppingToken)
                with
                | :? OperationCanceledException -> ()
                | ex ->
                    logger.LogError(ex, "Error in DbCacheCleanupService, retrying in 1 minute")

                    try
                        do! Task.Delay(TimeSpan.FromMinutes 1.0, stoppingToken)
                    with :? OperationCanceledException -> ()
        }
        :> Task
