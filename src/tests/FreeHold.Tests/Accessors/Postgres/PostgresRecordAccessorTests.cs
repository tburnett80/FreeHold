using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;

namespace FreeHold.Tests.Accessors.Postgres;

[TestClass]
[TestCategory("Unit")]
public sealed class PostgresRecordAccessorTests : RecordAccessorTests
{
    protected override IRecordAccessor Create(DbDataSource database) => new PostgresRecordAccessor(database);
}
