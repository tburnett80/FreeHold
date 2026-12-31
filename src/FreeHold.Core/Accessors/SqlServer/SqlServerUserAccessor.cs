using System.Data.Common;
using System.Globalization;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>Users on SQL Server.</summary>
public sealed class SqlServerUserAccessor(DbDataSource dataSource, TimeProvider timeProvider) : IUserAccessor
{
    private const string SelectUsers =
        "SELECT id, storage_limit_bytes, public_id, status, display_name, email, created_at, status_changed_at, "
        + "file_limit_bytes, deleted_retention_days, public_key, subject, previous_key, encryption_state FROM users";

    private const string FindSql = $"{SelectUsers} WHERE issuer = @issuer AND subject = @subject";

    private const string FindByPublicIdSql = $"{SelectUsers} WHERE public_id = @public_id";

    private const string ListSql = $"{SelectUsers} ORDER BY id";

    private const string CreateSql =
        """
        INSERT INTO users (public_id, issuer, subject, status, created_at, list_id)
        VALUES (@public_id, @issuer, @subject, @status, @created_at, @list_id)
        """;

    private const string ProfileSql = "UPDATE users SET display_name = @name, email = @email WHERE id = @user_id";

    private const string StatusSql =
        "UPDATE users SET status = @status, status_changed_at = @changed_at WHERE id = @user_id";

    private const string LimitsSql =
        "UPDATE users SET storage_limit_bytes = @storage, file_limit_bytes = @file WHERE id = @user_id";

    private const string RetentionSql = "UPDATE users SET deleted_retention_days = @days WHERE id = @user_id";

    private const string LockUserSql = "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id";

    private const string KeySql = "SELECT public_key FROM users WHERE id = @user_id";

    // What has to be encrypted before the account is: files, contacts, events and their kept versions.
    private const string StoredCountSql =
        "SELECT CAST((SELECT COUNT(*) FROM files WHERE user_id = @user_id AND erased_at IS NULL) "
        + "+ (SELECT COUNT(*) FROM records WHERE user_id = @user_id AND erased_at IS NULL) "
        + "+ (SELECT COUNT(*) FROM record_versions WHERE user_id = @user_id AND erased_at IS NULL) AS BIGINT)";

    private const string MissingTagsSql =
        "SELECT CAST(COUNT(*) AS BIGINT) FROM files WHERE user_id = @user_id AND erased_at IS NULL "
        + "AND (content_tag_key IS NULL OR content_tag_key <> @public_key)";

    private const string TurnOnSql =
        "UPDATE users SET public_key = @public_key, encryption_state = @state WHERE id = @user_id";

    private const string EncryptionSql =
        "UPDATE users SET public_key = @public_key, previous_key = @previous_key, encryption_state = @state "
        + "WHERE id = @user_id AND encryption_state = @expected";

    private const string ServerLimitsSql =
        "SELECT storage_limit_bytes, file_limit_bytes FROM server_limits WHERE id = 1";

    private const string UpdateServerLimitsSql =
        "UPDATE server_limits SET storage_limit_bytes = @storage, file_limit_bytes = @file WHERE id = 1";

    private const string AddServerLimitsSql =
        "INSERT INTO server_limits (id, storage_limit_bytes, file_limit_bytes) VALUES (1, @storage, @file)";

    public async Task<UserRecord?> FindAsync(
        string issuer, string subject, CancellationToken cancellationToken = default) =>
        (await QueryAsync(FindSql, cancellationToken, ("issuer", issuer), ("subject", subject))).SingleOrDefault();

    public async Task<UserRecord?> FindByPublicIdAsync(
        Guid publicId, CancellationToken cancellationToken = default) =>
        (await QueryAsync(FindByPublicIdSql, cancellationToken, ("public_id", ToText(publicId)))).SingleOrDefault();

    public async Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        await QueryAsync(ListSql, cancellationToken);

    public async Task<UserRecord> GetOrCreateAsync(
        string issuer, string subject, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(issuer, subject, cancellationToken) is { } existing)
        {
            return existing;
        }

        try
        {
            await ChangeAsync(
                CreateSql,
                cancellationToken,
                ("public_id", ToText(Guid.NewGuid())),
                ("issuer", issuer),
                ("subject", subject),
                ("status", ToText(UserStatus.Pending)),
                ("created_at", timeProvider.GetUtcNow()),
            ("list_id", ToText(Guid.NewGuid())));
        }
        catch (DataStoreException)
        {
            // Another request may have created the user first. Any other failure is passed on.
            if (await FindAsync(issuer, subject, cancellationToken) is { } createdElsewhere)
            {
                return createdElsewhere;
            }

            throw;
        }

        return await FindAsync(issuer, subject, cancellationToken)
            ?? throw new InvalidOperationException("The user was not found after being created.");
    }

    public Task SetProfileAsync(
        long userId, string? name, string? email, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            ProfileSql, cancellationToken, ("user_id", userId), ("name", OrNull(name)), ("email", OrNull(email)));

    public Task SetStatusAsync(
        long userId, UserStatus status, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            StatusSql,
            cancellationToken,
            ("user_id", userId),
            ("status", ToText(status)),
            ("changed_at", changedAt));

    public Task SetLimitsAsync(
        long userId, long? storageLimitBytes, long? fileLimitBytes, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            LimitsSql,
            cancellationToken,
            ("user_id", userId),
            ("storage", OrNull(storageLimitBytes)),
            ("file", OrNull(fileLimitBytes)));

    public Task SetDeletedRetentionAsync(long userId, int? days, CancellationToken cancellationToken = default) =>
        ChangeAsync(RetentionSql, cancellationToken, ("user_id", userId), ("days", OrNull(days)));

    public Task<TurnOnResult> TurnOnEncryptionAsync(
        long userId, string publicKey, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                // Held off while a file is being added for this user. Disposing without a commit rolls back.
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using var lockUser = connection.CreateCommand(LockUserSql, transaction, ("user_id", userId));
                await lockUser.ExecuteScalarAsync(cancellationToken);

                await using var read = connection.CreateCommand(KeySql, transaction, ("user_id", userId));
                if (await read.ExecuteScalarAsync(cancellationToken) is string existing)
                {
                    return new TurnOnResult(existing == publicKey ? TurnOnOutcome.Stored : TurnOnOutcome.KeyExists);
                }

                await using var missing = connection.CreateCommand(
                    MissingTagsSql, transaction, ("user_id", userId), ("public_key", publicKey));
                if (await missing.ExecuteScalarAsync(cancellationToken) is long untagged && untagged > 0)
                {
                    return new TurnOnResult(TurnOnOutcome.TagsMissing, untagged);
                }

                await using var count = connection.CreateCommand(StoredCountSql, transaction, ("user_id", userId));
                var stored = await count.ExecuteScalarAsync(cancellationToken) is long items && items > 0;
                var state = stored ? EncryptionState.Converting : EncryptionState.On;

                await using var set = connection.CreateCommand(
                    TurnOnSql,
                    transaction,
                    ("user_id", userId),
                    ("public_key", publicKey),
                    ("state", ToText(state)));
                await set.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new TurnOnResult(stored ? TurnOnOutcome.Converting : TurnOnOutcome.Stored);
            },
            cancellationToken);

    public async Task<bool> SetEncryptionAsync(
        long userId,
        EncryptionState expected,
        EncryptionState state,
        string? publicKey,
        string? previousKey,
        CancellationToken cancellationToken = default) =>
        await ChangeAsync(
            EncryptionSql,
            cancellationToken,
            ("user_id", userId),
            ("expected", ToText(expected)),
            ("state", ToText(state)),
            ("public_key", OrNull(publicKey)),
            ("previous_key", OrNull(previousKey))) == 1;

    public Task<ServerLimits> GetServerLimitsAsync(CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(ServerLimitsSql, null);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken)
                    ? new ServerLimits(
                        reader.IsDBNull(0) ? null : reader.GetInt64(0),
                        reader.IsDBNull(1) ? null : reader.GetInt64(1))
                    : new ServerLimits();
            },
            cancellationToken);

    public async Task SetServerLimitsAsync(ServerLimits limits, CancellationToken cancellationToken = default)
    {
        (string, object)[] values =
            [("storage", OrNull(limits.StorageLimitBytes)), ("file", OrNull(limits.FileLimitBytes))];
        if (await ChangeAsync(UpdateServerLimitsSql, cancellationToken, values) == 0)
        {
            await ChangeAsync(AddServerLimitsSql, cancellationToken, values);
        }
    }

    private static string ToText(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    // Stored in lower case, as the table's check expects.
    private static string ToText(UserStatus status) => status switch
    {
        UserStatus.Approved => "approved",
        UserStatus.Declined => "declined",
        UserStatus.Removed => "removed",
        _ => "pending",
    };

    private static string ToText(EncryptionState state) => state switch
    {
        EncryptionState.Converting => "converting",
        EncryptionState.Signing => "signing",
        EncryptionState.On => "on",
        EncryptionState.Replacing => "replacing",
        EncryptionState.Cancelling => "cancelling",
        _ => "off",
    };

    private static object OrNull(object? value) => value ?? DBNull.Value;

    private Task<int> ChangeAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                return await command.ExecuteNonQueryAsync(cancellationToken);
            },
            cancellationToken);

    private Task<List<UserRecord>> QueryAsync(
        string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters) =>
        dataSource.RunAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand(sql, null, parameters);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var users = new List<UserRecord>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    users.Add(new UserRecord(
                        reader.GetInt64(0),
                        reader.IsDBNull(1) ? null : reader.GetInt64(1),
                        Guid.ParseExact(reader.GetString(2), "D"),
                        Enum.Parse<UserStatus>(reader.GetString(3), ignoreCase: true),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetFieldValue<DateTimeOffset>(6),
                        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                        reader.IsDBNull(8) ? null : reader.GetInt64(8),
                        reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetValue(9), CultureInfo.InvariantCulture),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.GetString(11),
                        reader.IsDBNull(12) ? null : reader.GetString(12),
                        Enum.Parse<EncryptionState>(reader.GetString(13), ignoreCase: true)));
                }

                return users;
            },
            cancellationToken);
}
