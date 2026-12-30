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

    protected override string FolderPattern => "7/a!_b!%!!![x]/";

    protected override DbException MissingColumn => new FakeDbException("Invalid column name 'erased_at'.");

    protected override string LockClause => "WITH (UPDLOCK, ROWLOCK)";

    protected override IFileIndexAccessor Create(DbDataSource database) => new SqlServerFileIndexAccessor(database);
}
