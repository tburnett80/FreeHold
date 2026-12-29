namespace FreeHold.Tests.Accessors;

[TestClass]
public sealed class SqliteTestDatabaseSetup
{
    /// <summary>
    /// Creates the SQLite database the tests share before any of them runs. Each test server has its own lock, so
    /// servers starting at once on the same missing file could each create it.
    /// </summary>
    [AssemblyInitialize]
    public static async Task CreateAsync(TestContext context)
    {
        if (TestDatabase.IsSqliteAvailable)
        {
            using var database = TestDatabase.CreateDatabaseAccessor(TestDatabase.ConnectionString);
            await database.CreateIfMissingAsync(context.CancellationToken);
        }
    }
}
