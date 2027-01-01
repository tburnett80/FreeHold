using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>
/// Updates a SQL Server database. Updates run on a source of their own, which may sign in as another account than the
/// server's: one that may change the tables and give rights on them. Its connections are not pooled and have no time
/// limit.
/// </summary>
public sealed class SqlServerDatabaseUpdateAccessor(DbDataSource server, DbDataSource updates) : IDatabaseUpdateAccessor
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

    // Held to the end of the transaction, so a second caller waits.
    private const string LockSql =
        "EXEC sp_getapplock @Resource = 'freehold-updates', @LockMode = 'Exclusive', @LockTimeout = -1";

    private const string TableExistsSql =
        "SELECT COUNT(*) FROM information_schema.tables "
        + "WHERE table_schema = SCHEMA_NAME() AND table_name = 'schema_updates'";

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
        var serverAccount = await CurrentUserAsync(server, cancellationToken);
        await using var connection = await OpenAsync(updates, cancellationToken);
        try
        {
            var sameAccount = await UserOfAsync(connection, cancellationToken) == serverAccount;
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ExecuteAsync(connection, transaction, LockSql, cancellationToken);
            if (await CountAsync(connection, transaction, TableExistsSql, cancellationToken) == 0)
            {
                await ExecuteAsync(connection, transaction, CreateVersionsSql, cancellationToken);
                await ExecuteAsync(connection, transaction, AddVersionSql, cancellationToken, ("version", 1));
                if (!sameAccount)
                {
                    await ExecuteAsync(
                        connection,
                        transaction,
                        $"GRANT SELECT ON schema_updates TO {Quote(serverAccount)}",
                        cancellationToken);
                }
            }

            if (await CountAsync(connection, transaction, VersionSql, cancellationToken) >= update.Number)
            {
                return;
            }

            foreach (var statement in update.Statements)
            {
                if (!statement.Contains(DatabaseUpdate.ServerAccount))
                {
                    await ExecuteAsync(connection, transaction, statement, cancellationToken);
                }
                else if (!sameAccount)
                {
                    await ExecuteAsync(
                        connection,
                        transaction,
                        statement.Replace(DatabaseUpdate.ServerAccount, Quote(serverAccount)),
                        cancellationToken);
                }
            }

            await ExecuteAsync(connection, transaction, AddVersionSql, cancellationToken, ("version", update.Number));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static async Task<string> CurrentUserAsync(DbDataSource source, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(source, cancellationToken);
        try
        {
            return await UserOfAsync(connection, cancellationToken);
        }
        catch (DbException exception)
        {
            throw Failed(exception);
        }
    }

    private static async Task<string> UserOfAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand("SELECT CURRENT_USER", null);
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static bool IsMissingColumn(DbException exception) =>
        exception.Message.Contains("Invalid column name", StringComparison.Ordinal);

    private static bool IsMissingTable(DbException exception) =>
        exception.Message.Contains("Invalid object name", StringComparison.Ordinal);

    // Denied on a table, on a column, to create, to alter, and to give rights. The driver puts the number here.
    private static Exception Failed(DbException exception) =>
        exception.Data["HelpLink.EvtID"] is "229" or "230" or "262" or "1088" or "4613" or "15151"
            ? new DatabaseAccessDeniedException(exception)
            : new DataStoreException("The database call failed.", exception);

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
