namespace GameTime.Services

open System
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
    
    override this.ExecuteAsync(stoppingToken) =
        task {
            while (not stoppingToken.IsCancellationRequested) do
                try
                    let currentBytes = raw.sqlite3_memory_used() |> float;
                    let peakBytes = raw.sqlite3_memory_highwater(resetFlag = 0) |> float;

                    CurrentSQLiteMemory.Set(currentBytes)
                    PeakSQLiteMemory.Set(peakBytes)
                    
                    do! Task.Delay(10000)
                with ex ->
                    logger.LogError(ex, "Error in AppMetricsService")
        }
