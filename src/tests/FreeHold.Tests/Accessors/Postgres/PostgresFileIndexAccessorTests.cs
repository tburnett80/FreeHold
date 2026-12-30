using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;

namespace FreeHold.Tests.Accessors.Postgres;

[TestClass]
[TestCategory("Unit")]
public sealed class PostgresFileIndexAccessorTests : FileIndexAccessorTests
{
    protected override string FolderPattern => "7/a!_b!%!![x]/";

    protected override DbException MissingColumn => new FakeDbException("column does not exist", "42703");

    protected override string LockClause => "FOR UPDATE";

    protected override IFileIndexAccessor Create(DbDataSource database) => new PostgresFileIndexAccessor(database);
}
