using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;
using FreeHold.Core.Telemetry;

namespace FreeHold.Api.Setup;

/// <summary>
/// Does the encryption work that waits on the server, and picks up what a stop left halfway. The server answers
/// requests meanwhile.
/// </summary>
internal sealed class EncryptionWorker(
    IServiceScopeFactory scopes,
    IFileContentAccessor contents,
    TimeProvider timeProvider,
    ILogger<EncryptionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), timeProvider);
        try
        {
            // What a stop left half written is of no use.
            await contents.DeleteTemporaryAsync(stoppingToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove temporary files.");
        }

        do
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await FreeHoldSignals.RunJobAsync(
                    "encryption",
                    () => scope.ServiceProvider.GetRequiredService<IEncryptionManager>()
                        .ProcessPendingAsync(stoppingToken));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Not worth stopping the server over: it tries again shortly.
                // Only the kind of error, as a message from the system can hold a user's file and folder names.
                logger.LogWarning("Could not carry on with encryption ({Error}).", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
