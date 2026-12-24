using System.Data.Common;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>Users on SQL Server.</summary>
public sealed class SqlServerUserAccessor(DbDataSource dataSource, TimeProvider timeProvider) : IUserAccessor
{
    private const string FindSql =
        "SELECT id, storage_limit_bytes FROM users WHERE issuer = @issuer AND subject = @subject";

    private const string CreateSql =
        "INSERT INTO users (issuer, subject, created_at) VALUES (@issuer, @subject, @created_at)";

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
                try
                {
                    await create.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (DbException)
                {
                    // Another request may have created the user first. Any other failure is passed on.
                    if (await FindAsync(connection, issuer, subject, cancellationToken) is { } createdElsewhere)
                    {
                        return createdElsewhere;
                    }

                    throw;
                }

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
