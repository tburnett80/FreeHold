using System.Data.Common;

namespace FreeHold.Core.Accessors.Postgres;

/// <summary>Users on PostgreSQL.</summary>
public sealed class PostgresUserAccessor(DbDataSource dataSource, TimeProvider timeProvider) : IUserAccessor
{
    private const string FindSql =
        "SELECT id, storage_limit_bytes FROM users WHERE issuer = @issuer AND subject = @subject";

    // Does nothing when another request created the user first. A failed insert would fill the database's error log.
    private const string CreateSql =
        """
        INSERT INTO users (issuer, subject, created_at) VALUES (@issuer, @subject, @created_at)
        ON CONFLICT (issuer, subject) DO NOTHING
        """;

    public Task<UserRecord?> FindAsync(
        string issuer, string subject, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            connection => FindAsync(connection, issuer, subject, cancellationToken), cancellationToken);

    public Task<UserRecord> GetOrCreateAsync(
        string issuer, string subject, CancellationToken cancellationToken = default) =>
        dataSource.RunAsync(
            async connection =>
            {
                if (await FindAsync(connection, issuer, subject, cancellationToken) is { } existing)
                {
                    return existing;
                }

                await using var create = connection.CreateCommand(
                    CreateSql,
                    null,
                    ("issuer", issuer),
                    ("subject", subject),
                    ("created_at", timeProvider.GetUtcNow()));
                await create.ExecuteNonQueryAsync(cancellationToken);

                return await FindAsync(connection, issuer, subject, cancellationToken)
                    ?? throw new InvalidOperationException("The user was not found after being created.");
            },
            cancellationToken);

    private static async Task<UserRecord?> FindAsync(
        DbConnection connection, string issuer, string subject, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(FindSql, null, ("issuer", issuer), ("subject", subject));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new UserRecord(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1))
            : null;
    }
}
