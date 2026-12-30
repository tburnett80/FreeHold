using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.SqlServer;
using Npgsql;

namespace FreeHold.Tests.Accessors.SqlServer;

[TestClass]
[TestCategory("Unit")]
public sealed class SqlServerUserAccessorTests : UserAccessorTests
{
    [TestMethod]
    public async Task GetOrCreateAsync_CreatedElsewhereMeanwhile_ReturnsThatUser()
    {
        var database = new FakeDatabase(
            FakeDatabase.Rows(), new NpgsqlException("duplicate"), FakeDatabase.Rows([9L, null, Guid.NewGuid().ToString(), "pending", null, null, DateTimeOffset.UnixEpoch, null, null, null, null, "subject", null, "off"]));

        var user = await Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken);

        Assert.AreEqual(9, user.Id);
    }

    [TestMethod]
    public async Task GetOrCreateAsync_InsertFails_IsReported()
    {
        var database = new FakeDatabase(FakeDatabase.Rows(), new NpgsqlException("full"), FakeDatabase.Rows());

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => Accessor(database).GetOrCreateAsync("issuer", "subject", TestContext.CancellationToken));
    }

    protected override IUserAccessor Create(DbDataSource database, TimeProvider timeProvider) =>
        new SqlServerUserAccessor(database, timeProvider);
}
