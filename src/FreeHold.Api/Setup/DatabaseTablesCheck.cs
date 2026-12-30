using FreeHold.Core.Accessors;

namespace FreeHold.Api.Setup;

/// <summary>Stops the server from starting on a database whose tables are older than it needs.</summary>
internal sealed class DatabaseTablesCheck(IFileIndexAccessor files, ILogger<DatabaseTablesCheck> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        bool current;
        try
        {
            current = await files.HasCurrentTablesAsync(cancellationToken);
        }
        catch (DataStoreException exception)
        {
            // A database that cannot be reached is no reason to stop: it may come up later.
            logger.LogWarning(exception, "Could not check the database's tables.");
            return;
        }

        if (!current)
        {
            throw new InvalidOperationException(
                "The database is from an earlier version of FreeHold: its files table lacks columns this server "
                + "needs, and the server does not change existing tables. Nothing has been changed. To start empty, "
                + "move the database and the stored files aside (with SQLite, the folder set by Storage:RootPath holds "
                + "both) and start the server again.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
