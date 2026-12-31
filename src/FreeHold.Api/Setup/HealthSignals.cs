using FreeHold.Core.Accessors;
using FreeHold.Core.Telemetry;

namespace FreeHold.Api.Setup;

/// <summary>Looks every half minute whether the database answers and how much room the disk has left.</summary>
internal sealed class HealthSignals(
    IFileIndexAccessor files, IFileContentAccessor contents, TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), timeProvider);
        do
        {
            try
            {
                // Reads no rows.
                await files.HasCurrentTablesAsync(stoppingToken);
                FreeHoldSignals.DatabaseReachable(true);
            }
            catch (DataStoreException)
            {
                FreeHoldSignals.DatabaseReachable(false);
            }

            try
            {
                FreeHoldSignals.DiskFree((await contents.GetSpaceAsync(stoppingToken)).FreeBytes);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Counted as a disk failure where it happened.
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
