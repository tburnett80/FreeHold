using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>The file index on SQL Server.</summary>
public sealed class SqlServerFileIndexAccessor(DbDataSource dataSource) : IFileIndexAccessor
{
    private const string SelectFiles =
        "SELECT public_id, storage_key, name, content_type, size_bytes, sha256, created_at, taken_at, path, group_id, "
        + "deleted_at, erased_at FROM files";

    // Text keeps the offset from UTC, which says what day it was where the photo was taken.
    private const string TakenAtFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    private const string Limit = "OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY";

    private const string FindSql = $"{SelectFiles} WHERE user_id = @user_id AND public_id = @public_id";

    private const string FirstPageSql =
        $"{SelectFiles} WHERE user_id = @user_id AND deleted_at IS NULL ORDER BY id {Limit}";

    private const string NextPageSql =
        $"""
        {SelectFiles}
        WHERE user_id = @user_id
          AND deleted_at IS NULL
          AND id > (SELECT id FROM files WHERE user_id = @user_id AND public_id = @after)
        ORDER BY id {Limit}
        """;

    // The collation makes LIKE compare exactly. "!" marks a character of the folder's name that would otherwise be a
    // wildcard.
    private const string InFolder =
        "path COLLATE Latin1_General_100_BIN2 LIKE @folder + N'%' ESCAPE '!' "
        + "AND path COLLATE Latin1_General_100_BIN2 NOT LIKE @folder + N'%/%' ESCAPE '!'";

    private const string FirstFolderPageSql =
        $"{SelectFiles} WHERE user_id = @user_id AND deleted_at IS NULL AND {InFolder} ORDER BY id {Limit}";

    private const string NextFolderPageSql =
        $"""
        {SelectFiles}
        WHERE user_id = @user_id
          AND deleted_at IS NULL AND {InFolder}
          AND id > (SELECT id FROM files WHERE user_id = @user_id AND public_id = @after)
        ORDER BY id {Limit}
        """;

    private const string PathsSql =
        "SELECT path FROM files WHERE user_id = @user_id AND deleted_at IS NULL AND path IS NOT NULL";

    private const string FirstDeletedSql =
        $"{SelectFiles} WHERE user_id = @user_id AND deleted_at IS NOT NULL AND erased_at IS NULL ORDER BY id {Limit}";

    private const string NextDeletedSql =
        $"""
        {SelectFiles}
        WHERE user_id = @user_id
          AND deleted_at IS NOT NULL AND erased_at IS NULL
          AND id > (SELECT id FROM files WHERE user_id = @user_id AND public_id = @after)
        ORDER BY id {Limit}
        """;

    private const string MarkDeletedSql =
        """
        UPDATE files SET deleted_at = @deleted_at
        WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NULL
        """;

    private const string RestoreSql =
        """
        UPDATE files SET deleted_at = NULL
        WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NOT NULL AND erased_at IS NULL
        """;

    private const string MarkErasedSql =
        """
        UPDATE files SET erased_at = @erased_at
        WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NOT NULL AND erased_at IS NULL
        """;

    private const string MarkExpiredErasedSql =
        "UPDATE files SET erased_at = @erased_at WHERE deleted_at <= @deleted_before AND erased_at IS NULL";

    private const string ListErasedSql =
        """
        SELECT e.storage_key, e.path FROM files e
        WHERE e.erased_at IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM files k WHERE k.user_id = e.user_id AND k.path = e.path AND k.erased_at IS NULL)
        """;

    // SUM and COUNT do not always return a BIGINT, hence the casts.
    private const string UsedBytesSql =
        "SELECT CAST(COALESCE(SUM(size_bytes), 0) AS BIGINT) FROM files "
        + "WHERE user_id = @user_id AND erased_at IS NULL";

    // Holds off other uploads by the same user until this transaction ends. Standard SQL has no way to lock a row.
    private const string LockUserSql = "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id";

    private const string IdUsedSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND public_id = @public_id";

    private const string ContentInUseSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND storage_key = @storage_key";

    private const string AddSql =
        """
        INSERT INTO files (
            user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at, taken_at, path,
            group_id)
        VALUES (
            @user_id, @public_id, @storage_key, @name, @content_type, @size_bytes, @sha256, @created_at, @taken_at,
            @path, @group_id)
        """;

    public async Task<bool> HasCurrentTablesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Reads no rows, but names every column.
            await QueryAsync($"{SelectFiles} WHERE 1 = 0", cancellationToken);
            return true;
        }
        catch (DataStoreException exception) when (exception.InnerException is DbException error && error.Message.Contains("Invalid column name", StringComparison.Ordinal))
        {
            return false;
        }
    }

    public async Task<FileRecord?> FindAsync(
        long userId, Guid publicId, CancellationToken cancellationToken = default)
    {
        var files = await QueryAsync(FindSql, cancellationToken, ("user_id", userId), ("public_id", ToText(publicId)));
        return files.SingleOrDefault();
    }

    public async Task<IReadOnlyList<FileRecord>> ListAsync(
        long userId,
        Guid? afterPublicId,
        int limit,
        string? folderPath = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new List<(string Name, object Value)> { ("user_id", userId), ("limit", limit) };
        if (afterPublicId is { } after)
        {
            parameters.Add(("after", ToText(after)));
        }

        if (folderPath is not null)
        {
            parameters.Add(("folder", $"{EscapeLike(folderPath)}/"));
        }

        var sql = folderPath is null
            ? afterPublicId is null ? FirstPageSql : NextPageSql
            : afterPublicId is null ? FirstFolderPageSql : NextFolderPageSql;
        return await QueryAsync(sql, cancellationToken, [.. parameters]);
    }

    public Task<IReadOnlyList<string>> ListPathsAsync(long userId, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync<IReadOnlyList<string>>(
            async connection =>
            {
                await using var command = connection.CreateCommand(PathsSql, null, ("user_id", userId));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var paths = new List<string>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    paths.Add(reader.GetString(0));
                }

                return paths;
            },
            cancellationToken);

    public async Task<IReadOnlyList<FileRecord>> ListDeletedAsync(
        long userId, Guid? afterPublicId, int limit, CancellationToken cancellationToken = default) =>
        afterPublicId is { } after
            ? await QueryAsync(
                NextDeletedSql, cancellationToken, ("user_id", userId), ("limit", limit), ("after", ToText(after)))
            : await QueryAsync(FirstDeletedSql, cancellationToken, ("user_id", userId), ("limit", limit));

    public async Task<bool> MarkDeletedAsync(
        long userId, Guid publicId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            MarkDeletedSql,
            cancellationToken,
            ("user_id", userId),
            ("public_id", ToText(publicId)),
            ("deleted_at", deletedAt)) == 1;

    public async Task<bool> RestoreAsync(
        long userId, Guid publicId, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            RestoreSql, cancellationToken, ("user_id", userId), ("public_id", ToText(publicId))) == 1;

    public async Task<bool> MarkErasedAsync(
        long userId, Guid publicId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            MarkErasedSql,
            cancellationToken,
            ("user_id", userId),
            ("public_id", ToText(publicId)),
            ("erased_at", erasedAt)) == 1;

    public Task MarkExpiredErasedAsync(
        DateTimeOffset deletedBefore, DateTimeOffset erasedAt, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            MarkExpiredErasedSql,
            cancellationToken,
            ("deleted_before", deletedBefore),
            ("erased_at", erasedAt));

    public Task<IReadOnlyList<DeletedContent>> ListErasedAsync(CancellationToken cancellationToken = default) =>
        dataSource.RunAsync<IReadOnlyList<DeletedContent>>(
            async connection =>
            {
                await using var command = connection.CreateCommand(ListErasedSql, null);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var deleted = new List<DeletedContent>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    deleted.Add(new DeletedContent(
                        Guid.ParseExact(reader.GetString(0), "D"),
                        reader.IsDBNull(1) ? null : reader.GetString(1)));
                }

                return deleted;
            },
            cancellationToken);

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
                    ("created_at", file.CreatedAt),
                    ("taken_at", OrNull(file.TakenAt?.ToString(TakenAtFormat, CultureInfo.InvariantCulture))),
                    ("path", OrNull(file.Path)),
                    ("group_id", OrNull(file.GroupId is { } group ? ToText(group) : null)));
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

    private static string EscapeLike(string text) =>
        text.Replace("!", "!!", StringComparison.Ordinal)
            .Replace("%", "!%", StringComparison.Ordinal)
            .Replace("_", "!_", StringComparison.Ordinal)
            .Replace("[", "![", StringComparison.Ordinal);

    private static string ToText(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static object OrNull(string? value) => (object?)value ?? DBNull.Value;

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

    /// <summary>Returns the number of rows changed.</summary>
    private Task<int> ChangeAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                return await command.ExecuteNonQueryAsync(cancellationToken);
            },
            cancellationToken);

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
                        reader.GetFieldValue<DateTimeOffset>(6),
                        reader.IsDBNull(7)
                            ? null
                            : DateTimeOffset.ParseExact(
                                reader.GetString(7), TakenAtFormat, CultureInfo.InvariantCulture),
                        reader.IsDBNull(8) ? null : reader.GetString(8),
                        reader.IsDBNull(9) ? null : Guid.ParseExact(reader.GetString(9), "D"),
                        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
                        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11)));
                }

                return files;
            },
            cancellationToken);
}
