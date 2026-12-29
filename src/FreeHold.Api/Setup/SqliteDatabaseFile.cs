using Microsoft.Data.Sqlite;

namespace FreeHold.Api.Setup;

/// <summary>
/// Creates the SQLite database file and its tables. SQLite has no server to set up, so this is the one database whose
/// tables the server creates (see docs/STANDARDS.md).
/// </summary>
public static class SqliteDatabaseFile
{
    /// <summary>
    /// Creates the database when its file is missing, and returns whether it did. An existing file is never opened or
    /// changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The connection string does not name a full file path, or files of an earlier database are still there.
    /// </exception>
    public static bool CreateIfMissing(string connectionString)
    {
        var path = new SqliteConnectionStringBuilder(connectionString).DataSource;

        // A relative path could point inside the container, where replacing it would lose the database.
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException(
                "The SQLite connection string must give the full path of a file, such as Data Source=/data/freehold.db.");
        }

        if (File.Exists(path))
        {
            return false;
        }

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
            CreateTables(newPath);
            File.Move(newPath, path);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false; // Another process created it first.
        }
        finally
        {
            foreach (var suffix in (ReadOnlySpan<string>)["", "-wal", "-shm", "-journal"])
            {
                // Deleting fails when the folder is missing, which would hide the reason nothing was created.
                if (File.Exists(newPath + suffix))
                {
                    File.Delete(newPath + suffix);
                }
            }
        }
    }

    private static void CreateTables(string path)
    {
        using var script = new StreamReader(
            typeof(SqliteDatabaseFile).Assembly.GetManifestResourceStream("sqlite-schema.sql")
            ?? throw new InvalidOperationException("The server was built without its SQLite table script."));

        // Not pooled, so that closing it writes everything into the one file.
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();

        // Write-ahead logging lets downloads and lists carry on during an upload. The file remembers it.
        command.CommandText = "PRAGMA journal_mode = WAL";
        command.ExecuteNonQuery();

        command.CommandText = script.ReadToEnd();
        command.ExecuteNonQuery();
    }
}
