using FreeHold.Core.Accessors;

namespace FreeHold.Api.Setup;

/// <summary>Makes sure the SQLite database is there before the server answers requests.</summary>
internal sealed class SqliteDatabaseStartup(IDatabaseFileAccessor database, ILogger<SqliteDatabaseStartup> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // A warning, because on a server that was already in use it means the database has gone.
        if (await database.CreateIfMissingAsync(cancellationToken))
        {
            logger.LogWarning("Created a new, empty database: no database file was found.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
