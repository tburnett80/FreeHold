using System.Data;
using System.Data.Common;
using FreeHold.Core.Accessors;

namespace FreeHold.Tests.Accessors;

/// <summary>What every database's record accessor must do. Each database has a class below that runs these tests.</summary>
public abstract class RecordAccessorTests
{
    private const long UserId = 7;
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly Guid Content = Guid.NewGuid();
    private static readonly Guid Old = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    protected abstract IRecordAccessor Create(DbDataSource database);

    [TestMethod]
    public async Task GetListAsync_ReadsTheUsersListAndHighestVersion()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(["list", 9L]));

        var list = await Create(database).GetListAsync(UserId, Token);

        Assert.AreEqual(new RecordList("list", 9), list);
        Assert.AreEqual(UserId, database.Parameters[0]["user_id"]);
    }

    [TestMethod]
    public async Task ListChangesAsync_MapsEveryColumn()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(
        [
            "contacts", Id.ToString(), 4L, Now, Now.AddDays(-1), Content.ToString(), 3L, "key", "code", "delete",
            Hash, Now.AddDays(1), Now.AddDays(2), Old.ToString(),
        ]));

        var row = Assert.ContainsSingle(await Create(database).ListChangesAsync(UserId, "contacts", 3, 10, Token));

        Assert.AreEqual(
            ("contacts", Id, 4L, Now, Now.AddDays(-1), Content, 3L, "key", "code", "delete"),
            (row.Kind, row.Id, row.Version, row.EditedAt, row.ContentEditedAt, row.ContentId, row.SizeBytes,
                row.EncryptionKey, row.Code, row.DeleteCode));
        Assert.AreEqual(Hash, Convert.ToHexStringLower(row.PayloadSha256!));
        Assert.AreEqual(
            ((DateTimeOffset?)Now.AddDays(1), (DateTimeOffset?)Now.AddDays(2), (Guid?)Old),
            (row.DeletedAt, row.ErasedAt, row.ReplacedContentId));
        Assert.AreEqual(3L, database.Parameters[0]["after"]);
    }

    [TestMethod]
    public async Task FindAsyncAndListAll_AnEmptyRow_HasNoOptionalValues()
    {
        var database = new FakeDatabase(Existing(4), FakeDatabase.Rows(), Existing(4));
        var records = Create(database);

        var row = await records.FindAsync(UserId, "contacts", Id, Token);

        Assert.IsNull(row!.EncryptionKey);
        Assert.IsNull(row.PayloadSha256);
        Assert.IsNull(row.DeletedAt);
        Assert.IsNull(row.ReplacedContentId);
        Assert.IsNull(await records.FindAsync(UserId, "contacts", Id, Token));
        Assert.ContainsSingle(await records.ListAllAsync(UserId, Token));
    }

    [TestMethod]
    public async Task ListVersionsAsync_MapsEveryColumn()
    {
        var entry = Guid.NewGuid();
        var database = new FakeDatabase(FakeDatabase.Rows(
        [
            entry.ToString(), "events", Id.ToString(), Now, Now.AddDays(1), Content.ToString(), 3L, "key", "code",
            Hash, Now.AddDays(2), Old.ToString(),
        ]));

        var version = Assert.ContainsSingle(await Create(database).ListVersionsAsync(UserId, Token));

        Assert.AreEqual(
            (entry, "events", Id, Now, Now.AddDays(1), Content, 3L, "key", "code"),
            (version.EntryId, version.Kind, version.RecordId, version.EditedAt, version.ReplacedAt, version.ContentId,
                version.SizeBytes, version.EncryptionKey, version.Code));
        Assert.AreEqual(((DateTimeOffset?)Now.AddDays(2), (Guid?)Old), (version.ErasedAt, version.ReplacedContentId));
    }

    [TestMethod]
    public async Task SaveAsync_NewRecord_LocksTheUserThenAddsItWithTheNextVersion()
    {
        // The lock, the key, no record, the bytes in use, the next version and the insert.
        var database = new FakeDatabase(UserId, null, FakeDatabase.Rows(), 0L, 5L, 1);

        var result = await Create(database).SaveAsync(UserId, Row(), null, null, 100, Token);

        Assert.AreEqual((RecordSaveOutcome.Saved, 5L), (result.Outcome, result.Version));
        Assert.Contains("INSERT INTO records", database.Log[^2]);
        Assert.AreEqual(DBNull.Value, database.Parameters[^1]["deleted_at"]);
        Assert.AreEqual("COMMIT", database.Log[^1]);
    }

    [TestMethod]
    public async Task SaveAsync_AChangedRecord_NotesTheOldContentAsReplaced()
    {
        var database = new FakeDatabase(UserId, null, Existing(4), 0L, 5L, 1);

        var result = await Create(database).SaveAsync(UserId, Row(), 4, null, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.Saved, result.Outcome);
        Assert.Contains("UPDATE records", database.Log[^2]);
        Assert.AreEqual(Old.ToString(), database.Parameters[^1]["replaced_content_id"]);
    }

    [TestMethod]
    public async Task SaveAsync_KeepingTheOldVersion_AddsItAndKeepsItsContent()
    {
        var database = new FakeDatabase(UserId, null, Existing(4), 0L, 5L, 1, 1);
        var keep = new RecordVersionRow(Guid.NewGuid(), "contacts", Id, Now, Now, Old, 1, null, null, null);

        var result = await Create(database).SaveAsync(UserId, Row(), 4, keep, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.Saved, result.Outcome);
        Assert.Contains("INSERT INTO record_versions", database.Log[^2]);
        Assert.AreEqual(DBNull.Value, database.Parameters[^2]["replaced_content_id"]);
        Assert.AreEqual(Old.ToString(), database.Parameters[^1]["content_id"]);
    }

    [TestMethod]
    public async Task SaveAsync_AnotherKey_IsRefused()
    {
        var database = new FakeDatabase(UserId, "key");

        var result = await Create(database).SaveAsync(UserId, Row(), null, null, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.WrongKey, result.Outcome);
        Assert.AreEqual("ROLLBACK", database.Log[^1]);
    }

    [TestMethod]
    public async Task SaveAsync_ChangedMeanwhile_IsRefused()
    {
        var database = new FakeDatabase(UserId, null, Existing(4));

        var result = await Create(database).SaveAsync(UserId, Row(), 3, null, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.Changed, result.Outcome);
    }

    [TestMethod]
    public async Task SaveAsync_PastTheLimit_IsRefused()
    {
        var database = new FakeDatabase(UserId, null, FakeDatabase.Rows(), 99L);

        var result = await Create(database).SaveAsync(UserId, Row(), null, null, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.LimitReached, result.Outcome);
    }

    [TestMethod]
    public async Task SaveAsync_NoNumberFromTheDatabase_Throws()
    {
        var database = new FakeDatabase(UserId, null, FakeDatabase.Rows(), null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Create(database).SaveAsync(UserId, Row(), null, null, 100, Token));
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(0, false)]
    public async Task Updates_SayWhetherARowChanged(int rows, bool expected)
    {
        var database = new FakeDatabase(rows, rows, rows, rows);
        var records = Create(database);
        var version = new RecordVersionRow(Guid.NewGuid(), "contacts", Id, Now, Now, Content, 1, null, null, null);

        Assert.AreEqual(expected, await records.UpdateAsync(UserId, Row(), Old, Token));
        Assert.AreEqual(expected, await records.UpdateVersionAsync(UserId, version, Content, Token));
        Assert.AreEqual(expected, await records.EraseAsync(UserId, "contacts", Id, Now, Token));
        Assert.AreEqual(expected, await records.EraseVersionAsync(UserId, "contacts", Id, Now, Token));

        Assert.AreEqual(Old.ToString(), database.Parameters[0]["replaced_content_id"]);
        // The content did not move, so nothing is replaced.
        Assert.AreEqual(DBNull.Value, database.Parameters[1]["replaced_content_id"]);
    }

    [TestMethod]
    public async Task ErasingAndClearing_AreLimitedToTheUser()
    {
        var database = new FakeDatabase(1, 1, 1, 1, 1, 1);
        var records = Create(database);

        await records.EraseExpiredAsync(UserId, Now, Now.AddDays(30), Token);
        await records.EraseAllAsync(UserId, Now, Token);
        await records.ClearReplacedAsync(UserId, Old, Token);

        Assert.IsTrue(database.Parameters.TrueForAll(p => Equals(p["user_id"], UserId)));
        Assert.AreEqual(Now, database.Parameters[0]["deleted_before"]);
        Assert.AreEqual(Old.ToString(), database.Parameters[^1]["content_id"]);
    }

    private static RecordRow Row() => new("contacts", Id, 0, Now, Now, Content, 2, null, null);

    private static DataTable Existing(long version)
    {
        var table = FakeDatabase.Rows(
        [
            "contacts", Id.ToString(), version, Now, Now, Old.ToString(), 1L, "", "", "", "", Now, Now, "",
        ]);
        foreach (var column in new[] { 7, 8, 9, 10, 11, 12, 13 })
        {
            table.Rows[0][column] = DBNull.Value;
        }

        return table;
    }
}
