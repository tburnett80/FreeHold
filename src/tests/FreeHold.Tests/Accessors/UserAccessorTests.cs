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
        var database = new FakeDatabase(FakeDatabase.Rows([7L, limit]));

        var user = await Accessor(database).FindAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(new UserRecord(7, limit), user);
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
        var database = new FakeDatabase(FakeDatabase.Rows([7L, null]));

        var user = await Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(7, user.Id);
        Assert.HasCount(1, database.Log);
    }

    [TestMethod]
    public async Task GetOrCreateAsync_NewUser_InsertsThenReadsBack()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), null, FakeDatabase.Rows([8L, null]));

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

    protected IUserAccessor Accessor(FakeDatabase database)
    {
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(Now);
        return Create(database, time.Object);
    }

    protected abstract IUserAccessor Create(DbDataSource database, TimeProvider timeProvider);
}
