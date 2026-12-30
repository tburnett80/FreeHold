using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Sqlite;

namespace FreeHold.Tests.Accessors.Sqlite;

[TestClass]
[TestCategory("Unit")]
public sealed class SqliteRecordAccessorTests : RecordAccessorTests
{
    protected override IRecordAccessor Create(DbDataSource database) => new SqliteRecordAccessor(database);
}
