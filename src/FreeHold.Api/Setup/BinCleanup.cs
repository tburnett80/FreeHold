using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;

namespace FreeHold.Api.Setup;

/// <summary>
/// Erases what has been in a bin too long: once as the server starts, which catches up on time it was off, then
/// every hour. The server answers requests meanwhile.
/// </summary>
internal sealed class BinCleanup(
    IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<BinCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), timeProvider);
        do
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IFileManager>().EraseExpiredAsync(stoppingToken);
            }
            catch (DataStoreException exception)
            {
                // Not worth stopping the server over: it tries again in an hour.
                logger.LogWarning(exception, "Could not clean up deleted files.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
