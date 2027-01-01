using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Sqlite;
using FreeHold.Core.Managers;
using Microsoft.Data.Sqlite;

namespace FreeHold.Tests.Accessors.Sqlite;

[TestClass]
[TestCategory("Integration")]
public sealed class SqliteDatabaseUpdateTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("freehold-update-").FullName;
    private readonly DatabaseUpdates _updates = DatabaseUpdateScripts.Read(
        typeof(SqliteDatabaseUpdateTests).Assembly, "fixtures/Updates/Sqlite/");

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    private string DatabasePath => Path.Combine(_folder, "freehold.db");

    private string Connection => $"Data Source={DatabasePath}";

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task ApplyAsync_DatabaseOfNumber1_KeepsTheRowsAndACopy()
    {
        await FirstTables.CreateSqliteAsync(Connection, Token);
        var database = Accessor(DatabasePath);
        Assert.IsNull(await database.FindVersionAsync(Token));
        Assert.IsTrue(await database.HasFirstTablesAsync(Token));

        await database.ApplyAsync(_updates.All[0], keepCopy: true, Token);
        await database.ApplyAsync(_updates.All[1], keepCopy: false, Token);

        Assert.AreEqual(3, await database.FindVersionAsync(Token));
        Assert.AreEqual("a.jpg", Query(DatabasePath, "SELECT name FROM files WHERE album IS NULL"));

        // The copy is the database as it was.
        var copy = $"{DatabasePath}.before-2.bak";
        Assert.AreEqual("a.jpg", Query(copy, "SELECT name FROM files"));
        Assert.AreEqual(0L, Query(copy, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'schema_updates'"));
        Assert.HasCount(1, Directory.GetFiles(_folder, "*.bak*"));
    }

    [TestMethod]
    public async Task ApplyAsync_TwoAtOnce_AppliesTheUpdateOnce()
    {
        await FirstTables.CreateSqliteAsync(Connection, Token);

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(
            () => Accessor(DatabasePath).ApplyAsync(_updates.All[0], keepCopy: true, Token), Token)));

        Assert.AreEqual(2, await Accessor(DatabasePath).FindVersionAsync(Token));
    }

    [TestMethod]
    public async Task ApplyAsync_StatementFails_LeavesTheDatabaseAsItWas()
    {
        await FirstTables.CreateSqliteAsync(Connection, Token);
        var broken = DatabaseUpdate.Parse(2, "broken", "ALTER TABLE files ADD COLUMN album TEXT;\nDROP TABLE missing;");

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Accessor(DatabasePath).ApplyAsync(broken, keepCopy: true, Token));

        Assert.IsNull(await Accessor(DatabasePath).FindVersionAsync(Token));
        Assert.AreEqual(0L, Query(DatabasePath, "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'album'"));
    }

    [TestMethod]
    public async Task ApplyAsync_RowsLeftReferringToNothing_IsUndone()
    {
        await FirstTables.CreateSqliteAsync(Connection, Token);
        var orphaning = DatabaseUpdate.Parse(2, "orphaning", "DELETE FROM users;");

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Accessor(DatabasePath).ApplyAsync(orphaning, keepCopy: false, Token));

        Assert.AreEqual(1L, Query(DatabasePath, "SELECT COUNT(*) FROM users"));
    }

    [TestMethod]
    [DoNotParallelize] // Fills the small disk that other tests use.
    public async Task ApplyAsync_NoRoomForTheCopy_ChangesNothing()
    {
        if (Environment.GetEnvironmentVariable("FREEHOLD_TEST_SMALL_DISK") is not { Length: > 0 } smallDisk)
        {
            Assert.Inconclusive("FREEHOLD_TEST_SMALL_DISK is not set. Use ./scripts/test.sh.");
            return;
        }

        var folder = Directory.CreateDirectory(Path.Combine(smallDisk, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(folder, "freehold.db");
            await FirstTables.CreateSqliteAsync($"Data Source={path}", Token);

            // Leaves room for the update's own few pages, and not for a copy of the database.
            var spare = new DriveInfo(smallDisk).AvailableFreeSpace - (64 * 1024);
            File.WriteAllBytes(Path.Combine(folder, "filler"), new byte[spare]);

            await Assert.ThrowsExactlyAsync<DataStoreException>(
                () => Accessor(path).ApplyAsync(_updates.All[0], keepCopy: true, Token));

            Assert.IsNull(await Accessor(path).FindVersionAsync(Token));
            Assert.IsEmpty(Directory.GetFiles(folder, "*.bak*"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("ALTER TABLE users DROP COLUMN list_id;")]
    [DataRow("DROP TABLE record_versions;")]
    public async Task HasFirstTablesAsync_EarlierTables_IsFalse(string change)
    {
        await FirstTables.CreateSqliteAsync(Connection, Token);
        Query(DatabasePath, change);

        Assert.IsFalse(await Accessor(DatabasePath).HasFirstTablesAsync(Token));
    }

    [TestMethod]
    public async Task HasFirstTablesAsync_NoTables_IsReportedAsUnreadable()
    {
        File.WriteAllBytes(DatabasePath, []);

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Accessor(DatabasePath).HasFirstTablesAsync(Token));
    }

    [TestMethod]
    public async Task ShippedUpdates_FromNumber1_MatchANewDatabase()
    {
        var shipped = DatabaseUpdateScripts.Read(DatabaseProvider.Sqlite);
        await FirstTables.CreateSqliteAsync(Connection, Token);
        var updated = Accessor(DatabasePath);
        foreach (var update in shipped.All)
        {
            await updated.ApplyAsync(update, keepCopy: false, Token);
        }

        var newPath = Path.Combine(_folder, "new.db");
        using var creator = TestDatabase.CreateDatabaseAccessor($"Data Source={newPath}");
        await creator.CreateIfMissingAsync(Token);

        Assert.AreEqual(shipped.Latest, await Accessor(newPath).FindVersionAsync(Token));

        // The number's table is made by the first update, so there is none before one ships.
        const string Layout = """
            SELECT group_concat(line, char(10)) FROM (
                SELECT t.name || '.' || c.name || ' ' || c.type || ' ' || c."notnull" || ' ' || coalesce(c.dflt_value, '')
                    AS line
                FROM sqlite_master t, pragma_table_info(t.name) c
                WHERE t.type = 'table' AND t.name <> 'schema_updates'
                UNION ALL
                SELECT t.name || ' index ' || i."unique" || ' ' || (SELECT group_concat(name) FROM pragma_index_info(i.name))
                FROM sqlite_master t, pragma_index_list(t.name) i
                WHERE t.type = 'table' AND t.name <> 'schema_updates'
                ORDER BY 1)
            """;
        Assert.AreEqual(Query(newPath, Layout), Query(DatabasePath, Layout));
    }

    [TestMethod]
    public void ShippedUpdates_ForEveryDatabase_HaveTheSameNames()
    {
        var names = Enum.GetValues<DatabaseProvider>()
            .Select(provider => string.Join(',', DatabaseUpdateScripts.Read(provider).All.Select(u => u.Name)));

        Assert.HasCount(1, names.Distinct());
    }

    private static SqliteDatabaseUpdateAccessor Accessor(string path)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite };
        var server = SqliteFactory.Instance.CreateDataSource(builder.ConnectionString + ";Pooling=False");
        builder.ForeignKeys = false;
        builder.Pooling = false;
        builder.DefaultTimeout = 0;
        return new SqliteDatabaseUpdateAccessor(
            server, SqliteFactory.Instance.CreateDataSource(builder.ConnectionString), path);
    }

    private static object? Query(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
