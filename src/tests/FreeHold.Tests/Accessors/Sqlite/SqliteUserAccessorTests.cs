using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Sqlite;

namespace FreeHold.Tests.Accessors.Sqlite;

[TestClass]
[TestCategory("Unit")]
public sealed class SqliteUserAccessorTests : UserAccessorTests
{
    protected override IUserAccessor Create(DbDataSource database, TimeProvider timeProvider) =>
        new SqliteUserAccessor(database, timeProvider);
}
