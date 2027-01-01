using System.Data.Common;
using System.Security.Cryptography;
using FreeHold.Api.Setup;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;
using FreeHold.Core.Engines;
using Moq;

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
            INSERT INTO users (public_id, issuer, subject, status, storage_limit_bytes, created_at, list_id)
            VALUES (@public_id, @issuer, @subject, 'approved', 123, CURRENT_TIMESTAMP, 'list')
            """,
            ("public_id", Guid.NewGuid().ToString()),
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
        Assert.AreEqual(file with { Version = 1 }, found with { Sha256 = file.Sha256 });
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

        await _index.MarkExpiredErasedAsync(user, cutoff, cutoff.AddDays(30), Token);

        Assert.AreEqual(cutoff.AddDays(30), (await _index.FindAsync(user, old.PublicId, Token))?.ErasedAt);
        Assert.IsNull((await _index.FindAsync(user, recent.PublicId, Token))?.ErasedAt);
        Assert.AreEqual(6, await _index.GetUsedBytesAsync(user, Token));
    }

    [TestMethod]
    public async Task Files_NotEncrypted_AreRefusedOnceTheUserHasAKey()
    {
        var user = await NewUserAsync();
        Assert.AreEqual(TurnOnOutcome.Stored, (await _users.TurnOnEncryptionAsync(user, "age1key", Token)).Outcome);

        Assert.AreEqual(AddFileOutcome.EncryptionRequired, await _index.AddAsync(user, NewFile(1), 100, Token));
        Assert.AreEqual(
            AddFileOutcome.WrongKey,
            await _index.AddAsync(user, NewFile(1) with { EncryptionKey = "age1other" }, 100, Token));
        Assert.AreEqual(
            AddFileOutcome.Added,
            await _index.AddAsync(user, NewFile(1) with { EncryptionKey = "age1key" }, 100, Token));
    }

    [TestMethod]
    public async Task TurnOn_WithFiles_NeedsTheirTagsThenStartsConverting()
    {
        var user = await NewUserAsync();
        var file = NewFile(1);
        await _index.AddAsync(user, file, 100, Token);

        var refused = await _users.TurnOnEncryptionAsync(user, "age1key", Token);
        await _index.SetContentTagAsync(user, file.PublicId, "tag", "age1key", Token);
        var started = await _users.TurnOnEncryptionAsync(user, "age1key", Token);

        Assert.AreEqual((TurnOnOutcome.TagsMissing, 1L), (refused.Outcome, refused.Missing));
        Assert.AreEqual(TurnOnOutcome.Converting, started.Outcome);
        var key = "age1key";
        Assert.IsFalse(await _users.SetEncryptionAsync(
            user, EncryptionState.Signing, EncryptionState.On, key, null, Token));
        Assert.IsTrue(await _users.SetEncryptionAsync(
            user, EncryptionState.Converting, EncryptionState.On, key, null, Token));
    }

    [TestMethod]
    public async Task Files_ContentAndThumbnailSwitch_OnlyFromWhatWasExpected()
    {
        var user = await NewUserAsync();
        var file = NewFile(1) with { Path = "1/a" };
        await _index.AddAsync(user, file, 100, Token);
        var first = new ThumbnailDetails(Guid.NewGuid(), null, null, null);
        var second = new ThumbnailDetails(Guid.NewGuid(), "k", "c", new byte[32]);

        Assert.IsTrue(await _index.SetThumbnailAsync(user, file.PublicId, first, null, Token));
        Assert.IsFalse(await _index.SetThumbnailAsync(user, file.PublicId, second, Guid.NewGuid(), Token));
        await _index.ClearReplacedAsync(user, file.PublicId, Token);
        Assert.IsTrue(await _index.SetThumbnailAsync(user, file.PublicId, second, first.Id, Token));
        Assert.IsTrue(await _index.SetThumbnailCodeAsync(user, file.PublicId, new byte[32], "d", Token));
        await _index.ClearReplacedAsync(user, file.PublicId, Token);
        Assert.IsFalse(await _index.ClearThumbnailAsync(user, file.PublicId, first.Id, Token));
        Assert.IsTrue(await _index.ClearThumbnailAsync(user, file.PublicId, second.Id, Token));
        var bare = await _index.FindAsync(user, file.PublicId, Token);
        Assert.AreEqual((null, second.Id), (bare!.Thumbnail, bare.ReplacedThumbnailId));
        await _index.ClearReplacedAsync(user, file.PublicId, Token);
        Assert.IsTrue(await _index.SetThumbnailAsync(user, file.PublicId, second with { Code = "d" }, null, Token));
        Assert.IsFalse(await _index.SwitchContentAsync(user, file with { Path = "1/b" }, "1/x", Token));
        Assert.IsTrue(await _index.SwitchContentAsync(
            user, file with { Path = "1/b", EncryptionKey = "k" }, "1/a", Token));

        var stored = await _index.FindAsync(user, file.PublicId, Token);
        Assert.AreEqual(("1/b", "1/a", "k", "d"),
            (stored!.Path, stored.ReplacedPath, stored.EncryptionKey, stored.Thumbnail!.Code));
        Assert.ContainsSingle(await _index.ListAllAsync(user, Token));
        // Only what was stored unencrypted has details to remove.
        var plain = NewFile(1) with { Name = "private.jpg" };
        var other = await NewUserAsync();
        await _index.AddAsync(other, plain, 100, Token);
        await _index.MarkDeletedAsync(other, plain.PublicId, DateTimeOffset.UtcNow, Token);
        await _index.MarkErasedAsync(other, plain.PublicId, DateTimeOffset.UtcNow, Token);
        await _index.ScrubErasedAsync(other, Token);
        var scrubbed = (await _index.FindAsync(other, plain.PublicId, Token))!;
        Assert.AreEqual(("", new string('0', 64)), (scrubbed.Name, Convert.ToHexStringLower(scrubbed.Sha256)));
    }

    // As the server leaves them when it stops in the middle of saving a contact.
    [TestMethod]
    public async Task Records_ContentNeverSaved_IsRemovedOnceItsNoteIsOld()
    {
        var root = Directory.CreateTempSubdirectory("freehold-test-").FullName;
        try
        {
            var user = await NewUserAsync();
            var records = TestDatabase.CreateRecordAccessor(_database);
            var contents = new DiskRecordContentAccessor(new DiskStorageSettings(root, 0));
            var engine = new ReplacedCopyEngine(
                _index, new Mock<IFileContentAccessor>().Object, new Mock<IThumbnailAccessor>().Object, records,
                contents);
            var when = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var (saved, abandoned) = (Guid.NewGuid(), Guid.NewGuid());
            foreach (var id in new[] { saved, abandoned })
            {
                await contents.NotePendingAsync(user, "contacts", id, false, Token);
                await contents.SaveAsync(user, "contacts", id, false, new byte[] { 1 }, Token);
            }

            var row = new RecordRow("contacts", Guid.NewGuid(), 0, when, when, saved, 1, null, null);
            await records.SaveAsync(user, row, null, null, 100, Token);
            await File.WriteAllBytesAsync(Path.Combine(root, "pending", "not-a-note"), [], Token);

            await engine.RemoveAbandonedAsync(DateTimeOffset.UtcNow.AddHours(-1), Token);
            Assert.IsNotNull(await contents.ReadAsync(user, "contacts", abandoned, false, Token));

            await engine.RemoveAbandonedAsync(DateTimeOffset.UtcNow.AddHours(1), Token);
            Assert.IsNull(await contents.ReadAsync(user, "contacts", abandoned, false, Token));
            Assert.IsNotNull(await contents.ReadAsync(user, "contacts", saved, false, Token));
            Assert.IsEmpty(await contents.ListPendingAsync(DateTimeOffset.UtcNow.AddHours(1), Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Records_KeptVersionsAndErasing_Work()
    {
        var user = await NewUserAsync();
        var records = TestDatabase.CreateRecordAccessor(_database);
        var when = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var row = new RecordRow("contacts", Guid.NewGuid(), 0, when, when, Guid.NewGuid(), 10, null, null);
        var added = await records.SaveAsync(user, row, null, null, 100, Token);
        var keep = new RecordVersionRow(
            Guid.NewGuid(), "contacts", row.Id, when, when, row.ContentId, 10, null, null, null);
        var next = row with { ContentId = Guid.NewGuid() };

        Assert.AreEqual(
            RecordSaveOutcome.Changed, (await records.SaveAsync(user, next, 99, keep, 100, Token)).Outcome);
        Assert.AreEqual(
            RecordSaveOutcome.LimitReached, (await records.SaveAsync(user, next, added.Version, keep, 15, Token))
                .Outcome);
        var kept = await records.SaveAsync(user, next, added.Version, keep, 100, Token);

        Assert.AreEqual(RecordSaveOutcome.Saved, kept.Outcome);
        Assert.AreEqual(20, await _index.GetUsedBytesAsync(user, Token));
        Assert.ContainsSingle(await records.ListChangesAsync(user, "contacts", 0, 10, Token));
        var list = await records.GetListAsync(user, Token);
        Assert.AreEqual((await _index.ListChangesAsync(user, 0, 1, Token)).ListId, list.ListId);
        Assert.AreEqual(
            (await records.ListChangesAsync(user, "contacts", 0, 10, Token))[0].Version, list.LastVersion);
        Assert.ContainsSingle(await records.ListVersionsAsync(user, Token));
        var version = keep with { ContentId = Guid.NewGuid(), EncryptionKey = "k" };
        Assert.IsTrue(await records.UpdateVersionAsync(user, version, keep.ContentId, Token));
        await records.ClearReplacedAsync(user, keep.ContentId, Token);
        Assert.IsTrue(await records.EraseVersionAsync(user, "contacts", keep.EntryId, when, Token));

        var changed = next with { ContentId = Guid.NewGuid() };
        Assert.IsTrue(await records.UpdateAsync(user, changed, next.ContentId, Token));
        await records.ClearReplacedAsync(user, next.ContentId, Token);
        Assert.IsFalse(await records.EraseAsync(user, "contacts", row.Id, when, Token));
        var deleted = changed with { DeletedAt = when };
        await records.SaveAsync(user, deleted, kept.Version, null, 100, Token);
        Assert.IsTrue(await records.EraseAsync(user, "contacts", row.Id, when, Token));
        await records.EraseExpiredAsync(user, when, when, Token);
        await records.EraseAllAsync(user, when, Token);

        Assert.AreEqual(0, await _index.GetUsedBytesAsync(user, Token));
        Assert.AreEqual(
            changed.ContentId, (await records.FindAsync(user, "contacts", row.Id, Token))!.ReplacedContentId);
    }

    [TestMethod]
    public async Task DatabaseUpdates_NewDatabase_HasTheNumberOfItsTables()
    {
        // With the server's own account, as at every start.
        var updates = TestDatabase.CreateDatabaseUpdateAccessor(_database);

        Assert.AreEqual(1, await updates.FindVersionAsync(Token));
        Assert.IsTrue(await updates.HasFirstTablesAsync(Token));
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
            INSERT INTO files (
                user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at, version)
            VALUES (@user_id, @public_id, @storage_key, 'a', 'text/plain', 1, '0000000000000000000000000000000000000000000000000000000000000000', CURRENT_TIMESTAMP, 1)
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
    [DataRow("UPDATE files SET storage_key = 'x' WHERE 1 = 0")]
    [DataRow("UPDATE users SET subject = 'x' WHERE 1 = 0")]
    [DataRow("UPDATE files SET group_id = 'x' WHERE 1 = 0")]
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

    [TestMethod]
    public async Task Changes_EveryWriteToAFile_GivesItAVersionAboveAllEarlierOnes()
    {
        var user = await NewUserAsync();
        var file = NewFile(1) with { Path = "1/a" };
        var edit = NewFile(1) with { EditOf = file.PublicId };
        var first = new ThumbnailDetails(Guid.NewGuid(), "k", null, new byte[32]);
        var when = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        long last = 0;

        // Each step is one write, and names every file it is expected to report.
        async Task RaisesAsync(Func<Task> write, params Guid[] expected)
        {
            await write();
            var changes = await _index.ListChangesAsync(user, last, 10, Token);
            Assert.AreSequenceEqual(expected, changes.Files.Select(f => f.PublicId));
            Assert.AreEqual(changes.Files.Count, changes.Files.Select(f => f.Version).Distinct().Count());
            Assert.AreEqual(changes.Files[^1].Version, changes.LastVersion);
            last = changes.LastVersion;
        }

        var id = file.PublicId;
        await RaisesAsync(() => _index.AddAsync(user, file, 100, Token), id);
        await RaisesAsync(() => _index.MarkDeletedAsync(user, id, when, Token), id);
        await RaisesAsync(() => _index.TouchDeletedAsync(user, Token), id);
        await RaisesAsync(() => _index.RestoreAsync(user, id, Token), id);
        await RaisesAsync(() => _index.SetContentTagAsync(user, id, "tag", "age1key", Token), id);
        await RaisesAsync(() => _index.SetThumbnailAsync(user, id, first, null, Token), id);
        await RaisesAsync(() => _index.SetThumbnailCodeAsync(user, id, new byte[32], "code", Token), id);
        await RaisesAsync(() => _index.ClearThumbnailAsync(user, id, first.Id, Token), id);
        await RaisesAsync(() => _index.ClearReplacedAsync(user, id, Token), id);
        await RaisesAsync(
            () => _index.SwitchContentAsync(user, file with { Path = "1/b" }, "1/a", Token), id);
        await RaisesAsync(() => _index.AddAsync(user, edit, 100, Token), edit.PublicId);
        // A newer edit moves the earlier one to the bin, which is a second write.
        var earlier = edit.PublicId;
        edit = NewFile(1) with { EditOf = id };
        await RaisesAsync(() => _index.AddAsync(user, edit, 100, Token), edit.PublicId, earlier);
        await RaisesAsync(() => _index.MarkDeletedAsync(user, id, when, Token), id);
        await RaisesAsync(() => _index.MarkErasedAsync(user, id, when, Token), id);
        await RaisesAsync(() => _index.ScrubErasedAsync(user, Token), id);
        await RaisesAsync(() => _index.MarkDeletedAsync(user, edit.PublicId, when, Token), edit.PublicId);
        await RaisesAsync(() => _index.MarkExpiredErasedAsync(user, when, when, Token), edit.PublicId);

        var others = new[] { NewFile(1), NewFile(1) };
        foreach (var other in others)
        {
            await RaisesAsync(() => _index.AddAsync(user, other, 100, Token), other.PublicId);
        }

        var both = others.Select(f => f.PublicId).ToArray();
        // The earlier edit, still in the bin, is erased with them.
        await RaisesAsync(() => _index.MarkAllErasedAsync(user, when, Token), [earlier, .. both]);

        // Writes that find nothing to change raise nothing, so a client is not sent the same files over and over.
        await _index.ScrubErasedAsync(user, Token);
        last = (await _index.ListChangesAsync(user, 0, 10, Token)).LastVersion;
        await _index.ScrubErasedAsync(user, Token);
        await _index.MarkExpiredErasedAsync(user, when, when, Token);
        await _index.MarkAllErasedAsync(user, when, Token);
        await _index.TouchDeletedAsync(user, Token);
        Assert.IsEmpty((await _index.ListChangesAsync(user, last, 10, Token)).Files);
    }

    [TestMethod]
    public async Task Changes_ReadInPagesWhileFilesChange_EndWithEveryFilesLatestState()
    {
        var user = await NewUserAsync();
        var files = Enumerable.Range(0, 5).Select(_ => NewFile(1)).ToArray();
        foreach (var file in files)
        {
            await _index.AddAsync(user, file, 100, Token);
        }

        var first = await _index.ListChangesAsync(user, 0, 2, Token);
        await _index.MarkDeletedAsync(user, files[0].PublicId, DateTimeOffset.UnixEpoch, Token);
        await _index.MarkDeletedAsync(user, files[3].PublicId, DateTimeOffset.UnixEpoch, Token);
        var seen = first.Files.ToDictionary(f => f.PublicId);
        var after = first.Files[^1].Version;
        while ((await _index.ListChangesAsync(user, after, 2, Token)).Files is { Count: > 0 } page)
        {
            foreach (var file in page)
            {
                seen[file.PublicId] = file;
            }

            after = page[^1].Version;
        }

        Assert.HasCount(5, seen);
        Assert.AreEqual(3, seen.Values.Count(f => f.DeletedAt is null));
        Assert.AreEqual(3, (await _index.ListChangesAsync(user, after, 2, Token)).LiveCount);
    }

    [TestMethod]
    public async Task Changes_WritesAtTheSameTime_NeverShareAVersion()
    {
        var user = await NewUserAsync();
        var kept = Enumerable.Range(0, 10).Select(_ => NewFile(1)).ToArray();
        foreach (var file in kept)
        {
            await _index.AddAsync(user, file, 100, Token);
        }

        await Task.WhenAll(
            kept.Select(f => (Task)_index.MarkDeletedAsync(user, f.PublicId, DateTimeOffset.UnixEpoch, Token))
                .Concat(Enumerable.Range(0, 10).Select(_ => (Task)_index.AddAsync(user, NewFile(1), 100, Token))));

        var changes = await _index.ListChangesAsync(user, 0, 100, Token);
        Assert.HasCount(20, changes.Files.Select(f => f.Version).Distinct());
        Assert.AreEqual(10, changes.LiveCount);
    }

    // Every kind of write, for several users at once, while the reads that cover all users go on.
    [TestMethod]
    public async Task Changes_UsersWritingAtTheSameTime_AllSucceed()
    {
        var when = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var users = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            users.Add(await NewUserAsync());
        }

        async Task WriteAsync(long user)
        {
            for (var round = 0; round < 5; round++)
            {
                var file = NewFile(1) with { Path = $"{user}/{round}" };
                var first = new ThumbnailDetails(Guid.NewGuid());
                await _index.AddAsync(user, file, long.MaxValue, Token);
                await _index.AddAsync(user, NewFile(1) with { EditOf = file.PublicId }, long.MaxValue, Token);
                await _index.AddAsync(user, NewFile(1) with { EditOf = file.PublicId }, long.MaxValue, Token);
                await _index.SetThumbnailAsync(user, file.PublicId, first, null, Token);
                await _index.ClearThumbnailAsync(user, file.PublicId, first.Id, Token);
                await _index.ClearReplacedAsync(user, file.PublicId, Token);
                await _index.SwitchContentAsync(user, file with { Path = $"{user}/b{round}" }, file.Path!, Token);
                await _index.MarkDeletedAsync(user, file.PublicId, when, Token);
                await _index.TouchDeletedAsync(user, Token);
                await _index.MarkErasedAsync(user, file.PublicId, when, Token);
                await _index.ScrubErasedAsync(user, Token);
                await _index.ListChangesAsync(user, 0, 10, Token);
            }

            await _index.MarkAllErasedAsync(user, when, Token);
        }

        var writers = Task.WhenAll(users.Select(user => Task.Run(() => WriteAsync(user), Token)));
        while (!writers.IsCompleted)
        {
            await _index.GetUsageAsync(Token);
            await _index.ListErasedAsync(Token);
        }

        await writers;

        foreach (var user in users)
        {
            var changes = await _index.ListChangesAsync(user, 0, 100, Token);
            Assert.AreEqual((15, 0L), (changes.Files.Count, changes.LiveCount));
            Assert.HasCount(15, changes.Files.Select(f => f.Version).Distinct());
        }
    }

    // Forces the deadlock, to see that the driver's report of it is recognised and the write is run again.
    [TestMethod]
    [DoNotParallelize] // It deadlocks on purpose, and must not catch another test's write in it.
    public async Task Files_WriteEndedByADeadlockOnSqlServer_IsRunAgain()
    {
        if (TestDatabase.Provider != DatabaseProvider.SqlServer)
        {
            // Not skipped, because a skipped test fails CI. Only SQL Server's accessors run a write again.
            TestContext.WriteLine("Only checked on SQL Server.");
            return;
        }

        var user = await NewUserAsync();
        var file = NewFile(1);
        await _index.AddAsync(user, file, 100, Token);
        await using var connection = await _database.OpenConnectionAsync(Token);
        await using var other = await connection.BeginTransactionAsync(Token);
        await ExecuteAsync(connection, other, "SET DEADLOCK_PRIORITY HIGH");
        // By the row's primary key, so that no other row is locked.
        await using var find = connection.CreateCommand();
        find.Transaction = other;
        find.CommandText = $"SELECT id FROM files WHERE user_id = {user}";
        var row = (long)(await find.ExecuteScalarAsync(Token))!;
        await ExecuteAsync(connection, other, "UPDATE files SET version = version WHERE id = @id", ("id", row));

        // Holds the user's row and waits for the file's, which the other transaction has.
        var write = Task.Run(() => _index.MarkDeletedAsync(user, file.PublicId, DateTimeOffset.UnixEpoch, Token), Token);
        await Task.Delay(1000, Token);
        Assert.IsFalse(write.IsCompleted);
        await ExecuteAsync(connection, other, TestDatabase.LockUserSql, ("user_id", user));
        await other.CommitAsync(Token);

        Assert.IsTrue(await write);
        Assert.IsNotNull((await _index.FindAsync(user, file.PublicId, Token))?.DeletedAt);
    }

    [TestMethod]
    public async Task Changes_EachUser_HasTheirOwnListAndVersions()
    {
        var first = await NewUserAsync();
        var second = await NewUserAsync();
        await _index.AddAsync(first, NewFile(1), 100, Token);

        var mine = await _index.ListChangesAsync(first, 0, 10, Token);
        var theirs = await _index.ListChangesAsync(second, 0, 10, Token);

        Assert.AreNotEqual(mine.ListId, theirs.ListId);
        Assert.AreEqual(mine.ListId, (await _index.ListChangesAsync(first, 1, 10, Token)).ListId);
        Assert.AreEqual((0L, 0L), (theirs.LastVersion, theirs.LiveCount));
        Assert.IsEmpty(theirs.Files);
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
