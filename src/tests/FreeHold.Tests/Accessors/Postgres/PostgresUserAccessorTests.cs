using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;

namespace FreeHold.Tests.Accessors.Postgres;

[TestClass]
[TestCategory("Unit")]
public sealed class PostgresUserAccessorTests : UserAccessorTests
{
    protected override IUserAccessor Create(DbDataSource database, TimeProvider timeProvider) =>
        new PostgresUserAccessor(database, timeProvider);
}
