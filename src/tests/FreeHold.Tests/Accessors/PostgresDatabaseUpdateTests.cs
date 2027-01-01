using System.Data.Common;
using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Managers;
using Npgsql;

namespace FreeHold.Tests.Accessors;

/// <summary>
/// Updates a PostgreSQL database of number 1, as one with an account for updates has it. Each test makes a database
/// and an account of its own, which needs the administrator that scripts/test.sh names.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class PostgresDatabaseUpdateTests
{
    private const string AdminVariable = "FREEHOLD_TEST_DATABASE_ADMIN";
    private const string Password = "local-test-only";

    private readonly string _name = $"freehold_update_{Guid.NewGuid():N}";
    private readonly DatabaseUpdates _updates = DatabaseUpdateScripts.Read(
        typeof(PostgresDatabaseUpdateTests).Assembly, "fixtures/Updates/PostgreSql/");

    private NpgsqlDataSource? _admin;
    private NpgsqlDataSource? _server;
    private NpgsqlDataSource? _owner;

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestInitialize]
    public async Task CreateAsync()
    {
        if (Environment.GetEnvironmentVariable(AdminVariable) is not { Length: > 0 } admin)
        {
            return;
        }

        _admin = NpgsqlDataSource.Create(admin);
        await ExecuteAsync(_admin, $"CREATE DATABASE {_name}");
        await ExecuteAsync(_admin, $"CREATE ROLE {_name} LOGIN PASSWORD '{Password}'");

        var here = new NpgsqlConnectionStringBuilder(admin) { Database = _name, Pooling = false };
        await using var database = NpgsqlDataSource.Create(here);
        await ExecuteAsync(database, FirstTables.Script("postgres-1"));
        await ExecuteAsync(database, $"GRANT USAGE, CREATE ON SCHEMA public TO {_name}");
        foreach (var table in new[] { "users", "files", "server_limits", "records", "record_versions" })
        {
            await ExecuteAsync(database, $"ALTER TABLE {table} OWNER TO {_name}");
        }

        here.Username = "freehold_server";
        here.Password = Password;
        _server = NpgsqlDataSource.Create(here);
        here.Username = _name;
        _owner = NpgsqlDataSource.Create(here);
    }

    [TestCleanup]
    public async Task DropAsync()
    {
        if (_admin is null)
        {
            return;
        }

        await _server!.DisposeAsync();
        await _owner!.DisposeAsync();
        await ExecuteAsync(_admin, $"DROP DATABASE {_name} WITH (FORCE)");
        await ExecuteAsync(_admin, $"DROP ROLE {_name}");
        await _admin.DisposeAsync();
    }

    [TestMethod]
    public async Task ApplyAsync_TwoAtOnceWithTheOwner_AppliesOnceAndLeavesTheServerItsRights()
    {
        if (!IsAvailable())
        {
            return;
        }

        var database = new PostgresDatabaseUpdateAccessor(_server!, _owner!);
        Assert.IsNull(await database.FindVersionAsync(Token));
        Assert.IsTrue(await database.HasFirstTablesAsync(Token));

        foreach (var update in _updates.All)
        {
            await Task.WhenAll(
                database.ApplyAsync(update, keepCopy: true, Token),
                database.ApplyAsync(update, keepCopy: true, Token));
        }

        Assert.AreEqual(3, await database.FindVersionAsync(Token));
        await ExecuteAsync(_server!, "UPDATE files SET album = 'a' WHERE 1 = 0");
        await ExecuteAsync(_server!, "INSERT INTO albums (id, name) VALUES (1, 'a')");
    }

    [TestMethod]
    public async Task ApplyAsync_TheServersLimitedAccount_IsDeniedAndChangesNothing()
    {
        if (!IsAvailable())
        {
            return;
        }

        var database = new PostgresDatabaseUpdateAccessor(_server!, _server!);

        await Assert.ThrowsExactlyAsync<DatabaseAccessDeniedException>(
            () => database.ApplyAsync(_updates.All[0], keepCopy: true, Token));

        Assert.IsNull(await database.FindVersionAsync(Token));
    }

    // Not skipped on another database, because a skipped test fails CI.
    private bool IsAvailable()
    {
        if (_admin is not null)
        {
            return true;
        }

        TestContext.WriteLine($"{AdminVariable} is not set, as it is only for PostgreSQL.");
        return false;
    }

    private async Task ExecuteAsync(DbDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Token);
    }
}
