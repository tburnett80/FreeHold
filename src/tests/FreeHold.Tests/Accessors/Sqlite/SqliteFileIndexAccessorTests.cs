using System.Data.Common;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Sqlite;

namespace FreeHold.Tests.Accessors.Sqlite;

[TestClass]
[TestCategory("Unit")]
public sealed class SqliteFileIndexAccessorTests : FileIndexAccessorTests
{
    // SQLite has no row locks; the transaction holds the lock, and this confirms the user inside it.
    protected override string FolderPattern => "7/a_b%![x]/";

    protected override DbException MissingColumn => new FakeDbException("no such column: erased_at");

    protected override string LockClause => "FROM users WHERE id = @user_id";

    protected override IFileIndexAccessor Create(DbDataSource database) => new SqliteFileIndexAccessor(database);
}
