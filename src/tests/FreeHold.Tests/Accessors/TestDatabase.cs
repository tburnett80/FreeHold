using System.Data.Common;
using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.SqlServer;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace FreeHold.Tests.Accessors;

/// <summary>
/// The database chosen by scripts/test.sh and started by compose.test.yaml, used with the server's own limited account.
/// </summary>
internal static class TestDatabase
{
    private const string ConnectionVariable = "FREEHOLD_TEST_DATABASE";
    private const string ProviderVariable = "FREEHOLD_TEST_DATABASE_PROVIDER";

    /// <summary>Marks the test as skipped when no database is available.</summary>
    public static string ConnectionString =>
        Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } value
            ? value
            : throw new AssertInconclusiveException($"{ConnectionVariable} is not set. Start compose.test.yaml first.");

    public static DatabaseProvider Provider =>
        Enum.Parse<DatabaseProvider>(
            Environment.GetEnvironmentVariable(ProviderVariable) ?? nameof(DatabaseProvider.PostgreSql));

    public static DbDataSource CreateDataSource()
    {
        DbProviderFactory driver = Provider == DatabaseProvider.SqlServer
            ? SqlClientFactory.Instance
            : NpgsqlFactory.Instance;
        return driver.CreateDataSource(ConnectionString);
    }

    /// <summary>Locks a user's row the way the accessor under test does.</summary>
    public static string LockUserSql => Provider == DatabaseProvider.SqlServer
        ? "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id"
        : "SELECT id FROM users WHERE id = @user_id FOR UPDATE";

    public static IUserAccessor CreateUserAccessor(DbDataSource database) => Provider == DatabaseProvider.SqlServer
        ? new SqlServerUserAccessor(database, TimeProvider.System)
        : new PostgresUserAccessor(database, TimeProvider.System);

    public static IFileIndexAccessor CreateFileIndexAccessor(DbDataSource database) =>
        Provider == DatabaseProvider.SqlServer
            ? new SqlServerFileIndexAccessor(database)
            : new PostgresFileIndexAccessor(database);

    /// <summary>Whether the database refused a statement because the account lacks the right.</summary>
    public static bool IsPermissionDenied(DbException exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState == PostgresErrorCodes.InsufficientPrivilege,

        // Denied on a table, on a column, to create, to drop
        SqlException sqlServer => sqlServer.Number is 229 or 230 or 262 or 3701,
        _ => false,
    };
}
