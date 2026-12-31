using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.SqlServer;
using Npgsql;

namespace FreeHold.Tests.Accessors.SqlServer;

[TestClass]
[TestCategory("Unit")]
public sealed class SqlServerFileIndexAccessorTests : FileIndexAccessorTests
{
    [TestMethod]
    public async Task AnyCall_CancelledButReportedAsDatabaseError_IsACancellation()
    {
        using var caller = new CancellationTokenSource();
        var database = new FakeDatabase(new NpgsqlException("cancelled by user")) { BeforeRun = caller.Cancel };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Create(database).GetUsedBytesAsync(UserId, caller.Token));
    }

    [TestMethod]
    public async Task AnyCall_EndedByADeadlock_IsRunAgain()
    {
        var database = new FakeDatabase(Deadlock(), 123L);

        Assert.AreEqual(123, await Create(database).GetUsedBytesAsync(UserId, TestContext.CancellationToken));
        Assert.HasCount(2, database.Log);
    }

    [TestMethod]
    public async Task AnyCall_DeadlockedEveryTime_GivesUp()
    {
        var deadlock = Deadlock();
        var database = new FakeDatabase(deadlock, deadlock, deadlock, deadlock);

        var thrown = await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Create(database).GetUsedBytesAsync(UserId, TestContext.CancellationToken));

        Assert.AreSame(deadlock, thrown.InnerException);
        Assert.HasCount(4, database.Log);
    }

    // As the driver reports one.
    private static FakeDbException Deadlock() =>
        new("deadlock") { Data = { ["HelpLink.EvtID"] = "1205" } };

    protected override string FolderPattern => "7/a!_b!%!!![x]/";

    protected override DbException MissingColumn => new FakeDbException("Invalid column name 'erased_at'.");

    protected override string LockClause => "WITH (UPDLOCK, ROWLOCK)";

    protected override IFileIndexAccessor Create(DbDataSource database) => new SqlServerFileIndexAccessor(database);
}
