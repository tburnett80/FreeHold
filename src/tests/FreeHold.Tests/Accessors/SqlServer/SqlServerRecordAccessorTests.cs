using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.SqlServer;

namespace FreeHold.Tests.Accessors.SqlServer;

[TestClass]
[TestCategory("Unit")]
public sealed class SqlServerRecordAccessorTests : RecordAccessorTests
{
    protected override IRecordAccessor Create(DbDataSource database) => new SqlServerRecordAccessor(database);
}
