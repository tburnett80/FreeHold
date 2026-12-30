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
        var file = NewFile(5_000_000_000) with
        {
            Name = "Zoë's vidéo 🎬.mov",
            TakenAt = new DateTimeOffset(2029, 12, 31, 23, 0, 0, TimeSpan.FromHours(-5)),
            Path = "1/2029/12/Zoë's vidéo 🎬.mov",
            GroupId = Guid.NewGuid(),
        };

        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(user, file, long.MaxValue, Token));
        var found = await _index.FindAsync(user, file.PublicId, Token);

        Assert.IsNotNull(found);
        Assert.AreSequenceEqual(file.Sha256, found.Sha256);
        Assert.AreEqual(file, found with { Sha256 = file.Sha256 });
        Assert.AreEqual(file.SizeBytes, await _index.GetUsedBytesAsync(user, Token));
    }

    [TestMethod]
    public async Task Files_Deleted_MoveToTheBinAndStillCountTowardsTheLimit()
    {
        var user = await NewUserAsync();
        var other = await NewUserAsync();
        var first = NewFile(10);
        var second = NewFile(20);
        await _index.AddAsync(user, first, 100, Token);
        await _index.AddAsync(user, second, 100, Token);
        var deletedAt = new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);

        Assert.IsFalse(await _index.MarkDeletedAsync(other, first.PublicId, deletedAt, Token));
        Assert.IsTrue(await _index.MarkDeletedAsync(user, first.PublicId, deletedAt, Token));
        Assert.IsFalse(await _index.MarkDeletedAsync(user, first.PublicId, deletedAt, Token));

        Assert.AreSequenceEqual(
            new[] { second.PublicId }, (await _index.ListAsync(user, null, 10, cancellationToken: Token)).Select(f => f.PublicId));
        Assert.AreSequenceEqual(
            new[] { second.PublicId },
            (await _index.ListAsync(user, first.PublicId, 10, cancellationToken: Token)).Select(f => f.PublicId));
        Assert.AreEqual(deletedAt, (await _index.FindAsync(user, first.PublicId, Token))?.DeletedAt);
        Assert.AreSequenceEqual(
            new[] { first.PublicId },
            (await _index.ListDeletedAsync(user, null, 10, Token)).Select(f => f.PublicId));
        Assert.IsEmpty(await _index.ListDeletedAsync(user, first.PublicId, 10, Token));
        Assert.IsEmpty(await _index.ListDeletedAsync(other, null, 10, Token));
        Assert.AreEqual(30, await _index.GetUsedBytesAsync(user, Token));

        Assert.IsFalse(await _index.RestoreAsync(other, first.PublicId, Token));
        Assert.IsTrue(await _index.RestoreAsync(user, first.PublicId, Token));
        Assert.HasCount(2, await _index.ListAsync(user, null, 10, cancellationToken: Token));

        // Only what is in the bin can be erased.
        Assert.IsFalse(await _index.MarkErasedAsync(user, first.PublicId, deletedAt, Token));
        await _index.MarkDeletedAsync(user, first.PublicId, deletedAt, Token);
        Assert.IsTrue(await _index.MarkErasedAsync(user, first.PublicId, deletedAt, Token));

        Assert.IsFalse(await _index.RestoreAsync(user, first.PublicId, Token));
        Assert.IsEmpty(await _index.ListDeletedAsync(user, null, 10, Token));
        Assert.Contains(new DeletedContent(first.StorageKey, first.Path), await _index.ListErasedAsync(Token));
        // The room it took can be used again.
        Assert.AreEqual(20, await _index.GetUsedBytesAsync(user, Token));
        Assert.AreEqual(AddFileOutcome.Added, await _index.AddAsync(user, NewFile(80), 100, Token));
    }

    [TestMethod]
    public async Task ListErasedAsync_PlaceTakenByANewerFile_IsLeftOut()
    {
        var user = await NewUserAsync();
        var path = $"{user}/2030/01/a.jpg";
        var old = NewFile(1) with { Path = path };
        await _index.AddAsync(user, old, 100, Token);
        await _index.MarkDeletedAsync(user, old.PublicId, DateTimeOffset.UnixEpoch, Token);
        await _index.MarkErasedAsync(user, old.PublicId, DateTimeOffset.UnixEpoch, Token);
        await _index.AddAsync(user, NewFile(1) with { Path = path }, 100, Token);

        Assert.DoesNotContain(new DeletedContent(old.StorageKey, path), await _index.ListErasedAsync(Token));
    }

    [TestMethod]
    public async Task MarkExpiredErasedAsync_ErasesOnlyWhatHasBeenInTheBinLongEnough()
    {
        var user = await NewUserAsync();
        var old = NewFile(1);
        var recent = NewFile(2);
        var live = NewFile(4);
        foreach (var file in new[] { old, recent, live })
        {
            await _index.AddAsync(user, file, 100, Token);
        }

        // Far in the past, so that files other tests leave in this database are not caught by it.
        var cutoff = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await _index.MarkDeletedAsync(user, old.PublicId, cutoff, Token);
        await _index.MarkDeletedAsync(user, recent.PublicId, cutoff.AddSeconds(1), Token);

        await _index.MarkExpiredErasedAsync(cutoff, cutoff.AddDays(30), Token);

        Assert.AreEqual(cutoff.AddDays(30), (await _index.FindAsync(user, old.PublicId, Token))?.ErasedAt);
        Assert.IsNull((await _index.FindAsync(user, recent.PublicId, Token))?.ErasedAt);
        Assert.AreEqual(6, await _index.GetUsedBytesAsync(user, Token));
    }

    [TestMethod]
    public async Task HasCurrentTablesAsync_TablesOfThisVersion_IsTrue() =>
        Assert.IsTrue(await _index.HasCurrentTablesAsync(Token));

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
        Assert.IsEmpty(await _index.ListAsync(other, null, 10, cancellationToken: Token));
        Assert.IsEmpty(await _index.ListAsync(other, file.PublicId, 10, cancellationToken: Token));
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

        var first = await _index.ListAsync(user, null, 2, cancellationToken: Token);
        var second = await _index.ListAsync(user, first[^1].PublicId, 2, cancellationToken: Token);
        var third = await _index.ListAsync(user, second[^1].PublicId, 2, cancellationToken: Token);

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
    [DataRow("UPDATE files SET path = 'x' WHERE 1 = 0")]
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

    [TestMethod]
    [DataRow("Family")]
    [DataRow("a 100%")]
    [DataRow("a_b")]
    [DataRow("[x]")]
    [DataRow("wow!")]
    [DataRow("Zo\u00EB's")]
    public async Task Files_OfOneFolder_AreThoseDirectlyInItAndSpelledExactly(string folder)
    {
        var user = await NewUserAsync();
        var path = $"{user}/{folder}";
        var inside = new[] { NewFile(1) with { Path = $"{path}/1" }, NewFile(1) with { Path = $"{path}/2" } };
        FileRecord[] outside =
        [
            NewFile(1) with { Path = $"{path}/deeper/3" },
            NewFile(1) with { Path = $"{path}x/4" },
            NewFile(1) with { Path = $"{user}/{folder.ToUpperInvariant()}/5" },
            NewFile(1) with { Path = $"{user}/100 percent/6" },
            NewFile(1) with { Path = $"{user}/aXb/7" },
            NewFile(1) with { Path = $"{user}/x/8" },
        ];
        foreach (var file in inside.Concat(outside))
        {
            await _index.AddAsync(user, file, 100, Token);
        }

        var first = await _index.ListAsync(user, null, 1, path, Token);
        var rest = await _index.ListAsync(user, first[0].PublicId, 10, path, Token);

        Assert.AreSequenceEqual(inside.Select(f => f.PublicId), first.Concat(rest).Select(f => f.PublicId));
    }

    [TestMethod]
    public async Task Paths_AreThoseOfTheUsersOwnFilesThatAreNotDeleted()
    {
        var user = await NewUserAsync();
        var other = await NewUserAsync();
        var kept = NewFile(1) with { Path = $"{user}/a/1" };
        var binned = NewFile(1) with { Path = $"{user}/b/2" };
        await _index.AddAsync(user, kept, 100, Token);
        await _index.AddAsync(user, binned, 100, Token);
        await _index.AddAsync(user, NewFile(1), 100, Token);
        await _index.AddAsync(other, NewFile(1) with { Path = $"{other}/c/3" }, 100, Token);
        await _index.MarkDeletedAsync(user, binned.PublicId, DateTimeOffset.UnixEpoch, Token);

        Assert.AreSequenceEqual(new[] { kept.Path }, await _index.ListPathsAsync(user, Token));
    }
}
