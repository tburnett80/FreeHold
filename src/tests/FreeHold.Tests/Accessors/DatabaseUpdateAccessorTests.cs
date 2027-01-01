using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.SqlServer;
using Npgsql;

namespace FreeHold.Tests.Accessors;

[TestClass]
[TestCategory("Unit")]
public sealed class DatabaseUpdateAccessorTests
{
    private const string PostgreSql = "PostgreSql";
    private const string SqlServer = "SqlServer";

    private static readonly DatabaseUpdate Update = DatabaseUpdate.Parse(
        2, "albums", "ALTER TABLE files ADD album INTEGER; -- a comment\nGRANT UPDATE (album) ON files TO {server_account};");

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public void Parse_Script_TakesItApartWithoutComments()
    {
        var update = DatabaseUpdate.Parse(2, "x", "-- one;\r\nCREATE TABLE a (\r\n    b INTEGER\r\n);\r\nDROP TABLE c");

        Assert.AreSequenceEqual(
            new[] { "CREATE TABLE a (\r\n    b INTEGER\r\n)", "DROP TABLE c" }, update.Statements);
    }

    [TestMethod]
    [DataRow(PostgreSql, "TO \"serve\"\"r\"")]
    [DataRow(SqlServer, "TO [serve\"r]")]
    public async Task ApplyAsync_AnAccountForUpdates_CreatesTheNumberAndGivesTheServerItsRights(
        string provider, string quoted)
    {
        var server = new FakeDatabase("serve\"r");
        // Who, the lock, no table yet, create, number 1, grant, the number, both statements, the new number.
        var updates = new FakeDatabase("owner", 1, 0L, 1, 1, 1, 1L, 1, 1, 1);

        await Create(provider, server, updates).ApplyAsync(Update, keepCopy: true, Token);

        Assert.AreEqual("COMMIT", updates.Log[^1]);
        Assert.Contains(sql => sql.StartsWith("GRANT SELECT ON schema_updates") && sql.EndsWith(quoted), updates.Log);
        Assert.Contains(sql => sql.StartsWith("GRANT UPDATE (album)") && sql.EndsWith(quoted), updates.Log);
        Assert.AreEqual(2, updates.Parameters[^1]["version"]);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task ApplyAsync_TheServersOwnAccount_GivesNoRights(string provider)
    {
        var server = new FakeDatabase("owner");
        var updates = new FakeDatabase("owner", 1, 0L, 1, 1, 1L, 1, 1);

        await Create(provider, server, updates).ApplyAsync(Update, keepCopy: false, Token);

        Assert.DoesNotContain(sql => sql.StartsWith("GRANT"), updates.Log);
        Assert.AreEqual("COMMIT", updates.Log[^1]);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task ApplyAsync_AlreadyRecorded_ChangesNothing(string provider)
    {
        var updates = new FakeDatabase("owner", 1, 1L, 2L);

        await Create(provider, new FakeDatabase("server"), updates).ApplyAsync(Update, keepCopy: false, Token);

        Assert.AreEqual("ROLLBACK", updates.Log[^1]);
        Assert.DoesNotContain(sql => sql.StartsWith("ALTER"), updates.Log);
    }

    [TestMethod]
    [DataRow(PostgreSql, true)]
    [DataRow(PostgreSql, false)]
    [DataRow(SqlServer, true)]
    [DataRow(SqlServer, false)]
    public async Task ApplyAsync_StatementRefused_SaysWhetherForLackOfRights(string provider, bool denied)
    {
        DbException refusal = (provider, denied) switch
        {
            (PostgreSql, _) => new PostgresException("refused", "ERROR", "ERROR", denied ? "42501" : "42701"),
            _ => new Refusal("refused", denied ? "1088" : "2705"),
        };
        var updates = new FakeDatabase("owner", 1, 1L, 1L, refusal);
        var accessor = Create(provider, new FakeDatabase("server"), updates);

        var failure = await Assert.ThrowsAsync<Exception>(() => accessor.ApplyAsync(Update, keepCopy: false, Token));

        Assert.AreEqual(denied ? typeof(DatabaseAccessDeniedException) : typeof(DataStoreException), failure.GetType());
        Assert.AreEqual("ROLLBACK", updates.Log[^1]);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task ApplyAsync_ServerCannotBeAsked_Fails(string provider)
    {
        var accessor = Create(
            provider, new FakeDatabase(new Refusal("refused", "1")), new FakeDatabase());

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => accessor.ApplyAsync(Update, keepCopy: false, Token));
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task FindVersionAsync_ByWhatIsThere_GivesTheNumberOrNone(string provider)
    {
        var database = new FakeDatabase(3, DBNull.Value, Missing(provider, column: false));
        var accessor = Create(provider, database, database);

        Assert.AreEqual(3, await accessor.FindVersionAsync(Token));
        Assert.IsNull(await accessor.FindVersionAsync(Token));
        Assert.IsNull(await accessor.FindVersionAsync(Token));
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task FindVersionAsync_OtherFailure_IsReported(string provider)
    {
        var database = new FakeDatabase(new Refusal("refused", "1"));

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Create(provider, database, database).FindVersionAsync(Token));
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task HasFirstTablesAsync_ByWhatIsThere_SaysSo(string provider)
    {
        var database = new FakeDatabase(
            0, 0, 0, 0, 0, // All five tables.
            Missing(provider, column: true), // A column of files.
            0, Missing(provider, column: false)); // A later table.
        var accessor = Create(provider, database, database);

        Assert.IsTrue(await accessor.HasFirstTablesAsync(Token));
        Assert.IsFalse(await accessor.HasFirstTablesAsync(Token));
        Assert.IsFalse(await accessor.HasFirstTablesAsync(Token));
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    public async Task HasFirstTablesAsync_OtherFailure_IsReported(string provider)
    {
        var database = new FakeDatabase(new Refusal("refused", "1"), 0, new Refusal("refused", "1"));
        var accessor = Create(provider, database, database);

        await Assert.ThrowsExactlyAsync<DataStoreException>(() => accessor.HasFirstTablesAsync(Token));
        await Assert.ThrowsExactlyAsync<DataStoreException>(() => accessor.HasFirstTablesAsync(Token));
    }

    private static IDatabaseUpdateAccessor Create(string provider, DbDataSource server, DbDataSource updates) =>
        provider == PostgreSql
            ? new PostgresDatabaseUpdateAccessor(server, updates)
            : new SqlServerDatabaseUpdateAccessor(server, updates);

    private static DbException Missing(string provider, bool column) => provider == PostgreSql
        ? new PostgresException("missing", "ERROR", "ERROR", column ? "42703" : "42P01")
        : new Refusal(column ? "Invalid column name 'x'." : "Invalid object name 'x'.", "0");

    /// <summary>An error as SQL Server's driver reports one.</summary>
    private sealed class Refusal : DbException
    {
        public Refusal(string message, string number)
            : base(message) => Data["HelpLink.EvtID"] = number;
    }
}
