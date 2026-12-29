using System.Data.Common;

namespace FreeHold.Core.Accessors.Sqlite;

/// <summary>
/// The SQLite database file. SQLite has no server to set up, so this is the one database whose tables the server
/// creates (see docs/STANDARDS.md). Register it as a singleton: its lock covers only the callers that share it.
/// </summary>
public sealed class SqliteDatabaseAccessor(DbProviderFactory driver, string path, string schema)
    : IDatabaseFileAccessor, IDisposable
{
    private readonly SemaphoreSlim _creating = new(1, 1);

    public async Task<bool> CreateIfMissingAsync(CancellationToken cancellationToken = default)
    {
        // A relative path could point inside the container, where replacing it would lose the database.
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException(
                "The SQLite connection string must give the full path of a file, such as Data Source=/data/freehold.db.");
        }

        await _creating.WaitAsync(cancellationToken);
        try
        {
            // Looked for while holding the lock, so that a caller that waited sees what the one before it created.
            return !File.Exists(path) && await CreateAsync(cancellationToken);
        }
        finally
        {
            _creating.Release();
        }
    }

    public void Dispose() => _creating.Dispose();

    private async Task<bool> CreateAsync(CancellationToken cancellationToken)
    {
        // Changes not yet written into a database that has gone. A new database must not pick them up, and they may
        // be all that is left of the old one. Checked for the file again, in case another process just created it.
        if ((File.Exists($"{path}-wal") || File.Exists($"{path}-journal")) && !File.Exists(path))
        {
            throw new InvalidOperationException(
                $"{path} is missing, but its log file is still there. Restore the database, or remove the log file.");
        }

        // Built under another name, so that a setup that failed part way is never taken for a database.
        var newPath = $"{path}.{Guid.NewGuid():N}.new";
        try
        {
            await CreateTablesAsync(newPath, cancellationToken);
            File.Move(newPath, path);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false; // Another process created it first.
        }
        catch (DbException exception)
        {
            throw new DataStoreException("The database could not be created.", exception);
        }
        finally
        {
            foreach (var suffix in (string[])["", "-wal", "-shm", "-journal"])
            {
                // Deleting fails when the folder is missing, which would hide the reason nothing was created.
                if (File.Exists(newPath + suffix))
                {
                    File.Delete(newPath + suffix);
                }
            }
        }
    }

    private async Task CreateTablesAsync(string newPath, CancellationToken cancellationToken)
    {
        await using var connection = driver.CreateConnection()
            ?? throw new InvalidOperationException("The database driver gave no connection.");

        // Not pooled, so that closing it writes everything into the one file.
        connection.ConnectionString =
            new DbConnectionStringBuilder { ["Data Source"] = newPath, ["Pooling"] = false }.ConnectionString;
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        // Write-ahead logging lets downloads and lists carry on during an upload. The file remembers it.
        command.CommandText = "PRAGMA journal_mode = WAL";
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText = schema;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
