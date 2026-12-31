using System.Data.Common;
using System.Globalization;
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
        new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
        new DateTimeOffset(2029, 12, 31, 23, 0, 0, TimeSpan.FromHours(-5)),
        "7/2029/12/a.jpg",
        Guid.NewGuid());

    public required TestContext TestContext { get; set; }

    /// <summary>How this database locks a row.</summary>
    protected abstract string LockClause { get; }

    /// <summary>What the database says about a column it does not have.</summary>
    protected abstract DbException MissingColumn { get; }

    protected abstract IFileIndexAccessor Create(DbDataSource database);

    /// <summary>What this database is asked to match, for a folder with characters that could be wildcards.</summary>
    protected abstract string FolderPattern { get; }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ListAsync_OfAFolder_SendsItAsPlainText(bool withAfter)
    {
        var database = new FakeDatabase(FakeDatabase.Rows(Row(File)));
        Guid? after = withAfter ? Guid.NewGuid() : null;

        var files = await Create(database)
            .ListAsync(UserId, after, 5, "7/a_b%![x]", TestContext.CancellationToken);

        Assert.AreEqual(File.PublicId, Assert.ContainsSingle(files).PublicId);
        Assert.AreEqual(FolderPattern, database.Parameters[0]["folder"]);
        Assert.AreEqual(after?.ToString(), database.Parameters[0].GetValueOrDefault("after"));
        Assert.Contains("WHERE user_id = @user_id", database.Log[0]);
        Assert.Contains("deleted_at IS NULL", database.Log[0]);
    }

    [TestMethod]
    public async Task ListPathsAsync_ReturnsTheUsersPaths()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(["7/a/1"], ["7/b/2"]));

        var paths = await Create(database).ListPathsAsync(UserId, TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { "7/a/1", "7/b/2" }, paths);
        Assert.AreEqual(UserId, database.Parameters[0]["user_id"]);
    }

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
    public async Task FindAsync_FileWithoutOptionalValues_LeavesThemEmpty()
    {
        var file = File with { TakenAt = null, Path = null, GroupId = null };
        var database = new FakeDatabase(FakeDatabase.Rows(Row(file)));

        var found = await Create(database).FindAsync(UserId, file.PublicId, TestContext.CancellationToken);

        Assert.IsNotNull(found);
        Assert.AreEqual(file, found with { Sha256 = file.Sha256 });
    }

    [TestMethod]
    public async Task AddAsync_FileWithoutOptionalValues_SendsNulls()
    {
        var database = new FakeDatabase(UserId, null, 0L, 0L, 0L, null);

        await Create(database).AddAsync(
            UserId, File with { TakenAt = null, Path = null, GroupId = null }, 100, TestContext.CancellationToken);

        Assert.AreEqual(DBNull.Value, database.Parameters[^1]["taken_at"]);
        Assert.AreEqual(DBNull.Value, database.Parameters[^1]["path"]);
        Assert.AreEqual(DBNull.Value, database.Parameters[^1]["group_id"]);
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
            .ListAsync(UserId, after, 5, cancellationToken: TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { File.PublicId, second.PublicId }, files.Select(f => f.PublicId));
        Assert.AreEqual(5, database.Parameters[0]["limit"]);
        Assert.AreEqual(after?.ToString(), database.Parameters[0].GetValueOrDefault("after"));
    }

    [TestMethod]
    public async Task FindAsync_DeletedFile_SaysWhenItWasDeleted()
    {
        var deletedAt = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var database = new FakeDatabase(FakeDatabase.Rows(Row(File with { DeletedAt = deletedAt })));

        var found = await Create(database).FindAsync(UserId, File.PublicId, TestContext.CancellationToken);

        Assert.AreEqual(deletedAt, found?.DeletedAt);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(0, false)]
    public async Task MarkDeletedAsync_ByRowsChanged_SaysWhetherTheFileWasThere(int rows, bool expected)
    {
        var database = new FakeDatabase(UserId, 0L, rows);
        var now = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);

        var marked = await Create(database)
            .MarkDeletedAsync(UserId, File.PublicId, now, TestContext.CancellationToken);

        Assert.AreEqual(expected, marked);
        Assert.AreEqual(now, database.Parameters[^1]["deleted_at"]);
        Assert.AreEqual(UserId, database.Parameters[^1]["user_id"]);
    }

    [TestMethod]
    public async Task ListErasedAsync_ReturnsWhereEachContentIs()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var database = new FakeDatabase(FakeDatabase.Rows(
            [first.ToString(), "7/2029/12/a.jpg", first.ToString()], [second.ToString(), null, null]));

        var deleted = await Create(database).ListErasedAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual(
            new[] { new DeletedContent(first, "7/2029/12/a.jpg", first), new DeletedContent(second, null) }, deleted);
    }

    [TestMethod]
    public async Task HasCurrentTablesAsync_EveryColumnThere_IsTrue()
    {
        var database = new FakeDatabase(FakeDatabase.Rows());

        Assert.IsTrue(await Create(database).HasCurrentTablesAsync(TestContext.CancellationToken));
        Assert.Contains("erased_at", database.Log[0]);
    }

    [TestMethod]
    public async Task HasCurrentTablesAsync_ColumnMissing_IsFalse()
    {
        var database = new FakeDatabase(MissingColumn);

        Assert.IsFalse(await Create(database).HasCurrentTablesAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task HasCurrentTablesAsync_OtherFailure_IsReported()
    {
        var database = new FakeDatabase(new TimeoutException());

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Create(database).HasCurrentTablesAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ListDeletedAsync_PagesAsTheListDoes()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), FakeDatabase.Rows());
        var accessor = Create(database);

        await accessor.ListDeletedAsync(UserId, null, 5, TestContext.CancellationToken);
        await accessor.ListDeletedAsync(UserId, File.PublicId, 5, TestContext.CancellationToken);

        Assert.IsTrue(database.Log.TrueForAll(sql => sql.Contains("erased_at IS NULL")));
        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(0, false)]
    public async Task RestoreAndMarkErased_ByRowsChanged_SayWhetherTheFileWasInTheBin(int rows, bool expected)
    {
        var database = new FakeDatabase(UserId, 0L, rows, UserId, 0L, rows);
        var accessor = Create(database);

        Assert.AreEqual(expected, await accessor.RestoreAsync(UserId, File.PublicId, TestContext.CancellationToken));
        Assert.AreEqual(
            expected,
            await accessor.MarkErasedAsync(
                UserId, File.PublicId, DateTimeOffset.UnixEpoch, TestContext.CancellationToken));
        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
    }

    [TestMethod]
    public async Task MarkAllErasedAsync_DeletesThenErasesTheUsersFiles()
    {
        var database = new FakeDatabase(UserId, 0L, 1, UserId, 0L, 1);

        await Create(database).MarkAllErasedAsync(UserId, File.CreatedAt, TestContext.CancellationToken);

        var updates = database.Log.Where(sql => sql.StartsWith("UPDATE", StringComparison.Ordinal)).ToList();
        Assert.Contains("deleted_at = @erased_at", updates[0]);
        Assert.Contains("erased_at = @erased_at", updates[1]);
        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
    }

    [TestMethod]
    public async Task GetUsageAsync_MapsEveryUser()
    {
        var database = new FakeDatabase(FakeDatabase.Rows([1L, 2L, 3L], [4L, 5L, 6L]));

        var usage = await Create(database).GetUsageAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { new UserUsage(1, 2, 3), new UserUsage(4, 5, 6) }, usage);
    }

    [TestMethod]
    public async Task MarkExpiredErasedAsync_PassesBothTimes()
    {
        var database = new FakeDatabase(UserId, 0L, 3);
        var cutoff = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await Create(database)
            .MarkExpiredErasedAsync(UserId, cutoff, cutoff.AddDays(30), TestContext.CancellationToken);

        Assert.AreEqual(cutoff, database.Parameters[^1]["deleted_before"]);
        Assert.AreEqual(cutoff.AddDays(30), database.Parameters[^1]["erased_at"]);
    }

    [TestMethod]
    public async Task ListChangesAsync_ReadsEverythingUnderTheUsersLock()
    {
        var changed = File with { Version = 9 };
        var database = new FakeDatabase(UserId, "list", 9L, 1L, FakeDatabase.Rows(Row(changed)));

        var changes = await Create(database).ListChangesAsync(UserId, 3, 5, TestContext.CancellationToken);

        Assert.AreEqual("list", changes.ListId);
        Assert.AreEqual(9, changes.LastVersion);
        Assert.AreEqual(1, changes.LiveCount);
        Assert.AreEqual(9, Assert.ContainsSingle(changes.Files).Version);
        Assert.AreEqual(3L, database.Parameters[^1]["after"]);
        Assert.Contains(LockClause, database.Log[1]);
        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
    }

    [TestMethod]
    public async Task TouchDeletedAsync_GivesTheBinsFilesVersionsAboveTheLast()
    {
        var database = new FakeDatabase(UserId, 41L, 2);

        await Create(database).TouchDeletedAsync(UserId, TestContext.CancellationToken);

        Assert.AreEqual(41L, database.Parameters[^1]["last"]);
        Assert.AreEqual("COMMIT", database.Log[^1]);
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
        var database = new FakeDatabase(UserId, null, 0L, used, 0L, null);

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
        var database = new FakeDatabase(UserId, null, 0L, 0L, 0L, null);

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
            ["taken_at"] = "2029-12-31T23:00:00-05:00",
            ["path"] = File.Path,
            ["group_id"] = File.GroupId.ToString(),
            ["content_tag"] = DBNull.Value,
            ["content_tag_key"] = DBNull.Value,
            ["encryption_key"] = DBNull.Value,
            ["edit_of"] = DBNull.Value,
            ["version"] = 1L,
        };
        Assert.AreEquivalent(expected.ToList(), database.Parameters[^1].ToList());
    }

    [TestMethod]
    public async Task AddAsync_IdAlreadyUsed_ChangesNothing()
    {
        var database = new FakeDatabase(UserId, null, 1L);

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
            FakeDatabase.Rows(), FakeDatabase.Rows(), FakeDatabase.Rows(), 0L, UserId, null, 0L, 0L, 0L, null, UserId, 0L);
        var accessor = Create(database);
        var token = TestContext.CancellationToken;

        await accessor.FindAsync(UserId, File.PublicId, token);
        await accessor.ListAsync(UserId, null, 1, cancellationToken: token);
        await accessor.ListAsync(UserId, File.PublicId, 1, cancellationToken: token);
        await accessor.GetUsedBytesAsync(UserId, token);
        await accessor.AddAsync(UserId, File, 100, token);
        await accessor.IsContentInUseAsync(UserId, File.StorageKey, token);

        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
        foreach (var sql in database.Log.Where(sql => sql.Contains("FROM files")))
        {
            var reads = System.Text.RegularExpressions.Regex.Count(sql, "FROM (files|records|record_versions)\\b");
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
            file.TakenAt?.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            file.Path,
            file.GroupId?.ToString(),
            file.DeletedAt,
            file.ErasedAt,
            file.ContentTag,
            file.ContentTagKey,
            file.EncryptionKey,
            file.EditOf?.ToString(),
            file.Thumbnail?.Id.ToString(),
            file.Thumbnail?.Key,
            file.Thumbnail?.Code,
            file.Thumbnail?.PayloadSha256 is { } payload ? Convert.ToHexStringLower(payload) : null,
            file.ReplacedPath,
            file.ReplacedThumbnailId?.ToString(),
            file.Version,
        ];
}

/// <summary>A database error with a given message and state.</summary>
public sealed class FakeDbException(string message, string? sqlState = null) : DbException(message)
{
    public override string? SqlState => sqlState;
}
