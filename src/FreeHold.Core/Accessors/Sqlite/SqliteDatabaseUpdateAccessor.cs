using System.Data.Common;
using System.Globalization;
using FreeHold.Core.Accessors.Disk;

namespace FreeHold.Core.Accessors.Sqlite;

/// <summary>
/// Updates the SQLite database file, which has no accounts. The connections for updates must be a source of their own,
/// not pooled, without checks of references, and without a time limit.
/// </summary>
public sealed class SqliteDatabaseUpdateAccessor(DbDataSource server, DbDataSource updates, string path)
    : IDatabaseUpdateAccessor
{
    // One row for each number the database has had. The highest is its number.
    private const string VersionSql = "SELECT MAX(version) FROM schema_updates";

    private const string CreateVersionsSql = "CREATE TABLE schema_updates (version INTEGER NOT NULL PRIMARY KEY)";

    private const string AddVersionSql = "INSERT INTO schema_updates (version) VALUES (@version)";

    // Number 1's columns, as they were in 0.4.0 to 0.5.4. Later updates do not change these.
    private const string FirstFilesSql =
        "SELECT id, user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at, taken_at, "
            + "path, group_id, deleted_at, erased_at, content_tag, content_tag_key, encryption_key, edit_of, "
            + "thumbnail_id, thumbnail_key, thumbnail_code, thumbnail_payload_sha256, replaced_path, "
            + "replaced_thumbnail_id, version FROM files WHERE 1 = 0";

    private static readonly string[] OtherFirstTablesSql =
    [
        "SELECT id, public_id, issuer, subject, display_name, email, status, status_changed_at, storage_limit_bytes, "
            + "file_limit_bytes, deleted_retention_days, public_key, previous_key, encryption_state, created_at, "
            + "list_id FROM users WHERE 1 = 0",
        "SELECT storage_limit_bytes, file_limit_bytes, id FROM server_limits WHERE 1 = 0",
        "SELECT id, user_id, kind, public_id, version, edited_at, content_edited_at, content_id, size_bytes, "
            + "encryption_key, code, delete_code, payload_sha256, deleted_at, erased_at, replaced_content_id "
            + "FROM records WHERE 1 = 0",
        "SELECT id, user_id, public_id, kind, record_id, edited_at, replaced_at, content_id, size_bytes, "
            + "encryption_key, code, payload_sha256, erased_at, replaced_content_id FROM record_versions WHERE 1 = 0",
    ];

    private const string TableExistsSql =
        "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'schema_updates'";

    public async Task<int?> FindVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(server, cancellationToken);
        try
        {
            await using var command = connection.CreateCommand(VersionSql, null);
            return await command.ExecuteScalarAsync(cancellationToken) is { } version and not DBNull
                ? Convert.ToInt32(version, CultureInfo.InvariantCulture)
                : null;
        }
        catch (DbException exception) when (IsMissingTable(exception))
        {
            return null;
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }
    }

    public async Task<bool> HasFirstTablesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(server, cancellationToken);
        try
        {
            // Fails as any database that cannot be read does, so that one without tables is not taken for an old one.
            await ReadAsync(connection, FirstFilesSql, cancellationToken);
        }
        catch (DbException exception) when (IsMissingColumn(exception))
        {
            return false;
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }

        try
        {
            foreach (var sql in OtherFirstTablesSql)
            {
                await ReadAsync(connection, sql, cancellationToken);
            }

            return true;
        }
        catch (DbException exception) when (IsMissingColumn(exception) || IsMissingTable(exception))
        {
            return false;
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }
    }

    public async Task ApplyAsync(
        DatabaseUpdate update, bool keepCopy, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(updates, cancellationToken);
        try
        {
            // Takes the database's write lock, so a second caller waits here.
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (await CountAsync(connection, transaction, TableExistsSql, cancellationToken) == 0)
            {
                await ExecuteAsync(connection, transaction, CreateVersionsSql, cancellationToken);
                await ExecuteAsync(connection, transaction, AddVersionSql, cancellationToken, ("version", 1));
            }

            if (await CountAsync(connection, transaction, VersionSql, cancellationToken) >= update.Number)
            {
                return;
            }

            if (keepCopy)
            {
                await CopyAsync(update.Number, cancellationToken);
            }

            // SQLite has no accounts to give rights to.
            foreach (var statement in update.Statements.Where(s => !s.Contains(DatabaseUpdate.ServerAccount)))
            {
                await ExecuteAsync(connection, transaction, statement, cancellationToken);
            }

            // Not checked as the statements ran, so that a table could be built again.
            if (await CountAsync(
                    connection, transaction, "SELECT COUNT(*) FROM pragma_foreign_key_check", cancellationToken) > 0)
            {
                throw new DataStoreException(
                    "The update left rows that refer to nothing.", new InvalidDataException());
            }

            await ExecuteAsync(connection, transaction, AddVersionSql, cancellationToken, ("version", update.Number));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }
    }

    // Read on a second connection, which sees the database as it was before this update.
    private async Task CopyAsync(int number, CancellationToken cancellationToken)
    {
        var copy = string.Create(CultureInfo.InvariantCulture, $"{path}.before-{number}.bak");

        // Under another name first, so that a copy cut short is never taken for a whole one.
        var temporary = $"{copy}.new";
        try
        {
            File.Delete(temporary);
            await using (var source = await updates.OpenConnectionAsync(cancellationToken))
            {
                await ExecuteAsync(source, null, "VACUUM INTO @path", cancellationToken, ("path", temporary));
            }

            await using (var written = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite))
            {
                written.Flush(flushToDisk: true);
            }

            File.Move(temporary, copy, overwrite: true);
            DurableFiles.FlushFolder(Path.GetDirectoryName(Path.GetFullPath(copy))!);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool IsMissingColumn(DbException exception) =>
        exception.Message.Contains("no such column", StringComparison.Ordinal);

    private static bool IsMissingTable(DbException exception) =>
        exception.Message.Contains("no such table", StringComparison.Ordinal);

    private static Exception Failed(DbException exception) =>
        new DataStoreException("The database call failed.", exception);

    private static async Task<DbConnection> OpenAsync(DbDataSource source, CancellationToken cancellationToken)
    {
        try
        {
            return await source.OpenConnectionAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            throw new DataStoreException("The database could not be reached.", exception);
        }
    }

    private static async Task ReadAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(sql, null);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> CountAsync(
        DbConnection connection, DbTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(sql, transaction);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand(sql, transaction, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
