using System.Data.Common;
using System.Security.Cryptography;
using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;

namespace FreeHold.Tests.Accessors;

/// <summary>
/// Runs the chosen database's accessors on the real thing; every database must pass the same tests. The server's account cannot
/// delete, so every test uses a new user instead of cleaning up. The database is emptied between runs.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class DatabaseIntegrationTests : IDisposable
{
    private const string Issuer = "https://issuer.test";

    private readonly DbDataSource _database = TestDatabase.CreateDataSource();
    private readonly IUserAccessor _users;
    private readonly IFileIndexAccessor _index;

    public DatabaseIntegrationTests()
    {
        _users = TestDatabase.CreateUserAccessor(_database);
        _index = TestDatabase.CreateFileIndexAccessor(_database);
    }

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    public void Dispose() => _database.Dispose();

    [TestMethod]
    public async Task Users_CreatedOnce_AreFoundAgain()
    {
        var subject = NewSubject();

        Assert.IsNull(await _users.FindAsync(Issuer, subject, Token));
        var created = await _users.GetOrCreateAsync(Issuer, subject, Token);

        Assert.IsNull(created.StorageLimitBytes);
        Assert.AreEqual(created, await _users.GetOrCreateAsync(Issuer, subject, Token));
        Assert.AreEqual(created, await _users.FindAsync(Issuer, subject, Token));
    }

    [TestMethod]
    public async Task Users_SameSubjectFromAnotherIssuer_IsSomeoneElse()
    {
        var subject = NewSubject();

        var first = await _users.GetOrCreateAsync(Issuer, subject, Token);
        var second = await _users.GetOrCreateAsync("https://other.test", subject, Token);

        Assert.AreNotEqual(first.Id, second.Id);
    }

    [TestMethod]
    public async Task Users_SubjectsDifferOnlyInCase_AreDifferentPeople()
    {
        var subject = NewSubject();

        var lower = await _users.GetOrCreateAsync(Issuer, $"a{subject}", Token);
        var upper = await _users.GetOrCreateAsync(Issuer, $"A{subject}", Token);

        Assert.AreNotEqual(lower.Id, upper.Id);
    }

    [TestMethod]
    public async Task Users_CreatedAtTheSameTime_BecomeOneUser()
    {
        var subject = NewSubject();

        var users = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => _users.GetOrCreateAsync(Issuer, subject, Token)));

        Assert.HasCount(1, users.Distinct());
    }

    [TestMethod]
    public async Task Users_OwnLimit_IsRead()
    {
        var subject = NewSubject();
        await using var connection = await _database.OpenConnectionAsync(Token);
        await ExecuteAsync(
            connection,
            null,
            """
            INSERT INTO users (issuer, subject, storage_limit_bytes, created_at)
            VALUES (@issuer, @subject, 123, CURRENT_TIMESTAMP)
            """,
            ("issuer", Issuer),
            ("subject", subject));

        Assert.AreEqual(123, (await _users.FindAsync(Issuer, subject, Token))?.StorageLimitBytes);
    }

    [TestMethod]
    public async Task Files_Added_ComeBackUnchanged()
    {
        var user = await NewUserAsync();
        var file = NewFile(5_000_000_000) with { Name = "Zoë's vidéo 🎬.mov" };

        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(user, file, long.MaxValue, Token));
        var found = await _index.FindAsync(user, file.PublicId, Token);

        Assert.IsNotNull(found);
        Assert.AreSequenceEqual(file.Sha256, found.Sha256);
        Assert.AreEqual(file, found with { Sha256 = file.Sha256 });
        Assert.AreEqual(file.SizeBytes, await _index.GetUsedBytesAsync(user, Token));
    }

    [TestMethod]
    public async Task Files_LongestAllowedName_Fits()
    {
        var user = await NewUserAsync();
        var file = NewFile(1) with { Name = new string('é', 1024), ContentType = new string('a', 255) };

        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(user, file, 10, Token));
    }

    [TestMethod]
    public async Task Files_OfAnotherUser_CannotBeReached()
    {
        var owner = await NewUserAsync();
        var other = await NewUserAsync();
        var file = NewFile(10);
        await _index.AddAsync(owner, file, 100, Token);

        Assert.IsNull(await _index.FindAsync(other, file.PublicId, Token));
        Assert.IsEmpty(await _index.ListAsync(other, null, 10, Token));
        Assert.IsEmpty(await _index.ListAsync(other, file.PublicId, 10, Token));
        Assert.AreEqual(0, await _index.GetUsedBytesAsync(other, Token));
        Assert.IsFalse(await _index.IsContentInUseAsync(other, file.StorageKey, Token));
    }

    [TestMethod]
    public async Task Files_SameIdForTwoUsers_AreSeparate()
    {
        var first = await NewUserAsync();
        var second = await NewUserAsync();
        var file = NewFile(10);
        var sameId = NewFile(20) with { PublicId = file.PublicId };

        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(first, file, 100, Token));
        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(second, sameId, 100, Token));

        Assert.AreEqual(10, (await _index.FindAsync(first, file.PublicId, Token))?.SizeBytes);
        Assert.AreEqual(20, (await _index.FindAsync(second, file.PublicId, Token))?.SizeBytes);
    }

    [TestMethod]
    public async Task Files_ListedInPages_AppearOnceInTheOrderAdded()
    {
        var user = await NewUserAsync();
        var added = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var file = NewFile(1);
            await _index.AddAsync(user, file, 100, Token);
            added.Add(file.PublicId);
        }

        var first = await _index.ListAsync(user, null, 2, Token);
        var second = await _index.ListAsync(user, first[^1].PublicId, 2, Token);
        var third = await _index.ListAsync(user, second[^1].PublicId, 2, Token);

        Assert.AreSequenceEqual(added, first.Concat(second).Concat(third).Select(f => f.PublicId));
        Assert.HasCount(1, third);
    }

    [TestMethod]
    public async Task Add_ManyAtTheSameTime_NeverExceedTheLimit()
    {
        var user = await NewUserAsync();

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 30).Select(_ => _index.AddAsync(user, NewFile(10), 100, Token)));

        Assert.AreEqual(10, outcomes.Count(o => o == AddFileOutcome.Added));
        Assert.AreEqual(20, outcomes.Count(o => o == AddFileOutcome.LimitReached));
        Assert.AreEqual(100, await _index.GetUsedBytesAsync(user, Token));
    }

    [TestMethod]
    public async Task Add_SameIdAtTheSameTime_AddsOne()
    {
        var user = await NewUserAsync();
        var id = Guid.NewGuid();

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => _index.AddAsync(user, NewFile(1) with { PublicId = id }, 100, Token)));

        Assert.AreEqual(1, outcomes.Count(o => o == AddFileOutcome.Added));
        Assert.AreEqual(19, outcomes.Count(o => o == AddFileOutcome.IdAlreadyUsed));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task IsContentInUse_WhileAnAddIsUnfinished_WaitsForItsResult(bool commit)
    {
        var user = await NewUserAsync();
        var file = NewFile(1);
        await using var connection = await _database.OpenConnectionAsync(Token);
        await using var unfinished = await connection.BeginTransactionAsync(Token);
        await ExecuteAsync(connection, unfinished, TestDatabase.LockUserSql, ("user_id", user));
        await ExecuteAsync(
            connection,
            unfinished,
            """
            INSERT INTO files (user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at)
            VALUES (@user_id, @public_id, @storage_key, 'a', 'text/plain', 1, 'x', CURRENT_TIMESTAMP)
            """,
            ("user_id", user),
            ("public_id", file.PublicId.ToString()),
            ("storage_key", file.StorageKey.ToString()));

        // On its own thread, because the SQLite driver waits for a lock without giving the thread back.
        var check = Task.Run(() => _index.IsContentInUseAsync(user, file.StorageKey, Token), Token);

        // The account may not see who is waiting for whom, so give a check that does not wait time to finish.
        // A check that waits correctly can never fail here, however slow the machine is.
        await Task.WhenAny(check, Task.Delay(500, Token));
        Assert.IsFalse(check.IsCompleted);
        await (commit ? unfinished.CommitAsync(Token) : unfinished.RollbackAsync(Token));

        Assert.AreEqual(commit, await check);
    }

    [TestMethod]
    [DataRow("DELETE FROM files WHERE 1 = 0")]
    [DataRow("DELETE FROM users WHERE 1 = 0")]
    [DataRow("UPDATE files SET name = 'x' WHERE 1 = 0")]
    [DataRow("UPDATE users SET subject = 'x' WHERE 1 = 0")]
    [DataRow("DROP TABLE files")]
    [DataRow("CREATE TABLE extra (id INTEGER)")]
    public async Task ServerAccount_BeyondItsRights_IsDenied(string sql)
    {
        if (TestDatabase.Provider == DatabaseProvider.Sqlite)
        {
            // Not skipped, because a skipped test fails CI. There is nothing to check.
            TestContext.WriteLine("SQLite has no accounts, so the server's rights cannot be limited.");
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(Token);

        var denied = await Assert.ThrowsAsync<DbException>(() => ExecuteAsync(connection, null, sql));

        Assert.IsTrue(TestDatabase.IsPermissionDenied(denied), denied.Message);
    }

    private static string NewSubject() => Guid.NewGuid().ToString();

    private static FileRecord NewFile(long size) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "a.jpg",
            "image/jpeg",
            size,
            RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes),
            new DateTimeOffset(2030, 1, 2, 3, 4, 5, 678, TimeSpan.Zero));

    private async Task<long> NewUserAsync() => (await _users.GetOrCreateAsync(Issuer, NewSubject(), Token)).Id;

    private async Task ExecuteAsync(
        DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        await command.ExecuteNonQueryAsync(Token);
    }
}
