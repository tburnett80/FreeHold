using System.Data.Common;
using FreeHold.Core.Accessors;
using Moq;

namespace FreeHold.Tests.Accessors;

/// <summary>What every database's user accessor must do. Each database has a class below that runs these tests.</summary>
public abstract class UserAccessorTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(null)]
    [DataRow(500L)]
    public async Task FindAsync_KnownUser_MapsLimit(long? limit)
    {
        var database = new FakeDatabase(FakeDatabase.Rows(Row(7, limit)));

        var user = await Accessor(database).FindAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(Record(7, limit), user);
        Assert.AreEqual("issuer", database.Parameters[0]["issuer"]);
        Assert.AreEqual("subject", database.Parameters[0]["subject"]);
    }

    [TestMethod]
    public async Task FindAsync_UnknownUser_ReturnsNull()
    {
        var database = new FakeDatabase(FakeDatabase.Rows());

        Assert.IsNull(await Accessor(database).FindAsync("issuer", "subject", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task GetOrCreateAsync_KnownUser_DoesNotInsert()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(Row(7)));

        var user = await Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(7, user.Id);
        Assert.HasCount(1, database.Log);
    }

    [TestMethod]
    public async Task GetOrCreateAsync_NewUser_InsertsThenReadsBack()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), null, FakeDatabase.Rows(Row(8)));

        var user = await Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(8, user.Id);
        Assert.Contains("INSERT INTO users", database.Log[1]);
        Assert.AreEqual(Now, database.Parameters[1]["created_at"]);
    }

    [TestMethod]
    public async Task GetOrCreateAsync_StillMissingAfterInsert_Throws()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), null, FakeDatabase.Rows());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ListAndFindByPublicId_MapEveryColumn()
    {
        object?[] row =
        [
            7L, 5L, PublicId.ToString(), "removed", "Pat", "pat@example.test", Now, Now.AddDays(1), 6L, 9,
            "age1key", "subject", "age1old", "replacing",
        ];
        var database = new FakeDatabase(FakeDatabase.Rows(row), FakeDatabase.Rows(row));
        var users = Accessor(database);
        var expected = new UserRecord(
            7, 5, PublicId, UserStatus.Removed, "Pat", "pat@example.test", Now, Now.AddDays(1), 6, 9, "age1key",
            "subject", "age1old", EncryptionState.Replacing);

        Assert.AreEqual(expected, Assert.ContainsSingle(await users.ListAsync(TestContext.CancellationToken)));
        Assert.AreEqual(expected, await users.FindByPublicIdAsync(PublicId, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Changes_SendTheirValues_WithNullsWhereThereAreNone()
    {
        var database = new FakeDatabase(1, 1, 1, 1, 1, 1);
        var users = Accessor(database);
        var token = TestContext.CancellationToken;

        await users.SetProfileAsync(7, "Pat", null, token);
        await users.SetStatusAsync(7, UserStatus.Approved, Now, token);
        await users.SetStatusAsync(7, UserStatus.Declined, Now, token);
        await users.SetStatusAsync(7, UserStatus.Removed, Now, token);
        await users.SetLimitsAsync(7, -1, null, token);
        await users.SetDeletedRetentionAsync(7, null, token);

        Assert.AreEqual(DBNull.Value, database.Parameters[0]["email"]);
        Assert.AreSequenceEqual(
            new object?[] { "approved", "declined", "removed" },
            database.Parameters.Skip(1).Take(3).Select(p => p["status"]));
        Assert.AreEqual(-1L, database.Parameters[4]["storage"]);
        Assert.AreEqual(DBNull.Value, database.Parameters[5]["days"]);
    }

    [TestMethod]
    [DataRow(null, 0L, 0L, TurnOnOutcome.Stored, "COMMIT")]
    [DataRow(null, 0L, 2L, TurnOnOutcome.Converting, "COMMIT")]
    [DataRow(null, 1L, 2L, TurnOnOutcome.TagsMissing, "ROLLBACK")]
    [DataRow("key", 0L, 0L, TurnOnOutcome.Stored, "ROLLBACK")]
    [DataRow("other", 0L, 0L, TurnOnOutcome.KeyExists, "ROLLBACK")]
    public async Task TurnOnEncryptionAsync_AsksForTagsThenSaysWhetherThereIsWorkToDo(
        string? stored, long untagged, long items, TurnOnOutcome expected, string end)
    {
        var database = new FakeDatabase(7L, stored, untagged, items, 1);

        var result = await Accessor(database).TurnOnEncryptionAsync(7, "key", TestContext.CancellationToken);

        Assert.AreEqual(expected, result.Outcome);
        Assert.AreEqual(expected == TurnOnOutcome.TagsMissing ? untagged : 0, result.Missing);
        Assert.AreEqual(end, database.Log[^1]);
    }

    [TestMethod]
    [DataRow(EncryptionState.Off, "off", 1, true)]
    [DataRow(EncryptionState.Converting, "converting", 0, false)]
    [DataRow(EncryptionState.Signing, "signing", 1, true)]
    [DataRow(EncryptionState.On, "on", 1, true)]
    [DataRow(EncryptionState.Replacing, "replacing", 1, true)]
    [DataRow(EncryptionState.Cancelling, "cancelling", 1, true)]
    public async Task SetEncryptionAsync_ChangesOnlyFromTheExpectedState(
        EncryptionState state, string stored, int rows, bool expected)
    {
        var database = new FakeDatabase(rows);

        var changed = await Accessor(database).SetEncryptionAsync(
            7, state, state, "key", null, TestContext.CancellationToken);

        Assert.AreEqual(expected, changed);
        Assert.AreEqual(stored, database.Parameters[0]["state"]);
        Assert.AreEqual(stored, database.Parameters[0]["expected"]);
        Assert.AreEqual(DBNull.Value, database.Parameters[0]["previous_key"]);
    }

    [TestMethod]
    public async Task GetServerLimitsAsync_NoneSet_LeavesTheSettings()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), FakeDatabase.Rows([5L, null]));
        var users = Accessor(database);

        Assert.AreEqual(new ServerLimits(), await users.GetServerLimitsAsync(TestContext.CancellationToken));
        Assert.AreEqual(new ServerLimits(5), await users.GetServerLimitsAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(0, 2)]
    public async Task SetServerLimitsAsync_AddsTheRowOnlyWhenThereIsNone(int updated, int statements)
    {
        var database = new FakeDatabase(updated, 1);

        await Accessor(database).SetServerLimitsAsync(new ServerLimits(5), TestContext.CancellationToken);

        Assert.HasCount(statements, database.Log);
        Assert.AreEqual(5L, database.Parameters[0]["storage"]);
        Assert.AreEqual(DBNull.Value, database.Parameters[0]["file"]);
    }

    private static readonly Guid PublicId = Guid.NewGuid();

    private static UserRecord Record(long id, long? limit) =>
        new(id, limit, PublicId, UserStatus.Pending, CreatedAt: Now, Subject: "subject");

    private static object?[] Row(long id, long? limit = null) =>
        [
            id, limit, PublicId.ToString(), "pending", null, null, Now, null, null, null, null, "subject", null, "off",
        ];

    protected IUserAccessor Accessor(FakeDatabase database)
    {
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(Now);
        return Create(database, time.Object);
    }

    protected abstract IUserAccessor Create(DbDataSource database, TimeProvider timeProvider);
}
