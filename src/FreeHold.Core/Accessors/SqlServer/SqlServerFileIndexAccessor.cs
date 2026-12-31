using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>The file index on SQL Server.</summary>
public sealed class SqlServerFileIndexAccessor(DbDataSource dataSource) : IFileIndexAccessor
{
    private const string SelectFiles =
        "SELECT public_id, storage_key, name, content_type, size_bytes, sha256, created_at, taken_at, path, group_id, "
        + "deleted_at, erased_at, content_tag, content_tag_key, encryption_key, edit_of, thumbnail_id, thumbnail_key, "
        + "thumbnail_code, thumbnail_payload_sha256, replaced_path, replaced_thumbnail_id, version FROM files";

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

    // An encrypted file is in no folder of the user's.
    private const string PathsSql =
        "SELECT path FROM files "
        + "WHERE user_id = @user_id AND deleted_at IS NULL AND path IS NOT NULL AND encryption_key IS NULL";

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

    private const string ChangesSql =
        $"{SelectFiles} WHERE user_id = @user_id AND version > @after ORDER BY version {Limit}";

    private const string ListIdSql = "SELECT list_id FROM users WHERE id = @user_id";

    private const string LastVersionSql =
        "SELECT CAST(COALESCE(MAX(version), 0) AS BIGINT) FROM files WHERE user_id = @user_id";

    private const string LiveCountSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files "
        + "WHERE user_id = @user_id AND deleted_at IS NULL AND erased_at IS NULL";

    private const string TouchDeletedSql =
        "UPDATE f SET version = @last + id "
        + "FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND deleted_at IS NOT NULL AND erased_at IS NULL";

    // Every update here forces a seek. On a small table SQL Server would rather read every row, taking a lock on each,
    // and two users' writes then deadlock over one another's rows.
    private const string MarkDeletedSql =
        """
        UPDATE f SET version = @last + 1, deleted_at = @deleted_at
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NULL
        """;

    private const string RestoreSql =
        """
        UPDATE f SET version = @last + 1, deleted_at = NULL
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NOT NULL AND erased_at IS NULL
        """;

    private const string MarkErasedSql =
        """
        UPDATE f SET version = @last + 1, erased_at = @erased_at
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND deleted_at IS NOT NULL AND erased_at IS NULL
        """;

    private const string MarkExpiredErasedSql =
        "UPDATE f SET version = @last + id, erased_at = @erased_at "
        + "FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND deleted_at <= @deleted_before AND erased_at IS NULL";

    private const string MarkAllDeletedSql =
        "UPDATE f SET version = @last + id, deleted_at = @erased_at FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND deleted_at IS NULL";

    private const string MarkAllErasedSql =
        "UPDATE f SET version = @last + id, erased_at = @erased_at FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND erased_at IS NULL";

    // Contacts, events and their kept versions count with the files, in bytes but not as files.
    private const string UsageSql =
        """
        SELECT user_id, CAST(SUM(files) AS BIGINT), CAST(SUM(bytes) AS BIGINT) FROM (
            SELECT user_id, 1 AS files, size_bytes AS bytes FROM files WHERE erased_at IS NULL
            UNION ALL
            SELECT user_id, 0, size_bytes FROM records WHERE erased_at IS NULL
            UNION ALL
            SELECT user_id, 0, size_bytes FROM record_versions WHERE erased_at IS NULL
        ) AS used
        GROUP BY user_id
        """;

    private const string ListErasedSql =
        """
        SELECT e.storage_key, e.path, e.thumbnail_id FROM files e
        WHERE e.erased_at IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM files k WHERE k.user_id = e.user_id AND k.path = e.path AND k.erased_at IS NULL)
        """;

    // SUM and COUNT do not always return a BIGINT, hence the casts.
    private const string UsedBytesSql =
        """
        SELECT CAST(
            (SELECT COALESCE(SUM(size_bytes), 0) FROM files WHERE user_id = @user_id AND erased_at IS NULL)
            + (SELECT COALESCE(SUM(size_bytes), 0) FROM records WHERE user_id = @user_id AND erased_at IS NULL)
            + (SELECT COALESCE(SUM(size_bytes), 0) FROM record_versions WHERE user_id = @user_id AND erased_at IS NULL)
            AS BIGINT)
        """;

    // Holds off other uploads by the same user until this transaction ends.
    private const string LockUserSql = "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id";

    private const string KeySql = "SELECT public_key FROM users WHERE id = @user_id";

    private const string AllSql = $"{SelectFiles} WHERE user_id = @user_id ORDER BY id";

    // A newer edit of a file takes the place of the earlier one, which goes to the bin.
    private const string ReplaceEditSql =
        """
        UPDATE f SET version = @last + id, deleted_at = @deleted_at
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND edit_of = @edit_of AND public_id <> @public_id AND deleted_at IS NULL
        """;

    private const string SwitchSql =
        """
        UPDATE f SET version = @last + 1, name = @name, content_type = @content_type, size_bytes = @size_bytes, sha256 = @sha256,
            taken_at = @taken_at, path = @path, content_tag = @content_tag, content_tag_key = @content_tag_key,
            encryption_key = @encryption_key, replaced_path = @expected_path
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND path = @expected_path AND erased_at IS NULL
          AND replaced_path IS NULL
        """;

    private const string FirstThumbnailSql =
        """
        UPDATE f SET version = @last + 1, thumbnail_id = @thumbnail_id, thumbnail_key = @key, thumbnail_code = @code,
            thumbnail_payload_sha256 = @payload
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND erased_at IS NULL AND thumbnail_id IS NULL
        """;

    private const string NextThumbnailSql =
        """
        UPDATE f SET version = @last + 1, thumbnail_id = @thumbnail_id, thumbnail_key = @key, thumbnail_code = @code,
            thumbnail_payload_sha256 = @payload, replaced_thumbnail_id = @expected
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND erased_at IS NULL AND thumbnail_id = @expected
          AND replaced_thumbnail_id IS NULL
        """;

    private const string ClearThumbnailSql =
        """
        UPDATE f SET version = @last + 1, thumbnail_id = NULL, thumbnail_key = NULL, thumbnail_code = NULL,
            thumbnail_payload_sha256 = NULL, replaced_thumbnail_id = @expected
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND erased_at IS NULL AND thumbnail_id = @expected
          AND replaced_thumbnail_id IS NULL
        """;

    private const string ThumbnailCodeSql =
        "UPDATE f SET version = @last + 1, thumbnail_code = @code "
        + "FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND thumbnail_payload_sha256 = @payload";

    private const string ContentTagSql =
        "UPDATE f SET version = @last + 1, content_tag = @content_tag, content_tag_key = @key "
        + "FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id AND encryption_key IS NULL";

    private const string ClearReplacedSql =
        "UPDATE f SET version = @last + 1, replaced_path = NULL, replaced_thumbnail_id = NULL "
        + "FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND public_id = @public_id";

    private const string ScrubSql =
        """
        UPDATE f SET version = @last + id, name = '', content_type = 'application/octet-stream', sha256 = @sha256, taken_at = NULL,
            path = NULL, content_tag = NULL, content_tag_key = NULL
        FROM files AS f WITH (FORCESEEK) WHERE user_id = @user_id AND erased_at IS NOT NULL AND encryption_key IS NULL
          AND (name <> '' OR path IS NOT NULL)
        """;

    private const string IdUsedSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND public_id = @public_id";

    private const string ContentInUseSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND storage_key = @storage_key";

    private const string AddSql =
        """
        INSERT INTO files (
            user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at, taken_at, path,
            group_id, content_tag, content_tag_key, encryption_key, edit_of, version)
        VALUES (
            @user_id, @public_id, @storage_key, @name, @content_type, @size_bytes, @sha256, @created_at, @taken_at,
            @path, @group_id, @content_tag, @content_tag_key, @encryption_key, @edit_of, @version)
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

    public Task<FileChanges> ListChangesAsync(
        long userId, long after, int limit, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                // Under the user's lock, so that the files, the count and the last version agree. Only reads.
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await LockUserAsync(connection, transaction, userId, cancellationToken);
                string listId;
                await using (var read = connection.CreateCommand(ListIdSql, transaction, ("user_id", userId)))
                {
                    listId = (string)(await read.ExecuteScalarAsync(cancellationToken))!;
                }

                var last = await LastVersionAsync(connection, transaction, userId, cancellationToken);
                var live = await ScalarAsync(
                    connection, LiveCountSql, transaction, cancellationToken, ("user_id", userId));
                await using var command = connection.CreateCommand(
                    ChangesSql, transaction, ("user_id", userId), ("after", after), ("limit", limit));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return new FileChanges(listId, last, live, await ReadFilesAsync(reader, cancellationToken));
            },
            cancellationToken);

    public Task TouchDeletedAsync(long userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, TouchDeletedSql, cancellationToken);

    public async Task<bool> MarkDeletedAsync(
        long userId, Guid publicId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            userId,
            MarkDeletedSql,
            cancellationToken,
            ("public_id", ToText(publicId)),
            ("deleted_at", deletedAt)) == 1;

    public async Task<bool> RestoreAsync(
        long userId, Guid publicId, CancellationToken cancellationToken = default) =>
        await ChangeAsync(userId, RestoreSql, cancellationToken, ("public_id", ToText(publicId))) == 1;

    public async Task<bool> MarkErasedAsync(
        long userId, Guid publicId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            userId,
            MarkErasedSql,
            cancellationToken,
            ("public_id", ToText(publicId)),
            ("erased_at", erasedAt)) == 1;

    public Task MarkExpiredErasedAsync(
        long userId,
        DateTimeOffset deletedBefore,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(
            userId,
            MarkExpiredErasedSql,
            cancellationToken,
            ("deleted_before", deletedBefore),
            ("erased_at", erasedAt));

    public async Task MarkAllErasedAsync(
        long userId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default)
    {
        await ChangeAsync(userId, MarkAllDeletedSql, cancellationToken, ("erased_at", erasedAt));
        await ChangeAsync(userId, MarkAllErasedSql, cancellationToken, ("erased_at", erasedAt));
    }

    public Task<IReadOnlyList<UserUsage>> GetUsageAsync(CancellationToken cancellationToken = default) =>
        dataSource.RunAsync<IReadOnlyList<UserUsage>>(
            async connection =>
            {
                await using var command = connection.CreateCommand(UsageSql, null);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var usage = new List<UserUsage>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    usage.Add(new UserUsage(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
                }

                return usage;
            },
            cancellationToken);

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
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : Guid.ParseExact(reader.GetString(2), "D")));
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
                await using (var read = connection.CreateCommand(KeySql, transaction, ("user_id", userId)))
                {
                    var key = await read.ExecuteScalarAsync(cancellationToken) as string;
                    if (key != file.EncryptionKey)
                    {
                        return file.EncryptionKey is null
                            ? AddFileOutcome.EncryptionRequired
                            : AddFileOutcome.WrongKey;
                    }
                }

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

                var last = await LastVersionAsync(connection, transaction, userId, cancellationToken);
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
                    ("group_id", OrNull(file.GroupId is { } group ? ToText(group) : null)),
                    ("content_tag", OrNull(file.ContentTag)),
                    ("content_tag_key", OrNull(file.ContentTagKey)),
                    ("encryption_key", OrNull(file.EncryptionKey)),
                    ("edit_of", OrNull(file.EditOf is { } original ? ToText(original) : null)),
                    ("version", last + 1));
                await add.ExecuteNonQueryAsync(cancellationToken);
                if (file.EditOf is { } edited)
                {
                    await using var replace = connection.CreateCommand(
                        ReplaceEditSql,
                        transaction,
                        ("user_id", userId),
                        ("last", last + 1),
                        ("edit_of", ToText(edited)),
                        ("public_id", ToText(file.PublicId)),
                        ("deleted_at", file.CreatedAt));
                    await replace.ExecuteNonQueryAsync(cancellationToken);
                }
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

    public async Task<IReadOnlyList<FileRecord>> ListAllAsync(
        long userId, CancellationToken cancellationToken = default) =>
        await QueryAsync(AllSql, cancellationToken, ("user_id", userId));

    public async Task<bool> SwitchContentAsync(
        long userId, FileRecord file, string expectedPath, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            userId,
            SwitchSql,
            cancellationToken,
            ("public_id", ToText(file.PublicId)),
            ("name", file.Name),
            ("content_type", file.ContentType),
            ("size_bytes", file.SizeBytes),
            ("sha256", Convert.ToHexStringLower(file.Sha256)),
            ("taken_at", OrNull(file.TakenAt?.ToString(TakenAtFormat, CultureInfo.InvariantCulture))),
            ("path", OrNull(file.Path)),
            ("content_tag", OrNull(file.ContentTag)),
            ("content_tag_key", OrNull(file.ContentTagKey)),
            ("encryption_key", OrNull(file.EncryptionKey)),
            ("expected_path", expectedPath)) == 1;

    public async Task<bool> SetThumbnailAsync(
        long userId,
        Guid publicId,
        ThumbnailDetails thumbnail,
        Guid? expectedId,
        CancellationToken cancellationToken = default)
    {
        var parameters = new List<(string Name, object Value)>
        {
            ("public_id", ToText(publicId)),
            ("thumbnail_id", ToText(thumbnail.Id)),
            ("key", OrNull(thumbnail.Key)),
            ("code", OrNull(thumbnail.Code)),
            ("payload", OrNull(thumbnail.PayloadSha256 is { } hash ? Convert.ToHexStringLower(hash) : null)),
        };
        if (expectedId is { } expected)
        {
            parameters.Add(("expected", ToText(expected)));
        }

        var sql = expectedId is null ? FirstThumbnailSql : NextThumbnailSql;
        return await ChangeAsync(userId, sql, cancellationToken, [.. parameters]) == 1;
    }

    public async Task<bool> ClearThumbnailAsync(
        long userId, Guid publicId, Guid expectedId, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            userId,
            ClearThumbnailSql,
            cancellationToken,
            ("public_id", ToText(publicId)),
            ("expected", ToText(expectedId))) == 1;

    public async Task<bool> SetThumbnailCodeAsync(
        long userId,
        Guid publicId,
        byte[] payloadSha256,
        string code,
        CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            userId,
            ThumbnailCodeSql,
            cancellationToken,
            ("public_id", ToText(publicId)),
            ("payload", Convert.ToHexStringLower(payloadSha256)),
            ("code", code)) == 1;

    public Task SetContentTagAsync(
        long userId,
        Guid publicId,
        string contentTag,
        string publicKey,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(
            userId,
            ContentTagSql,
            cancellationToken,
            ("public_id", ToText(publicId)),
            ("content_tag", contentTag),
            ("key", publicKey));

    public Task ClearReplacedAsync(long userId, Guid publicId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ClearReplacedSql, cancellationToken, ("public_id", ToText(publicId)));

    public Task ScrubErasedAsync(long userId, CancellationToken cancellationToken = default) =>
        ChangeAsync(userId, ScrubSql, cancellationToken, ("sha256", new string('0', 64)));

    private static string ToText(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static object OrNull(string? value) => (object?)value ?? DBNull.Value;

    private static string? Text(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetString(column);

    private static Guid? Id(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : Guid.ParseExact(reader.GetString(column), "D");

    private static async Task<long> LockUserAsync(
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

    /// <summary>
    /// Changes rows of one user's files, holding the user's lock so that each gets a version above all earlier ones.
    /// Returns the number of rows changed.
    /// </summary>
    private Task<int> ChangeAsync(
        long userId,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await LockUserAsync(connection, transaction, userId, cancellationToken);
                var last = await LastVersionAsync(connection, transaction, userId, cancellationToken);
                await using var command = connection.CreateCommand(
                    sql, transaction, [("user_id", userId), ("last", last), .. parameters]);
                var changed = await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return changed;
            },
            cancellationToken);

    private static Task<long> LastVersionAsync(
        DbConnection connection, DbTransaction transaction, long userId, CancellationToken cancellationToken) =>
        ScalarAsync(connection, LastVersionSql, transaction, cancellationToken, ("user_id", userId));

    private Task<List<FileRecord>> QueryAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return await ReadFilesAsync(reader, cancellationToken);
            },
            cancellationToken);

    private static string EscapeLike(string text) =>
        text.Replace("!", "!!", StringComparison.Ordinal)
            .Replace("%", "!%", StringComparison.Ordinal)
            .Replace("_", "!_", StringComparison.Ordinal)
            .Replace("[", "![", StringComparison.Ordinal);

    private static async Task<List<FileRecord>> ReadFilesAsync(
        DbDataReader reader, CancellationToken cancellationToken)
    {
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
                Text(reader, 7) is { } taken
                    ? DateTimeOffset.ParseExact(taken, TakenAtFormat, CultureInfo.InvariantCulture)
                    : null,
                Text(reader, 8),
                Id(reader, 9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
                Text(reader, 12),
                Text(reader, 13),
                Text(reader, 14),
                Id(reader, 15),
                Id(reader, 16) is { } thumbnail
                    ? new ThumbnailDetails(
                        thumbnail,
                        Text(reader, 17),
                        Text(reader, 18),
                        Text(reader, 19) is { } payload ? Convert.FromHexString(payload) : null)
                    : null,
                Text(reader, 20),
                Id(reader, 21),
                reader.GetInt64(22)));
        }

        return files;
    }
}
