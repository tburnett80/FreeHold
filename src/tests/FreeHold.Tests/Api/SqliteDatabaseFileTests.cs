using FreeHold.Api.Setup;
using Microsoft.Data.Sqlite;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class SqliteDatabaseFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("freehold-sqlite-").FullName;

    public required TestContext TestContext { get; set; }

    private string DatabasePath => Path.Combine(_folder, "freehold.db");

    private string ConnectionString => $"Data Source={DatabasePath}";

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void CreateIfMissing_NoFile_CreatesTheTablesInOneFile()
    {
        Assert.IsTrue(SqliteDatabaseFile.CreateIfMissing(ConnectionString));

        Assert.AreSequenceEqual(new[] { DatabasePath }, Directory.GetFiles(_folder));
        Assert.AreEqual("files,users", Query(
            "SELECT group_concat(name) FROM (SELECT name FROM sqlite_schema WHERE name IN ('files', 'users') ORDER BY 1)"));
        Assert.AreEqual("wal", Query("PRAGMA journal_mode"));
    }

    [TestMethod]
    public void CreateIfMissing_FileExists_LeavesItAsItIs()
    {
        byte[] existing = [1, 2, 3];
        File.WriteAllBytes(DatabasePath, existing);

        Assert.IsFalse(SqliteDatabaseFile.CreateIfMissing(ConnectionString));

        Assert.AreSequenceEqual(existing, File.ReadAllBytes(DatabasePath));
    }

    [TestMethod]
    public async Task CreateIfMissing_ManyAtTheSameTime_CreatesOne()
    {
        var created = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => SqliteDatabaseFile.CreateIfMissing(ConnectionString), TestContext.CancellationToken)));

        Assert.AreEqual(1, created.Count(c => c));
        Assert.AreSequenceEqual(new[] { DatabasePath }, Directory.GetFiles(_folder));
    }

    [TestMethod]
    [DataRow("-wal")]
    [DataRow("-journal")]
    public void CreateIfMissing_LogOfALostDatabase_IsKeptAndNothingIsCreated(string suffix)
    {
        File.WriteAllText(DatabasePath + suffix, "changes");

        Assert.ThrowsExactly<InvalidOperationException>(
            () => SqliteDatabaseFile.CreateIfMissing(ConnectionString));

        Assert.AreSequenceEqual(new[] { DatabasePath + suffix }, Directory.GetFiles(_folder));
    }

    [TestMethod]
    [DataRow("Data Source=freehold.db")]
    [DataRow("Data Source=:memory:")]
    [DataRow("")]
    public void CreateIfMissing_NotAFullPath_Fails(string connectionString) =>
        Assert.ThrowsExactly<InvalidOperationException>(
            () => SqliteDatabaseFile.CreateIfMissing(connectionString));

    [TestMethod]
    public void CreateIfMissing_FolderIsMissing_FailsWithoutCreatingIt()
    {
        var missing = Path.Combine(_folder, "not-mounted");

        Assert.ThrowsExactly<SqliteException>(
            () => SqliteDatabaseFile.CreateIfMissing($"Data Source={Path.Combine(missing, "freehold.db")}"));

        Assert.IsFalse(Directory.Exists(missing));
    }

    [TestMethod]
    public void Server_Starting_CreatesTheDatabase()
    {
        using var server = new TestServer { DatabaseConnection = ConnectionString };

        using var client = server.CreateClient();

        Assert.IsTrue(File.Exists(DatabasePath));
    }

    private string? Query(string sql)
    {
        using var connection = new SqliteConnection($"{ConnectionString};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }
}
