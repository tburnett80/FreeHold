namespace FreeHold.Api.Setup;

/// <summary>Makes sure the SQLite database is there before the server answers requests.</summary>
internal sealed class SqliteDatabaseStartup(string connectionString, ILogger<SqliteDatabaseStartup> logger)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A warning, because on a server that was already in use it means the database has gone.
        if (SqliteDatabaseFile.CreateIfMissing(connectionString))
        {
            logger.LogWarning("Created a new, empty database: no database file was found.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
