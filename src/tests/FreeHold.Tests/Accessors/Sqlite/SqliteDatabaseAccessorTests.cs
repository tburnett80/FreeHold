using FreeHold.Core.Accessors;
using FreeHold.Tests.Api;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace FreeHold.Tests.Accessors.Sqlite;

[TestClass]
[TestCategory("Integration")]
public sealed class SqliteDatabaseAccessorTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("freehold-sqlite-").FullName;

    public required TestContext TestContext { get; set; }

    private string DatabasePath => Path.Combine(_folder, "freehold.db");

    private string ConnectionString => $"Data Source={DatabasePath}";

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task CreateIfMissingAsync_NoFile_CreatesTheTablesInOneFile()
    {
        Assert.IsTrue(await CreateAsync(ConnectionString));

        Assert.AreSequenceEqual(new[] { DatabasePath }, Directory.GetFiles(_folder));
        Assert.AreEqual("files,users", Query(
            "SELECT group_concat(name) FROM (SELECT name FROM sqlite_schema WHERE name IN ('files', 'users') ORDER BY 1)"));
        Assert.AreEqual("wal", Query("PRAGMA journal_mode"));
    }

    [TestMethod]
    public async Task CreateIfMissingAsync_FileExists_LeavesItAsItIs()
    {
        byte[] existing = [1, 2, 3];
        File.WriteAllBytes(DatabasePath, existing);

        Assert.IsFalse(await CreateAsync(ConnectionString));

        Assert.AreSequenceEqual(existing, File.ReadAllBytes(DatabasePath));
    }

    [TestMethod]
    public async Task CreateIfMissingAsync_ManyAtTheSameTime_CreatesOne()
    {
        // One instance, as the server has: the lock belongs to it.
        using var database = TestDatabase.CreateDatabaseAccessor(ConnectionString);

        var created = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => database.CreateIfMissingAsync(TestContext.CancellationToken), TestContext.CancellationToken)));

        Assert.AreEqual(1, created.Count(c => c));
        Assert.AreSequenceEqual(new[] { DatabasePath }, Directory.GetFiles(_folder));
    }

    [TestMethod]
    [DataRow("-wal")]
    [DataRow("-journal")]
    public async Task CreateIfMissingAsync_LogOfALostDatabase_IsKeptAndNothingIsCreated(string suffix)
    {
        File.WriteAllText(DatabasePath + suffix, "changes");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CreateAsync(ConnectionString));

        Assert.AreSequenceEqual(new[] { DatabasePath + suffix }, Directory.GetFiles(_folder));
    }

    [TestMethod]
    [DataRow("Data Source=freehold.db")]
    [DataRow("Data Source=:memory:")]
    [DataRow("")]
    public async Task CreateIfMissingAsync_NotAFullPath_Fails(string connectionString) =>
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CreateAsync(connectionString));

    [TestMethod]
    public async Task CreateIfMissingAsync_FolderIsMissing_FailsWithoutCreatingIt()
    {
        var missing = Path.Combine(_folder, "not-mounted");

        var failure = await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => CreateAsync($"Data Source={Path.Combine(missing, "freehold.db")}"));

        Assert.IsInstanceOfType<SqliteException>(failure.InnerException);
        Assert.IsFalse(Directory.Exists(missing));
    }

    [TestMethod]
    public void Server_Starting_CreatesTheDatabaseThroughOneSharedAccessor()
    {
        using var server = new TestServer { DatabaseConnection = ConnectionString };

        using var client = server.CreateClient();

        Assert.IsTrue(File.Exists(DatabasePath));
        using var scope = server.Services.CreateScope();
        Assert.AreSame(
            server.Services.GetRequiredService<IDatabaseFileAccessor>(),
            scope.ServiceProvider.GetRequiredService<IDatabaseFileAccessor>());
    }

    private async Task<bool> CreateAsync(string connectionString)
    {
        using var database = TestDatabase.CreateDatabaseAccessor(connectionString);
        return await database.CreateIfMissingAsync(TestContext.CancellationToken);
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
