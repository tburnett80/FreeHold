using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>Contacts and calendar entries on SQL Server.</summary>
public sealed class SqlServerRecordAccessor(DbDataSource dataSource) : IRecordAccessor
{
    private const string SelectRecords =
        "SELECT kind, public_id, version, edited_at, content_edited_at, content_id, size_bytes, encryption_key, code, "
        + "delete_code, payload_sha256, deleted_at, erased_at, replaced_content_id FROM records";

    private const string SelectVersions =
        "SELECT public_id, kind, record_id, edited_at, replaced_at, content_id, size_bytes, encryption_key, code, "
        + "payload_sha256, erased_at, replaced_content_id FROM record_versions";

    private const string ChangesSql =
        $"""
        {SelectRecords}
        WHERE user_id = @user_id AND kind = @kind AND version > @after
        ORDER BY version OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY
        """;

    private const string FindSql =
        $"{SelectRecords} WHERE user_id = @user_id AND kind = @kind AND public_id = @public_id";

    private const string AllSql = $"{SelectRecords} WHERE user_id = @user_id ORDER BY id";

    private const string AllVersionsSql = $"{SelectVersions} WHERE user_id = @user_id ORDER BY id";

    private const string LockUserSql = "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id";

    private const string KeySql = "SELECT public_key FROM users WHERE id = @user_id";

    private const string ListSql =
        """
        SELECT list_id, (SELECT CAST(COALESCE(MAX(version), 0) AS BIGINT) FROM records WHERE user_id = @user_id)
        FROM users WHERE id = @user_id
        """;

    private const string NextVersionSql =
        "SELECT CAST(COALESCE(MAX(version), 0) + 1 AS BIGINT) FROM records WHERE user_id = @user_id";

    private const string UsedBytesSql =
        """
        SELECT CAST(
            (SELECT COALESCE(SUM(size_bytes), 0) FROM files WHERE user_id = @user_id AND erased_at IS NULL)
            + (SELECT COALESCE(SUM(size_bytes), 0) FROM records WHERE user_id = @user_id AND erased_at IS NULL)
            + (SELECT COALESCE(SUM(size_bytes), 0) FROM record_versions WHERE user_id = @user_id AND erased_at IS NULL)
            AS BIGINT)
        """;

    private const string AddSql =
        """
        INSERT INTO records (
            user_id, kind, public_id, version, edited_at, content_edited_at, content_id, size_bytes, encryption_key,
            code, delete_code, payload_sha256, deleted_at)
        VALUES (
            @user_id, @kind, @public_id, @version, @edited_at, @content_edited_at, @content_id, @size_bytes,
            @encryption_key, @code, @delete_code, @payload_sha256, @deleted_at)
        """;

    private const string ChangeSql =
        """
        UPDATE records SET version = @version, edited_at = @edited_at, content_edited_at = @content_edited_at,
            content_id = @content_id, size_bytes = @size_bytes, encryption_key = @encryption_key, code = @code,
            delete_code = @delete_code, payload_sha256 = @payload_sha256, deleted_at = @deleted_at, erased_at = NULL,
            replaced_content_id = @replaced_content_id
        WHERE user_id = @user_id AND kind = @kind AND public_id = @public_id
        """;

    private const string UpdateSql =
        """
        UPDATE records SET content_id = @content_id, size_bytes = @size_bytes, encryption_key = @encryption_key,
            code = @code, delete_code = @delete_code, payload_sha256 = @payload_sha256,
            replaced_content_id = @replaced_content_id
        WHERE user_id = @user_id AND kind = @kind AND public_id = @public_id AND content_id = @expected
          AND erased_at IS NULL AND replaced_content_id IS NULL
        """;

    private const string AddVersionSql =
        """
        INSERT INTO record_versions (
            user_id, public_id, kind, record_id, edited_at, replaced_at, content_id, size_bytes, encryption_key, code,
            payload_sha256)
        VALUES (
            @user_id, @public_id, @kind, @record_id, @edited_at, @replaced_at, @content_id, @size_bytes,
            @encryption_key, @code, @payload_sha256)
        """;

    private const string UpdateVersionSql =
        """
        UPDATE record_versions SET content_id = @content_id, size_bytes = @size_bytes,
            encryption_key = @encryption_key, code = @code, payload_sha256 = @payload_sha256,
            replaced_content_id = @replaced_content_id
        WHERE user_id = @user_id AND public_id = @public_id AND content_id = @expected AND erased_at IS NULL
          AND replaced_content_id IS NULL
        """;

    // Erasing notes the content as replaced, so that it is deleted like any old copy.
    private const string EraseSql =
        "UPDATE records SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id "
        + "WHERE user_id = @user_id AND kind = @kind AND public_id = @public_id AND deleted_at IS NOT NULL "
        + "AND erased_at IS NULL";

    private const string EraseVersionSql =
        "UPDATE record_versions SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id "
        + "WHERE user_id = @user_id AND kind = @kind AND public_id = @public_id AND erased_at IS NULL";

    private const string EraseExpiredSql =
        "UPDATE records SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id "
        + "WHERE user_id = @user_id AND deleted_at <= @deleted_before AND erased_at IS NULL";

    private const string EraseExpiredVersionsSql =
        "UPDATE record_versions SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id "
        + "WHERE user_id = @user_id AND replaced_at <= @deleted_before AND erased_at IS NULL";

    private const string EraseAllSql =
        "UPDATE records SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id, "
        + "deleted_at = COALESCE(deleted_at, @erased_at) WHERE user_id = @user_id AND erased_at IS NULL";

    private const string EraseAllVersionsSql =
        "UPDATE record_versions SET size_bytes = 0, erased_at = @erased_at, replaced_content_id = content_id "
        + "WHERE user_id = @user_id AND erased_at IS NULL";

    private const string ClearSql =
        "UPDATE records SET replaced_content_id = NULL "
        + "WHERE user_id = @user_id AND replaced_content_id = @content_id";

    private const string ClearVersionSql =
        "UPDATE record_versions SET replaced_content_id = NULL "
        + "WHERE user_id = @user_id AND replaced_content_id = @content_id";

    public async Task<RecordList> GetListAsync(long userId, CancellationToken cancellationToken = default) =>
        (await QueryAsync(
            ListSql,
            reader => new RecordList(reader.GetString(0), reader.GetInt64(1)),
            cancellationToken,
            ("user_id", userId)))[0];

    public async Task<IReadOnlyList<RecordRow>> ListChangesAsync(
        long userId, string kind, long afterVersion, int limit, CancellationToken cancellationToken = default) =>
        await QueryAsync(
            ChangesSql,
            Read,
            cancellationToken,
            ("user_id", userId),
            ("kind", kind),
            ("after", afterVersion),
            ("limit", limit));

    public async Task<RecordRow?> FindAsync(
        long userId, string kind, Guid id, CancellationToken cancellationToken = default) =>
        (await QueryAsync(
            FindSql, Read, cancellationToken, ("user_id", userId), ("kind", kind), ("public_id", ToText(id))))
        .SingleOrDefault();

    public async Task<IReadOnlyList<RecordRow>> ListAllAsync(
        long userId, CancellationToken cancellationToken = default) =>
        await QueryAsync(AllSql, Read, cancellationToken, ("user_id", userId));

    public async Task<IReadOnlyList<RecordVersionRow>> ListVersionsAsync(
        long userId, CancellationToken cancellationToken = default) =>
        await QueryAsync(AllVersionsSql, ReadVersion, cancellationToken, ("user_id", userId));

    public Task<RecordSaveResult> SaveAsync(
        long userId,
        RecordRow record,
        long? expectedVersion,
        RecordVersionRow? keep,
        long userLimitBytes,
        CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                // Disposing without a commit rolls back.
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var lockUser = connection.CreateCommand(LockUserSql, transaction, ("user_id", userId)))
                {
                    await lockUser.ExecuteScalarAsync(cancellationToken);
                }

                await using (var read = connection.CreateCommand(KeySql, transaction, ("user_id", userId)))
                {
                    // A delete leaves the content as it is, on whatever key it has.
                    var key = await read.ExecuteScalarAsync(cancellationToken) as string;
                    if (record.DeletedAt is null && key != record.EncryptionKey)
                    {
                        return new RecordSaveResult(RecordSaveOutcome.WrongKey);
                    }
                }

                RecordRow? existing = null;
                await using (var find = connection.CreateCommand(
                    FindSql,
                    transaction,
                    ("user_id", userId),
                    ("kind", record.Kind),
                    ("public_id", ToText(record.Id))))
                {
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        existing = Read(reader);
                    }
                }

                if (existing?.Version != expectedVersion || existing?.ReplacedContentId is not null)
                {
                    return new RecordSaveResult(RecordSaveOutcome.Changed);
                }

                // Never refused when it takes no more room than before, so that deleting always works.
                var held = existing is { ErasedAt: null } ? existing.SizeBytes : 0;
                var added = record.SizeBytes - (keep is null ? held : 0);
                if (added > 0 && added > userLimitBytes
                    - await ScalarAsync(connection, UsedBytesSql, transaction, cancellationToken, ("user_id", userId)))
                {
                    return new RecordSaveResult(RecordSaveOutcome.LimitReached);
                }

                var version = await ScalarAsync(
                    connection, NextVersionSql, transaction, cancellationToken, ("user_id", userId));
                var replaced = keep is null && existing is { ErasedAt: null } && existing.ContentId != record.ContentId
                    ? existing.ContentId
                    : (Guid?)null;
                var parameters = Parameters(userId, record);
                parameters.Add(("version", version));
                parameters.Add(("edited_at", record.EditedAt.ToUniversalTime()));
                parameters.Add(("content_edited_at", record.ContentEditedAt.ToUniversalTime()));
                parameters.Add(("deleted_at", OrNull(record.DeletedAt?.ToUniversalTime())));
                if (existing is not null)
                {
                    parameters.Add(("replaced_content_id", OrNull(replaced is { } old ? ToText(old) : null)));
                }

                await using (var write = connection.CreateCommand(
                    existing is null ? AddSql : ChangeSql, transaction, [.. parameters]))
                {
                    await write.ExecuteNonQueryAsync(cancellationToken);
                }

                if (keep is not null)
                {
                    await using var add = connection.CreateCommand(
                        AddVersionSql,
                        transaction,
                        ("user_id", userId),
                        ("public_id", ToText(keep.EntryId)),
                        ("kind", keep.Kind),
                        ("record_id", ToText(keep.RecordId)),
                        ("edited_at", keep.EditedAt.ToUniversalTime()),
                        ("replaced_at", keep.ReplacedAt.ToUniversalTime()),
                        ("content_id", ToText(keep.ContentId)),
                        ("size_bytes", keep.SizeBytes),
                        ("encryption_key", OrNull(keep.EncryptionKey)),
                        ("code", OrNull(keep.Code)),
                        ("payload_sha256", Hex(keep.PayloadSha256)));
                    await add.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                return new RecordSaveResult(RecordSaveOutcome.Saved, version);
            },
            cancellationToken);

    public async Task<bool> UpdateAsync(
        long userId, RecordRow record, Guid expectedContentId, CancellationToken cancellationToken = default)
    {
        var parameters = Parameters(userId, record);
        parameters.Add(("expected", ToText(expectedContentId)));
        parameters.Add((
            "replaced_content_id",
            OrNull(record.ContentId == expectedContentId ? null : ToText(expectedContentId))));
        return await ChangeAsync(UpdateSql, cancellationToken, [.. parameters]) == 1;
    }

    public async Task<bool> UpdateVersionAsync(
        long userId, RecordVersionRow version, Guid expectedContentId, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            UpdateVersionSql,
            cancellationToken,
            ("user_id", userId),
            ("public_id", ToText(version.EntryId)),
            ("content_id", ToText(version.ContentId)),
            ("size_bytes", version.SizeBytes),
            ("encryption_key", OrNull(version.EncryptionKey)),
            ("code", OrNull(version.Code)),
            ("payload_sha256", Hex(version.PayloadSha256)),
            ("expected", ToText(expectedContentId)),
            ("replaced_content_id",
                OrNull(version.ContentId == expectedContentId ? null : ToText(expectedContentId)))) == 1;

    public async Task<bool> EraseAsync(
        long userId, string kind, Guid id, DateTimeOffset erasedAt, CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            EraseSql,
            cancellationToken,
            ("user_id", userId),
            ("kind", kind),
            ("public_id", ToText(id)),
            ("erased_at", erasedAt)) == 1;

    public async Task<bool> EraseVersionAsync(
        long userId,
        string kind,
        Guid entryId,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            EraseVersionSql,
            cancellationToken,
            ("user_id", userId),
            ("kind", kind),
            ("public_id", ToText(entryId)),
            ("erased_at", erasedAt)) == 1;

    public async Task EraseExpiredAsync(
        long userId,
        DateTimeOffset deletedBefore,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken = default)
    {
        foreach (var sql in new[] { EraseExpiredSql, EraseExpiredVersionsSql })
        {
            await ChangeAsync(
                sql,
                cancellationToken,
                ("user_id", userId),
                ("deleted_before", deletedBefore),
                ("erased_at", erasedAt));
        }
    }

    public async Task EraseAllAsync(
        long userId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default)
    {
        foreach (var sql in new[] { EraseAllSql, EraseAllVersionsSql })
        {
            await ChangeAsync(sql, cancellationToken, ("user_id", userId), ("erased_at", erasedAt));
        }
    }

    public async Task ClearReplacedAsync(long userId, Guid contentId, CancellationToken cancellationToken = default)
    {
        foreach (var sql in new[] { ClearSql, ClearVersionSql })
        {
            await ChangeAsync(sql, cancellationToken, ("user_id", userId), ("content_id", ToText(contentId)));
        }
    }

    private static List<(string Name, object Value)> Parameters(long userId, RecordRow record) =>
    [
        ("user_id", userId),
        ("kind", record.Kind),
        ("public_id", ToText(record.Id)),
        ("content_id", ToText(record.ContentId)),
        ("size_bytes", record.SizeBytes),
        ("encryption_key", OrNull(record.EncryptionKey)),
        ("code", OrNull(record.Code)),
        ("delete_code", OrNull(record.DeleteCode)),
        ("payload_sha256", Hex(record.PayloadSha256)),
    ];

    private static string ToText(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static object OrNull(object? value) => value ?? DBNull.Value;

    private static object Hex(byte[]? hash) => hash is null ? DBNull.Value : Convert.ToHexStringLower(hash);

    private Task<int> ChangeAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                return await command.ExecuteNonQueryAsync(cancellationToken);
            },
            cancellationToken);

    private Task<List<T>> QueryAsync<T>(
        string sql,
        Func<DbDataReader, T> read,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var rows = new List<T>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add(read(reader));
                }

                return rows;
            },
            cancellationToken);

    private static async Task<long> ScalarAsync(
        DbConnection connection,
        string sql,
        DbTransaction transaction,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand(sql, transaction, parameters);
        return await command.ExecuteScalarAsync(cancellationToken) is long value
            ? value
            : throw new InvalidOperationException("The database returned no value where one was expected.");
    }

    private static string? Text(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetString(column);

    private static byte[]? Bytes(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : Convert.FromHexString(reader.GetString(column));

    private static DateTimeOffset? Time(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);

    private static Guid? Id(DbDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : Guid.ParseExact(reader.GetString(column), "D");

    private static RecordRow Read(DbDataReader reader) =>
        new(
            reader.GetString(0),
            Guid.ParseExact(reader.GetString(1), "D"),
            reader.GetInt64(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            Guid.ParseExact(reader.GetString(5), "D"),
            reader.GetInt64(6),
            Text(reader, 7),
            Text(reader, 8),
            Text(reader, 9),
            Bytes(reader, 10),
            Time(reader, 11),
            Time(reader, 12),
            Id(reader, 13));

    private static RecordVersionRow ReadVersion(DbDataReader reader) =>
        new(
            Guid.ParseExact(reader.GetString(0), "D"),
            reader.GetString(1),
            Guid.ParseExact(reader.GetString(2), "D"),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            Guid.ParseExact(reader.GetString(5), "D"),
            reader.GetInt64(6),
            Text(reader, 7),
            Text(reader, 8),
            Bytes(reader, 9),
            Time(reader, 10),
            Id(reader, 11));
}
