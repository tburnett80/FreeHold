using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.Sqlite;

/// <summary>The file index on SQLite.</summary>
public sealed class SqliteFileIndexAccessor(DbDataSource dataSource) : IFileIndexAccessor
{
    private const string SelectFiles =
        "SELECT public_id, storage_key, name, content_type, size_bytes, sha256, created_at FROM files";

    private const string Limit = "LIMIT @limit"; // SQLite has no FETCH NEXT.

    private const string FindSql = $"{SelectFiles} WHERE user_id = @user_id AND public_id = @public_id";

    private const string FirstPageSql = $"{SelectFiles} WHERE user_id = @user_id ORDER BY id {Limit}";

    private const string NextPageSql =
        $"""
        {SelectFiles}
        WHERE user_id = @user_id
          AND id > (SELECT id FROM files WHERE user_id = @user_id AND public_id = @after)
        ORDER BY id {Limit}
        """;

    // SUM and COUNT do not always return a BIGINT, hence the casts.
    private const string UsedBytesSql =
        "SELECT CAST(COALESCE(SUM(size_bytes), 0) AS BIGINT) FROM files WHERE user_id = @user_id";

    // SQLite has no row locks. Its transactions here are "immediate": each holds the only write lock from the start, so
    // uploads run one at a time until it ends. This only confirms that the user exists.
    private const string LockUserSql = "SELECT id FROM users WHERE id = @user_id";

    private const string IdUsedSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND public_id = @public_id";

    private const string ContentInUseSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND storage_key = @storage_key";

    private const string AddSql =
        """
        INSERT INTO files (user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at)
        VALUES (@user_id, @public_id, @storage_key, @name, @content_type, @size_bytes, @sha256, @created_at)
        """;

    public async Task<FileRecord?> FindAsync(
        long userId, Guid publicId, CancellationToken cancellationToken = default)
    {
        var files = await QueryAsync(FindSql, cancellationToken, ("user_id", userId), ("public_id", ToText(publicId)));
        return files.SingleOrDefault();
    }

    public async Task<IReadOnlyList<FileRecord>> ListAsync(
        long userId, Guid? afterPublicId, int limit, CancellationToken cancellationToken = default) =>
        afterPublicId is { } after
            ? await QueryAsync(
                NextPageSql, cancellationToken, ("user_id", userId), ("limit", limit), ("after", ToText(after)))
            : await QueryAsync(FirstPageSql, cancellationToken, ("user_id", userId), ("limit", limit));

    public Task<long> GetUsedBytesAsync(long userId, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            connection => ScalarAsync(connection, UsedBytesSql, null, cancellationToken, ("user_id", userId)),
            cancellationToken);

    public Task<AddFileOutcome> AddAsync(
        long userId, FileRecord file, long userLimitBytes, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                // Disposing without a commit rolls back.
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await LockUserAsync(connection, transaction, userId, cancellationToken);

                if (await ScalarAsync(
                    connection,
                    IdUsedSql,
                    transaction,
                    cancellationToken,
                    ("user_id", userId),
                    ("public_id", ToText(file.PublicId))) > 0)
                {
                    return AddFileOutcome.IdAlreadyUsed;
                }

                var used = await ScalarAsync(
                    connection, UsedBytesSql, transaction, cancellationToken, ("user_id", userId));
                if (file.SizeBytes > userLimitBytes - used)
                {
                    return AddFileOutcome.LimitReached;
                }

                await using var add = connection.CreateCommand(
                    AddSql,
                    transaction,
                    ("user_id", userId),
                    ("public_id", ToText(file.PublicId)),
                    ("storage_key", ToText(file.StorageKey)),
                    ("name", file.Name),
                    ("content_type", file.ContentType),
                    ("size_bytes", file.SizeBytes),
                    ("sha256", Convert.ToHexStringLower(file.Sha256)),
                    ("created_at", file.CreatedAt));
                await add.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return AddFileOutcome.Added;
            },
            cancellationToken);

    public Task<bool> IsContentInUseAsync(
        long userId, Guid storageKey, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await LockUserAsync(connection, transaction, userId, cancellationToken);
                return await ScalarAsync(
                    connection,
                    ContentInUseSql,
                    transaction,
                    cancellationToken,
                    ("user_id", userId),
                    ("storage_key", ToText(storageKey))) > 0;
            },
            cancellationToken);

    private static string ToText(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static async Task LockUserAsync(
        DbConnection connection, DbTransaction transaction, long userId, CancellationToken cancellationToken) =>
        await ScalarAsync(connection, LockUserSql, transaction, cancellationToken, ("user_id", userId));

    private static async Task<long> ScalarAsync(
        DbConnection connection,
        string sql,
        DbTransaction? transaction,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand(sql, transaction, parameters);
        return await command.ExecuteScalarAsync(cancellationToken) is long value
            ? value
            : throw new InvalidOperationException("The database returned no value where one was expected.");
    }

    private Task<List<FileRecord>> QueryAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var files = new List<FileRecord>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    files.Add(new FileRecord(
                        Guid.ParseExact(reader.GetString(0), "D"),
                        Guid.ParseExact(reader.GetString(1), "D"),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt64(4),
                        Convert.FromHexString(reader.GetString(5)),
                        reader.GetFieldValue<DateTimeOffset>(6)));
                }

                return files;
            },
            cancellationToken);
}
