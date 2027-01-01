using System.Data.Common;
using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.Sqlite;
using FreeHold.Core.Accessors.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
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

    public static bool IsSqliteAvailable =>
        Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } && Provider == DatabaseProvider.Sqlite;

    public static DbDataSource CreateDataSource()
    {
        var connection = ConnectionString;
        DbProviderFactory driver = Provider switch
        {
            DatabaseProvider.Sqlite => SqliteFactory.Instance,
            DatabaseProvider.SqlServer => SqlClientFactory.Instance,
            _ => NpgsqlFactory.Instance,
        };

        // As the server's setup does.
        if (Provider == DatabaseProvider.Sqlite)
        {
            connection = new SqliteConnectionStringBuilder(connection)
            {
                Mode = SqliteOpenMode.ReadWrite,
                ForeignKeys = true,
            }.ConnectionString;
        }

        return driver.CreateDataSource(connection);
    }

    /// <summary>A SQLite database accessor with the server's own table script.</summary>
    public static SqliteDatabaseAccessor CreateDatabaseAccessor(string connectionString)
    {
        using var script = new StreamReader(
            typeof(Program).Assembly.GetManifestResourceStream("sqlite-schema.sql")!);
        return new SqliteDatabaseAccessor(
            SqliteFactory.Instance,
            new SqliteConnectionStringBuilder(connectionString).DataSource,
            script.ReadToEnd());
    }

    /// <summary>Locks a user's row the way the accessor under test does.</summary>
    public static string LockUserSql => Provider switch
    {
        // Beginning the transaction has already taken SQLite's write lock.
        DatabaseProvider.Sqlite => "SELECT id FROM users WHERE id = @user_id",
        DatabaseProvider.SqlServer => "SELECT id FROM users WITH (UPDLOCK, ROWLOCK) WHERE id = @user_id",
        _ => "SELECT id FROM users WHERE id = @user_id FOR UPDATE",
    };

    public static IUserAccessor CreateUserAccessor(DbDataSource database) => Provider switch
    {
        DatabaseProvider.Sqlite => new SqliteUserAccessor(database, TimeProvider.System),
        DatabaseProvider.SqlServer => new SqlServerUserAccessor(database, TimeProvider.System),
        _ => new PostgresUserAccessor(database, TimeProvider.System),
    };

    public static IFileIndexAccessor CreateFileIndexAccessor(DbDataSource database) => Provider switch
    {
        DatabaseProvider.Sqlite => new SqliteFileIndexAccessor(database),
        DatabaseProvider.SqlServer => new SqlServerFileIndexAccessor(database),
        _ => new PostgresFileIndexAccessor(database),
    };

    /// <summary>Reads only: updates are made by the tests that have databases of their own.</summary>
    public static IDatabaseUpdateAccessor CreateDatabaseUpdateAccessor(DbDataSource database) => Provider switch
    {
        DatabaseProvider.Sqlite => new SqliteDatabaseUpdateAccessor(database, database, ""),
        DatabaseProvider.SqlServer => new SqlServerDatabaseUpdateAccessor(database, database),
        _ => new PostgresDatabaseUpdateAccessor(database, database),
    };

    public static IRecordAccessor CreateRecordAccessor(DbDataSource database) => Provider switch
    {
        DatabaseProvider.Sqlite => new SqliteRecordAccessor(database),
        DatabaseProvider.SqlServer => new SqlServerRecordAccessor(database),
        _ => new PostgresRecordAccessor(database),
    };

    /// <summary>Whether the database refused a statement because the account lacks the right.</summary>
    public static bool IsPermissionDenied(DbException exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState == PostgresErrorCodes.InsufficientPrivilege,

        // Denied on a table, on a column, to create, to drop
        SqlException sqlServer => sqlServer.Number is 229 or 230 or 262 or 3701,
        _ => false,
    };
}
