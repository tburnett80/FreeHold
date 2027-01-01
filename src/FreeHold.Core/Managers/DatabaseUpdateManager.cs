using FreeHold.Core.Accessors;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class DatabaseUpdateManager(
    IDatabaseUpdateAccessor database, DatabaseUpdates updates, ILogger<DatabaseUpdateManager> logger)
    : IDatabaseUpdateManager
{
    public async Task UpdateAsync(CancellationToken cancellationToken = default)
    {
        int? recorded;
        bool usable;
        try
        {
            recorded = await database.FindVersionAsync(cancellationToken);
            usable = recorded is not null || await database.HasFirstTablesAsync(cancellationToken);
        }
        catch (DataStoreException exception) when (updates.All.Count == 0)
        {
            // With nothing to apply, a database that cannot be read is no reason to stop: it may come up later.
            logger.LogWarning(exception, "Could not check the database's tables.");
            return;
        }
        catch (DataStoreException exception)
        {
            logger.LogCritical(
                exception,
                "Could not check the database's tables, which may need an update. The server does not start.");
            throw Stop("The database's tables could not be checked.");
        }

        if (!usable)
        {
            throw Refuse(
                "The database is from an earlier version of FreeHold than can be updated: its tables lack columns this "
                + "server needs. Nothing has been changed. To start empty, move the database and the stored files aside "
                + "(with SQLite, the folder set by Storage:RootPath holds both) and start the server again.");
        }

        var version = recorded ?? 1;
        if (version > updates.Latest)
        {
            throw Refuse(
                "The database is from a newer version of FreeHold. Nothing has been changed. Run that version or a "
                + "later one, or restore the copy of the database made before it updated the tables.");
        }

        var pending = updates.All.Where(update => update.Number > version).ToList();
        foreach (var update in pending)
        {
            await ApplyAsync(update, keepCopy: update == pending[0], cancellationToken);
        }
    }

    private async Task ApplyAsync(DatabaseUpdate update, bool keepCopy, CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Updating the database's tables to number {Version}.", update.Number);
            await database.ApplyAsync(update, keepCopy, cancellationToken);
        }
        catch (DatabaseAccessDeniedException exception)
        {
            logger.LogCritical(
                exception,
                "Database update {Version} could not be made: the account may not change the tables. Set "
                + "ConnectionStrings:FreeHoldUpdates to an account that may. The server does not start.",
                update.Number);
            throw Stop("The database account may not change the tables.");
        }
        catch (Exception exception) when (exception is DataStoreException or IOException or UnauthorizedAccessException)
        {
            logger.LogCritical(
                exception,
                "Database update {Version} could not be made, and nothing of it was kept. The server does not start. If "
                + "the error is from signing in, check ConnectionStrings:FreeHoldUpdates. With SQLite, a copy from "
                + "before the updates is beside the database, if one could be made.",
                update.Number);
            throw Stop("A database update failed.");
        }
    }

    // Without the error that led here: what stops the server is printed in full, and a database's messages can quote
    // what is stored. The log above has it without them.
    private static InvalidOperationException Stop(string reason) => new(reason);

    // Logged too, so that the reason also reaches telemetry.
    private InvalidOperationException Refuse(string reason)
    {
#pragma warning disable CA2254 // One of the fixed texts above, without values.
        logger.LogCritical(reason);
#pragma warning restore CA2254
        return new InvalidOperationException(reason);
    }
}
