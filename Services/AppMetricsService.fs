namespace GameTime.Services

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Prometheus
open SQLitePCL

type AppMetricsService(logger: ILogger<AppMetricsService>) =
    inherit BackgroundService()
    
    let CurrentSQLiteMemory =
        Metrics.CreateGauge("sqlite_current_memory", "amount of memory used by SQLite in bytes")
    
    let PeakSQLiteMemory =
        Metrics.CreateGauge("sqlite_peak_memory", "maximum amount of memory used by SQLite in bytes")
        
    override this.ExecuteAsync(cancel: CancellationToken) =
        task {
            Metrics.DefaultRegistry.AddBeforeCollectCallback(Func<CancellationToken, Task>(fun cancel ->
                task {
                    try
                        let currentBytes = raw.sqlite3_memory_used() |> float;
                        let peakBytes = raw.sqlite3_memory_highwater(resetFlag = 0) |> float;

                        CurrentSQLiteMemory.Set(currentBytes)
                        PeakSQLiteMemory.Set(peakBytes)
                    with ex ->
                        logger.LogError(ex, "Error in AppMetrics")
                }))
        }
