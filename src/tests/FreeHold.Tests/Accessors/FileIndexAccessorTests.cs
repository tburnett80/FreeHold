using System.Data.Common;
using FreeHold.Core.Accessors;
using Npgsql;

namespace FreeHold.Tests.Accessors;

/// <summary>What every database's file index must do. Each database has a class below that runs these tests.</summary>
public abstract class FileIndexAccessorTests
{
    protected const long UserId = 7;

    private static readonly FileRecord File = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "a.jpg",
        "image/jpeg",
        40,
        [1, 2, 3],
        new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));

    public required TestContext TestContext { get; set; }

    /// <summary>How this database locks a row.</summary>
    protected abstract string LockClause { get; }

    protected abstract IFileIndexAccessor Create(DbDataSource database);

    [TestMethod]
    public async Task FindAsync_KnownFile_MapsEveryColumn()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(Row(File)));

        var found = await Create(database)
            .FindAsync(UserId, File.PublicId, TestContext.CancellationToken);

        Assert.IsNotNull(found);
        Assert.AreSequenceEqual(File.Sha256, found.Sha256);
        Assert.AreEqual(File, found with { Sha256 = File.Sha256 });
        Assert.AreEqual(File.PublicId.ToString(), database.Parameters[0]["public_id"]);
    }

    [TestMethod]
    public async Task FindAsync_UnknownFile_ReturnsNull()
    {
        var database = new FakeDatabase(FakeDatabase.Rows());

        Assert.IsNull(await Create(database)
            .FindAsync(UserId, File.PublicId, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ListAsync_WithOrWithoutStart_KeepsOrderAndLimit(bool withAfter)
    {
        var second = File with { PublicId = Guid.NewGuid() };
        var database = new FakeDatabase(FakeDatabase.Rows(Row(File), Row(second)));
        Guid? after = withAfter ? Guid.NewGuid() : null;

        var files = await Create(database)
            .ListAsync(UserId, after, 5, TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { File.PublicId, second.PublicId }, files.Select(f => f.PublicId));
        Assert.AreEqual(5, database.Parameters[0]["limit"]);
        Assert.AreEqual(after?.ToString(), database.Parameters[0].GetValueOrDefault("after"));
    }

    [TestMethod]
    public async Task GetUsedBytesAsync_ReturnsTheSum()
    {
        var database = new FakeDatabase(123L);

        Assert.AreEqual(
            123, await Create(database).GetUsedBytesAsync(UserId, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(60L, AddFileOutcome.Added)]
    [DataRow(61L, AddFileOutcome.LimitReached)]
    public async Task AddAsync_ByUsedSpace_AddsOnlyWithinTheLimit(long used, AddFileOutcome expected)
    {
        var database = new FakeDatabase(UserId, 0L, used, null);

        var outcome = await Create(database)
            .AddAsync(UserId, File, 100, TestContext.CancellationToken);

        Assert.AreEqual(expected, outcome);
        Assert.AreEqual("BEGIN", database.Log[0]);
        Assert.Contains(LockClause, database.Log[1]);
        Assert.AreEqual(expected == AddFileOutcome.Added ? "COMMIT" : "ROLLBACK", database.Log[^1]);
        Assert.AreEqual(expected == AddFileOutcome.Added, database.Log.Any(sql => sql.Contains("INSERT INTO files")));
    }

    [TestMethod]
    public async Task AddAsync_NewFile_SendsEveryColumn()
    {
        var database = new FakeDatabase(UserId, 0L, 0L, null);

        await Create(database).AddAsync(UserId, File, 100, TestContext.CancellationToken);

        var expected = new Dictionary<string, object?>
        {
            ["user_id"] = UserId,
            ["public_id"] = File.PublicId.ToString(),
            ["storage_key"] = File.StorageKey.ToString(),
            ["name"] = File.Name,
            ["content_type"] = File.ContentType,
            ["size_bytes"] = File.SizeBytes,
            ["sha256"] = "010203",
            ["created_at"] = File.CreatedAt,
        };
        Assert.AreEquivalent(expected.ToList(), database.Parameters[^1].ToList());
    }

    [TestMethod]
    public async Task AddAsync_IdAlreadyUsed_ChangesNothing()
    {
        var database = new FakeDatabase(UserId, 1L);

        var outcome = await Create(database)
            .AddAsync(UserId, File, 100, TestContext.CancellationToken);

        Assert.AreEqual(AddFileOutcome.IdAlreadyUsed, outcome);
        Assert.AreEqual("ROLLBACK", database.Log[^1]);
    }

    [TestMethod]
    public async Task AddAsync_UserIsGone_Throws()
    {
        var database = new FakeDatabase([null]);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Create(database).AddAsync(UserId, File, 100, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task IsContentInUseAsync_LocksTheUserFirst(bool inUse)
    {
        var database = new FakeDatabase(UserId, inUse ? 1L : 0L);

        var result = await Create(database)
            .IsContentInUseAsync(UserId, File.StorageKey, TestContext.CancellationToken);

        Assert.AreEqual(inUse, result);
        Assert.Contains(LockClause, database.Log[1]);
        Assert.AreEqual(File.StorageKey.ToString(), database.Parameters[1]["storage_key"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnyCall_DatabaseFails_HidesTheDriverException(bool timeout)
    {
        Exception failure = timeout ? new TimeoutException() : new NpgsqlException("internal detail");
        var database = new FakeDatabase(failure);

        var thrown = await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Create(database).GetUsedBytesAsync(UserId, TestContext.CancellationToken));

        Assert.AreSame(failure, thrown.InnerException);
        Assert.DoesNotContain("internal detail", thrown.Message);
    }

    [TestMethod]
    public async Task EveryFileQuery_IsLimitedToTheUser()
    {
        var database = new FakeDatabase(
            FakeDatabase.Rows(), FakeDatabase.Rows(), FakeDatabase.Rows(), 0L, UserId, 0L, 0L, null, UserId, 0L);
        var accessor = Create(database);
        var token = TestContext.CancellationToken;

        await accessor.FindAsync(UserId, File.PublicId, token);
        await accessor.ListAsync(UserId, null, 1, token);
        await accessor.ListAsync(UserId, File.PublicId, 1, token);
        await accessor.GetUsedBytesAsync(UserId, token);
        await accessor.AddAsync(UserId, File, 100, token);
        await accessor.IsContentInUseAsync(UserId, File.StorageKey, token);

        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
        foreach (var sql in database.Log.Where(sql => sql.Contains("FROM files")))
        {
            var reads = sql.Split("FROM files").Length - 1;
            var filters = sql.Split("user_id = @user_id").Length - 1;
            Assert.AreEqual(reads, filters, sql);
        }
    }

    private static object?[] Row(FileRecord file) =>
        [
            file.PublicId.ToString(),
            file.StorageKey.ToString(),
            file.Name,
            file.ContentType,
            file.SizeBytes,
            Convert.ToHexStringLower(file.Sha256),
            file.CreatedAt,
        ];
}
