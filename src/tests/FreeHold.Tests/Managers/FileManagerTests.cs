using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FreeHold.Tests.Managers;

[TestClass]
[TestCategory("Unit")]
public sealed class FileManagerTests
{
    private const long UserId = 7;
    private const long MaxFileBytes = 100;
    private const long MaxUserBytes = 1000;

    private static readonly UserIdentity Caller = new("https://issuer.test", "subject-1");
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly byte[] Bytes = [1, 2, 3, 4];

    private readonly Mock<IUserAccessor> _users = new();
    private readonly Mock<IFileIndexAccessor> _index = new();
    private readonly Mock<IFileContentAccessor> _contents = new();
    private readonly Mock<IThumbnailAccessor> _thumbnails = new();
    private readonly Mock<IRecordAccessor> _records = new();
    private readonly Mock<IFolderAccessor> _folders = new();
    private readonly Mock<TimeProvider> _time = new();
    private readonly FileManager _manager;

    public FileManagerTests()
    {
        _time.Setup(t => t.GetUtcNow()).Returns(Now);
        SetUser(new UserRecord(UserId, null));
        _users.Setup(u => u.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new UserRecord(UserId, null)]);
        SetStaged(Bytes.Length, SHA256.HashData(Bytes));
        SetupCommit().ReturnsAsync("7/Undated/a.jpg");
        SetAdd(AddFileOutcome.Added);
        SetFolderUsable(true);
        _folders.Setup(f => f.ListAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _manager = new FileManager(
            _users.Object,
            _index.Object,
            _contents.Object,
            _thumbnails.Object,
            new LibraryPathEngine(),
            new AgeEngine(),
            new Mock<IReplacedCopyEngine>().Object,
            new LimitEngine(_users.Object, new UploadLimits(MaxFileBytes, MaxUserBytes)),
            new BinRetention(TimeSpan.FromDays(30)),
            new RemovedRetention(TimeSpan.FromDays(10)),
            _records.Object,
            _folders.Object,
            new AccessSettings(["boss"], ["boss@example.test"], true),
            new UploadRetention(TimeSpan.FromDays(7)),
            _time.Object,
            NullLogger<FileManager>.Instance);
    }

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task UploadAsync_NewFile_StoresContentBeforeAddingItToTheIndex()
    {
        var order = new List<string>();
        FileRecord? added = null;
        SetupCommit().Callback(() => order.Add("commit")).ReturnsAsync("7/Undated/a.jpg");
        _index.Setup(i => i.AddAsync(
                UserId, It.IsAny<FileRecord>(), MaxUserBytes, It.IsAny<CancellationToken>()))
            .Callback((long _, FileRecord file, long _, CancellationToken _) =>
            {
                order.Add("add");
                added = file;
            })
            .ReturnsAsync(AddFileOutcome.Added);
        var request = Request();

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Created, result.Outcome);
        Assert.AreEqual(
            new StoredFile(request.FileId, "a.jpg", "image/jpeg", Bytes.Length, request.Sha256, Now, Folder: "Undated"),
            result.File);
        Assert.AreSequenceEqual(new[] { "commit", "add" }, order);
        Assert.IsNotNull(added);
        Assert.AreNotEqual(request.FileId, added.StorageKey);
        Assert.AreEqual("7/Undated/a.jpg", added.Path);
        _contents.Verify(
            c => c.CommitAsync(added.StorageKey, "7/Undated", "a.jpg", false, It.IsAny<CancellationToken>()), Times.Once);
        VerifyDeleted(Times.Never());
    }

    [TestMethod]
    public async Task UploadAsync_PhotoWithItsDate_GoesToThatMonthAndKeepsItsGroup()
    {
        var takenAt = new DateTimeOffset(2026, 3, 31, 23, 30, 0, TimeSpan.FromHours(-5));
        var group = Guid.NewGuid();

        var result = await _manager.UploadAsync(
            Request() with { TakenAt = takenAt, GroupId = group }, TestContext.CancellationToken);

        Assert.AreEqual(takenAt, result.File?.TakenAt);
        Assert.AreEqual(group, result.File?.GroupId);
        _contents.Verify(
            c => c.CommitAsync(It.IsAny<Guid>(), "7/2026/03", "a.jpg", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task UploadAsync_FileOverLimit_IsRefusedWithoutTouchingStorage()
    {
        var result = await _manager.UploadAsync(
            Request() with { Length = MaxFileBytes + 1 }, TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.FileTooLarge, LimitBytes: MaxFileBytes), result);
        VerifyNothingStaged();
    }

    [TestMethod]
    [DataRow(996L, UploadOutcome.Created)]
    [DataRow(997L, UploadOutcome.UserLimitReached)]
    [DataRow(5000L, UploadOutcome.UserLimitReached)]
    public async Task UploadAsync_ByUsedSpace_AllowsExactlyUpToTheLimit(long used, UploadOutcome expected)
    {
        _index.Setup(i => i.GetUsedBytesAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(used);

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(expected, result.Outcome);
        if (expected == UploadOutcome.UserLimitReached)
        {
            Assert.AreEqual(MaxUserBytes, result.LimitBytes);
            VerifyNothingStaged();
        }
    }

    [TestMethod]
    public async Task UploadAsync_UserHasOwnLimit_UsesItInsteadOfTheDefault()
    {
        SetUser(new UserRecord(UserId, 3));

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: 3), result);
    }

    [TestMethod]
    public async Task UploadAsync_LimitReachedByAnotherUploadMeanwhile_RemovesTheContent()
    {
        SetAdd(AddFileOutcome.LimitReached);

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: MaxUserBytes), result);
        VerifyDeleted(Times.Once());
    }

    [TestMethod]
    public async Task UploadAsync_SameFileAgain_ReturnsTheStoredFile()
    {
        var request = Request();
        SetFound(Record(request.FileId, Bytes));

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.AlreadyStored, result.Outcome);
        Assert.AreEqual(request.FileId, result.File?.Id);
        VerifyNothingStaged();
    }

    [TestMethod]
    [DataRow(new byte[] { 9, 9, 9, 9 })]
    [DataRow(new byte[] { 1, 2, 3 })]
    public async Task UploadAsync_IdHasDifferentContent_ReturnsConflict(byte[] stored)
    {
        var request = Request();
        SetFound(Record(request.FileId, stored));

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.Conflict), result);
        VerifyNothingStaged();
    }

    [TestMethod]
    [DataRow(new byte[] { 1, 2, 3, 4 }, UploadOutcome.AlreadyStored)]
    [DataRow(new byte[] { 9, 9, 9, 9 }, UploadOutcome.Conflict)]
    [DataRow(null, UploadOutcome.Conflict)]
    public async Task UploadAsync_SameIdFinishedFirstElsewhere_RemovesOwnContent(
        byte[]? winner, UploadOutcome expected)
    {
        var request = Request();
        SetAdd(AddFileOutcome.IdAlreadyUsed);
        _index.SetupSequence(i => i.FindAsync(UserId, request.FileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FileRecord?)null)
            .ReturnsAsync(winner is null ? null : Record(request.FileId, winner));

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(expected, result.Outcome);
        VerifyDeleted(Times.Once());
    }

    [TestMethod]
    [DataRow(3, true)]
    [DataRow(4, false)]
    public async Task UploadAsync_ReceivedContentDiffers_RemovesItAndReportsMismatch(int length, bool sameHash)
    {
        SetStaged(length, sameHash ? SHA256.HashData(Bytes) : SHA256.HashData([0]));

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.ContentMismatch), result);
        VerifyDeleted(Times.Once());
        VerifyNothingAdded();
    }

    [TestMethod]
    public async Task UploadAsync_StorageFull_RemovesTheContentAndReportsIt()
    {
        SetStageFailure(new StorageFullException());

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(new UploadResult(UploadOutcome.ServerStorageFull), result);
        VerifyDeleted(Times.Once());
    }

    [TestMethod]
    public async Task UploadAsync_ClientDisconnects_RemovesTheContentAndRethrows()
    {
        SetStageFailure(new IOException("connection reset"));

        await Assert.ThrowsExactlyAsync<IOException>(
            () => _manager.UploadAsync(Request(), TestContext.CancellationToken));

        VerifyDeleted(Times.Once());
        VerifyNothingAdded();
    }

    [TestMethod]
    public async Task UploadAsync_CleanupFails_StillReportsTheOriginalResult()
    {
        SetStaged(Bytes.Length, SHA256.HashData([0]));
        _contents.Setup(c => c.DeleteAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("busy"));

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.ContentMismatch, result.Outcome);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 0)]
    public async Task UploadAsync_IndexFails_RemovesContentOnlyWhenConfirmedUnused(bool inUse, int deletes)
    {
        SetAddFailure();
        _index.Setup(i => i.IsContentInUseAsync(UserId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inUse);

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => _manager.UploadAsync(Request(), TestContext.CancellationToken));

        VerifyDeleted(Times.Exactly(deletes));
    }

    [TestMethod]
    public async Task UploadAsync_IndexFailsAndCannotConfirm_KeepsTheContent()
    {
        SetAddFailure();
        _index.Setup(i => i.IsContentInUseAsync(UserId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataStoreException("down", new TimeoutException()));

        await Assert.ThrowsExactlyAsync<DataStoreException>(
            () => _manager.UploadAsync(Request(), TestContext.CancellationToken));

        VerifyDeleted(Times.Never());
    }

    [TestMethod]
    public async Task UploadAsync_ClientLeavesAfterContentIsStored_StillAddsTheFile()
    {
        using var client = new CancellationTokenSource();
        SetupCommit().Callback(client.Cancel).ReturnsAsync("7/Undated/a.jpg");

        var result = await _manager.UploadAsync(Request(), client.Token);

        Assert.AreEqual(UploadOutcome.Created, result.Outcome);
        _index.Verify(i => i.AddAsync(UserId, It.IsAny<FileRecord>(), MaxUserBytes, CancellationToken.None));
    }

    [TestMethod]
    [DataRow(2, false)]
    [DataRow(3, true)]
    public async Task ListAsync_ByNumberOfFiles_SaysWhetherThereIsMore(int available, bool more)
    {
        var files = Enumerable.Range(0, available).Select(_ => Record(Guid.NewGuid(), Bytes)).ToList();
        _index.Setup(i => i.ListAsync(UserId, null, 3, null, It.IsAny<CancellationToken>())).ReturnsAsync(files);

        var page = await _manager.ListAsync(Caller, null, 2, cancellationToken: TestContext.CancellationToken);

        Assert.IsNotNull(page);
        Assert.AreSequenceEqual(files.Take(2).Select(f => f.PublicId), page.Files.Select(f => f.Id));
        Assert.AreEqual(more ? files[1].PublicId : null, page.Next);
    }

    [TestMethod]
    public async Task ListAsync_AfterOwnFile_ContinuesFromIt()
    {
        var after = Record(Guid.NewGuid(), Bytes);
        SetFound(after);
        _index.Setup(i => i.ListAsync(UserId, after.PublicId, 3, null, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var page = await _manager.ListAsync(Caller, after.PublicId, 2, cancellationToken: TestContext.CancellationToken);

        Assert.IsNotNull(page);
        Assert.IsEmpty(page.Files);
        Assert.IsNull(page.Next);
    }

    [TestMethod]
    public async Task ListAsync_AfterUnknownFile_ReturnsNull()
    {
        Assert.IsNull(await _manager.ListAsync(Caller, Guid.NewGuid(), 2, cancellationToken: TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ListAsync_NewUser_HasNoFilesAndIsNotCreated(bool withAfter)
    {
        SetUser(null);

        var page = await _manager.ListAsync(
            Caller, withAfter ? Guid.NewGuid() : null, 2, cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual(withAfter, page is null);
        Assert.IsEmpty(page?.Files ?? []);
        _users.Verify(
            u => u.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public async Task DownloadAsync_OwnFile_ReturnsItsContent()
    {
        var file = Record(Guid.NewGuid(), Bytes);
        SetFound(file);
        using var content = new MemoryStream(Bytes);
        _contents.Setup(c => c.OpenAsync(file.StorageKey, file.Path, It.IsAny<CancellationToken>())).ReturnsAsync(content);

        var download = await _manager.DownloadAsync(Caller, file.PublicId, TestContext.CancellationToken);

        Assert.AreSame(content, download?.Content);
        Assert.AreEqual(file.PublicId, download?.File.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DownloadAsync_NoSuchFileForThisUser_ReturnsNull(bool knownUser)
    {
        SetUser(knownUser ? new UserRecord(UserId, null) : null);

        Assert.IsNull(await _manager.DownloadAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));
        _contents.Verify(c => c.OpenAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task DeleteAsync_StoredFile_MovesItToTheBinAndKeepsItsContent()
    {
        var file = Record(Guid.NewGuid(), Bytes);
        SetFound(file);

        Assert.IsTrue(await _manager.DeleteAsync(Caller, file.PublicId, TestContext.CancellationToken));

        _index.Verify(
            i => i.MarkDeletedAsync(UserId, file.PublicId, Now, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNothingErased();
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task DeleteAsync_AlreadyDeleted_LeavesItsTimeAlone(bool erased, bool expected)
    {
        var file = Binned(erased);

        Assert.AreEqual(expected, await _manager.DeleteAsync(Caller, file.PublicId, TestContext.CancellationToken));

        VerifyNothingMarked();
    }

    [TestMethod]
    public async Task DeleteAsync_UnknownFile_ChangesNothing()
    {
        Assert.IsFalse(await _manager.DeleteAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));

        VerifyNothingMarked();
    }

    [TestMethod]
    public async Task RestoreAsync_InTheBin_TakesItOut()
    {
        var file = Binned();
        _index.Setup(i => i.RestoreAsync(UserId, file.PublicId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        Assert.IsTrue(await _manager.RestoreAsync(Caller, file.PublicId, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task RestoreAsync_ErasedMeanwhileOrBefore_Fails()
    {
        var file = Binned();
        Assert.IsFalse(await _manager.RestoreAsync(Caller, file.PublicId, TestContext.CancellationToken));

        var erased = Binned(erased: true);
        Assert.IsFalse(await _manager.RestoreAsync(Caller, erased.PublicId, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task RestoreAsync_NotDeleted_HasNothingToDo()
    {
        var file = Record(Guid.NewGuid(), Bytes);
        SetFound(file);

        Assert.IsTrue(await _manager.RestoreAsync(Caller, file.PublicId, TestContext.CancellationToken));

        _index.Verify(
            i => i.RestoreAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task EraseAsync_InTheBin_MarksItThenErasesItsContent()
    {
        var file = Binned();
        var steps = new List<string>();
        _index.Setup(i => i.MarkErasedAsync(UserId, file.PublicId, Now, It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("mark"))
            .ReturnsAsync(true);
        _contents.Setup(c => c.EraseAsync(file.StorageKey, file.Path, CancellationToken.None))
            .Callback(() => steps.Add("erase"))
            .Returns(Task.CompletedTask);

        Assert.IsTrue(await _manager.EraseAsync(Caller, file.PublicId, TestContext.CancellationToken));

        Assert.AreSequenceEqual(new[] { "mark", "erase" }, steps);
    }

    [TestMethod]
    public async Task EraseAsync_RestoredMeanwhile_KeepsTheContent()
    {
        var file = Binned();

        Assert.IsFalse(await _manager.EraseAsync(Caller, file.PublicId, TestContext.CancellationToken));

        VerifyNothingErased();
    }

    [TestMethod]
    public async Task EraseAsync_Repeated_FinishesErasing()
    {
        var file = Binned(erased: true);

        Assert.IsTrue(await _manager.EraseAsync(Caller, file.PublicId, TestContext.CancellationToken));

        _contents.Verify(c => c.EraseAsync(file.StorageKey, file.Path, CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task EraseAsync_NotInTheBin_ChangesNothing()
    {
        var file = Record(Guid.NewGuid(), Bytes);
        SetFound(file);

        Assert.IsFalse(await _manager.EraseAsync(Caller, file.PublicId, TestContext.CancellationToken));

        VerifyNothingErased();
    }

    [TestMethod]
    public async Task ListDeletedAsync_SaysWhenEachWillBeErased()
    {
        var file = Record(Guid.NewGuid(), Bytes) with { DeletedAt = Now };
        _index.Setup(i => i.ListDeletedAsync(UserId, null, 11, It.IsAny<CancellationToken>())).ReturnsAsync([file]);

        var page = await _manager.ListDeletedAsync(Caller, null, 10, TestContext.CancellationToken);

        Assert.IsNotNull(page);
        Assert.AreEqual(Now.AddDays(30), Assert.ContainsSingle(page.Files).EraseAt);
    }

    [TestMethod]
    public async Task ListDeletedAsync_AfterSomeoneElsesFile_ReturnsNull() =>
        Assert.IsNull(
            await _manager.ListDeletedAsync(Caller, Guid.NewGuid(), 10, TestContext.CancellationToken));

    [TestMethod]
    public async Task EmptyBinAsync_ErasesEveryBatch()
    {
        var full = Enumerable.Range(0, 100)
            .Select(_ => Record(Guid.NewGuid(), Bytes) with { DeletedAt = Now }).ToList();
        var last = Record(Guid.NewGuid(), Bytes) with { DeletedAt = Now };
        _index.SetupSequence(i => i.ListDeletedAsync(UserId, null, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(full)
            .ReturnsAsync([last]);
        _index.Setup(i => i.MarkErasedAsync(UserId, It.IsAny<Guid>(), Now, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _index.Setup(i => i.FindAsync(UserId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long _, Guid id, CancellationToken _) => Record(id, Bytes) with { ErasedAt = Now });

        await _manager.EmptyBinAsync(Caller, TestContext.CancellationToken);

        _contents.Verify(
            c => c.EraseAsync(It.IsAny<Guid>(), It.IsAny<string?>(), CancellationToken.None), Times.Exactly(101));
    }

    [TestMethod]
    [DataRow("boss", null, false)]
    [DataRow("someone", "Boss@example.test", false)]
    [DataRow("someone", "other@example.test", true)]
    public async Task EraseExpiredAsync_RemovedLongAgo_IsErasedUnlessNamedAnAdmin(
        string subject, string? email, bool erased)
    {
        var user = new UserRecord(
            UserId, null, Status: UserStatus.Removed, Email: email, StatusChangedAt: Now.AddDays(-11),
            Subject: subject);
        _users.Setup(u => u.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync([user]);
        _index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await _manager.EraseExpiredAsync(TestContext.CancellationToken);

        _index.Verify(
            i => i.MarkAllErasedAsync(UserId, Now, It.IsAny<CancellationToken>()), erased ? Times.Once() : Times.Never());
        _users.Verify(
            u => u.SetStatusAsync(UserId, UserStatus.Approved, Now, It.IsAny<CancellationToken>()),
            erased ? Times.Never() : Times.Once());
    }

    [TestMethod]
    public async Task UploadAsync_KeyStoredWhileTheFileArrived_IsRefusedAndRemoved()
    {
        SetAdd(AddFileOutcome.EncryptionRequired);

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.EncryptionRequired, result.Outcome);
        _contents.Verify(
            c => c.DeleteAsync(It.IsAny<Guid>(), "7/Undated/a.jpg", CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task EraseExpiredAsync_MarksWhatIsOldThenErasesEvenPastAFailure()
    {
        var first = new DeletedContent(Guid.NewGuid(), "7/Undated/a.jpg");
        var second = new DeletedContent(Guid.NewGuid(), null);
        _index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        _contents.Setup(c => c.EraseAsync(first.StorageKey, first.Path, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException());

        await _manager.EraseExpiredAsync(TestContext.CancellationToken);

        _index.Verify(
            i => i.MarkExpiredErasedAsync(UserId, Now.AddDays(-30), Now, It.IsAny<CancellationToken>()), Times.Once);
        _contents.Verify(c => c.EraseAsync(second.StorageKey, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task DeleteAsync_UnknownUser_ChangesNothing()
    {
        SetUser(null);
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserRecord?)null);

        Assert.IsFalse(await _manager.DeleteAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));

        VerifyNothingMarked();
        VerifyNothingErased();

        Assert.IsFalse(await _manager.RestoreAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));
        Assert.IsFalse(await _manager.EraseAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));
        await _manager.EmptyBinAsync(Caller, TestContext.CancellationToken);
        var page = await _manager.ListDeletedAsync(Caller, null, 10, TestContext.CancellationToken);
        Assert.IsEmpty(page!.Files);
        Assert.IsNull(
            await _manager.ListDeletedAsync(Caller, Guid.NewGuid(), 10, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task DeletedFile_CannotBeDownloadedOrItsIdUsedAgain()
    {
        var request = Request();
        SetFound(Record(request.FileId, Bytes) with { DeletedAt = Now });

        Assert.IsNull(await _manager.DownloadAsync(Caller, request.FileId, TestContext.CancellationToken));
        var upload = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Conflict, upload.Outcome);
    }

    private static UploadRequest Request() =>
        new(Caller, Guid.NewGuid(), "a.jpg", "image/jpeg", Bytes.Length, SHA256.HashData(Bytes), Stream.Null);

    private static FileRecord Record(Guid id, byte[] content) =>
        new(id, Guid.NewGuid(), "a.jpg", "image/jpeg", content.Length, SHA256.HashData(content), Now);

    private void SetUser(UserRecord? user)
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        if (user is not null)
        {
            _users.Setup(u => u.GetOrCreateAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
                .ReturnsAsync(user);
        }
    }

    [TestMethod]
    public async Task UploadAsync_Continued_PassesTheOffsetAndWholeLengthOn()
    {
        var request = Request() with { Offset = 3 };

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Created, result.Outcome);
        _contents.Verify(
            c => c.StageAsync(
                UserId, request.FileId, It.IsAny<Guid>(), request.Content, 3, Bytes.Length,
                TestContext.CancellationToken),
            Times.Once);
    }

    [TestMethod]
    public async Task UploadAsync_StoppedArriving_IsReportedAndNothingAdded()
    {
        SetStageFailure(new UploadStalledException());

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Stalled, result.Outcome);
        VerifyNothingAdded();
    }

    [TestMethod]
    public async Task UploadAsync_AlreadyBeingReceived_IsReported()
    {
        SetStageFailure(new UploadInProgressException());

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.UploadInProgress, result.Outcome);
        VerifyNothingAdded();
    }

    [TestMethod]
    public async Task UploadAsync_WrongOffset_SaysWhereItStopped()
    {
        SetStageFailure(new OffsetMismatchException(2));

        var result = await _manager.UploadAsync(Request() with { Offset = 3 }, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.OffsetMismatch, result.Outcome);
        Assert.AreEqual(2, result.OffsetBytes);
        VerifyNothingAdded();
    }

    [TestMethod]
    [DataRow(true, 2, 1)]
    [DataRow(true, 0, 0)]
    [DataRow(false, 2, 0)]
    public async Task UploadAsync_EndsWithAPartialLeft_RemovesItOnlyWhenTheFileIsStored(
        bool stored, long left, int discards)
    {
        var request = Request();
        SetStageFailure(new UploadStalledException());
        _contents.Setup(c => c.GetReceivedLengthAsync(UserId, request.FileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(left);

        // Not stored when the upload began. Another request may have stored it by the time this one ends.
        _index.SetupSequence(i => i.FindAsync(UserId, request.FileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FileRecord?)null)
            .ReturnsAsync(stored ? Record(request.FileId, Bytes) : null);

        var result = await _manager.UploadAsync(request, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Stalled, result.Outcome);
        _contents.Verify(
            c => c.DiscardUploadAsync(UserId, request.FileId, It.IsAny<CancellationToken>()), Times.Exactly(discards));
    }

    [TestMethod]
    public async Task UploadAsync_RemovingThePartialFails_StillSucceeds()
    {
        _contents.Setup(c => c.GetReceivedLengthAsync(UserId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk"));

        var result = await _manager.UploadAsync(Request(), TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.Created, result.Outcome);
    }

    [TestMethod]
    public async Task GetUploadOffsetAsync_IncompleteUpload_IsWhatHasArrived()
    {
        var id = Guid.NewGuid();
        _contents.Setup(c => c.GetReceivedLengthAsync(UserId, id, TestContext.CancellationToken)).ReturnsAsync(3);

        Assert.AreEqual(3, await _manager.GetUploadOffsetAsync(Caller, id, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false, 4)]
    [DataRow(true, 0)]
    public async Task GetUploadOffsetAsync_StoredFile_IsItsSizeUnlessDeleted(bool deleted, long expected)
    {
        var file = Record(Guid.NewGuid(), Bytes) with { DeletedAt = deleted ? Now : null };
        SetFound(file);

        Assert.AreEqual(
            expected, await _manager.GetUploadOffsetAsync(Caller, file.PublicId, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task GetUploadOffsetAsync_UnknownUser_IsZero()
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserRecord?)null);

        Assert.AreEqual(
            0, await _manager.GetUploadOffsetAsync(Caller, Guid.NewGuid(), TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EraseExpiredAsync_RemovesAbandonedUploads_AndCarriesOnWhenThatFails(bool fails)
    {
        _index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var setup = _contents.Setup(c => c.DeleteAbandonedAsync(Now.AddDays(-7), TestContext.CancellationToken));
        if (fails)
        {
            setup.ThrowsAsync(new IOException("busy"));
        }

        await _manager.EraseExpiredAsync(TestContext.CancellationToken);

        _contents.Verify(c => c.DeleteAbandonedAsync(Now.AddDays(-7), TestContext.CancellationToken), Times.Once);
        _index.Verify(i => i.ListErasedAsync(TestContext.CancellationToken), Times.Once);
    }

    private FileRecord Binned(bool erased = false)
    {
        var file = Record(Guid.NewGuid(), Bytes) with { DeletedAt = Now, ErasedAt = erased ? Now : null };
        SetFound(file);
        return file;
    }

    private void SetFound(FileRecord file) =>
        _index.Setup(i => i.FindAsync(UserId, file.PublicId, It.IsAny<CancellationToken>())).ReturnsAsync(file);

    private void SetStaged(long length, byte[] sha256) =>
        SetupStage().ReturnsAsync(new StagedContent(length, sha256));

    private void SetFolderUsable(bool usable) =>
        _contents.Setup(c => c.IsFolderUsableAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(usable);

    private void SetStageFailure(Exception exception) => SetupStage().ThrowsAsync(exception);

    private Moq.Language.Flow.ISetup<IFileContentAccessor, Task<StagedContent>> SetupStage() =>
        _contents.Setup(c => c.StageAsync(
            It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<long>(),
            It.IsAny<long>(), It.IsAny<CancellationToken>()));

    private Moq.Language.Flow.ISetup<IFileContentAccessor, Task<string>> SetupCommit() =>
        _contents.Setup(c => c.CommitAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()));

    private void SetAdd(AddFileOutcome outcome) => SetupAdd().ReturnsAsync(outcome);

    private void SetAddFailure() =>
        SetupAdd().ThrowsAsync(new DataStoreException("lost connection", new TimeoutException()));

    private Moq.Language.Flow.ISetup<IFileIndexAccessor, Task<AddFileOutcome>> SetupAdd() =>
        _index.Setup(i => i.AddAsync(
            It.IsAny<long>(), It.IsAny<FileRecord>(), It.IsAny<long>(), It.IsAny<CancellationToken>()));

    private void VerifyNothingMarked() =>
        _index.Verify(
            i => i.MarkDeletedAsync(
                It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [TestMethod]
    public async Task EraseAsync_InTheBin_ErasesTheThumbnailBeforeTheContent()
    {
        var order = new List<string>();
        var thumbnail = Guid.NewGuid();
        var file = Record(Guid.NewGuid(), Bytes) with
        {
            DeletedAt = Now, ErasedAt = Now, Thumbnail = new ThumbnailDetails(thumbnail, null, null, null),
        };
        _index.Setup(i => i.FindAsync(UserId, file.PublicId, It.IsAny<CancellationToken>())).ReturnsAsync(file);
        _thumbnails.Setup(t => t.DeleteAsync(thumbnail, CancellationToken.None))
            .Callback(() => order.Add("thumbnail"))
            .Returns(Task.CompletedTask);
        _contents.Setup(c => c.EraseAsync(file.StorageKey, file.Path, CancellationToken.None))
            .Callback(() => order.Add("content"))
            .Returns(Task.CompletedTask);

        await _manager.EraseAsync(Caller, file.PublicId, TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { "thumbnail", "content" }, order);
    }

    [TestMethod]
    public async Task EraseExpiredAsync_ThumbnailCannotBeDeleted_KeepsTheContentForNextTime()
    {
        var erased = new DeletedContent(Guid.NewGuid(), "7/Undated/a.jpg", Guid.NewGuid());
        _index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync([erased]);
        _thumbnails.Setup(t => t.DeleteAsync(erased.ThumbnailId!.Value, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("no"));

        await _manager.EraseExpiredAsync(TestContext.CancellationToken);

        VerifyNothingErased();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ListAsync_SaysWhichFilesHaveAThumbnail(bool has)
    {
        var file = Record(Guid.NewGuid(), Bytes) with
        {
            Thumbnail = has ? new ThumbnailDetails(Guid.NewGuid(), null, null, null) : null,
        };
        _index.Setup(i => i.ListAsync(UserId, null, 2, null, It.IsAny<CancellationToken>())).ReturnsAsync([file]);

        var page = await _manager.ListAsync(Caller, null, 1, cancellationToken: TestContext.CancellationToken);

        Assert.IsNotNull(page);
        Assert.AreEqual(has, Assert.ContainsSingle(page.Files).HasThumbnail);
    }

    private void VerifyNothingErased() =>
        _contents.Verify(
            c => c.EraseAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

    // Cleanup must not be stopped by the client leaving, hence no cancellation.
    private void VerifyDeleted(Times times) =>
        _contents.Verify(c => c.DeleteAsync(It.IsAny<Guid>(), It.IsAny<string?>(), CancellationToken.None), times);

    private void VerifyNothingStaged() =>
        _contents.Verify(
            c => c.StageAsync(
                It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<long>(),
                It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private void VerifyNothingAdded() =>
        _index.Verify(
            i => i.AddAsync(
                It.IsAny<long>(), It.IsAny<FileRecord>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [TestMethod]
    public async Task UploadAsync_ChosenFolder_IsKeptThereWhateverTheDate()
    {
        SetupCommit().ReturnsAsync("7/Family/Scans/a.jpg");
        var takenAt = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var result = await _manager.UploadAsync(
            Request() with { Folder = "Family/Scans", TakenAt = takenAt }, TestContext.CancellationToken);

        Assert.AreEqual("Family/Scans", result.File?.Folder);
        _contents.Verify(c => c.CommitAsync(
            It.IsAny<Guid>(), "7/Family/Scans", "a.jpg", true, It.IsAny<CancellationToken>()));
    }

    [TestMethod]
    public async Task UploadAsync_RefusedFolder_TouchesNothing()
    {
        var result = await _manager.UploadAsync(
            Request() with { Folder = "../x" }, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.InvalidFolder, result.Outcome);
        VerifyNothingStaged();
        _users.Verify(
            u => u.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public async Task UploadAsync_UnusableFolder_IsRefusedBeforeTheContentArrives()
    {
        SetFolderUsable(false);

        var result = await _manager.UploadAsync(Request() with { Folder = "x" }, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.FolderUnavailable, result.Outcome);
        VerifyNothingStaged();
    }

    [TestMethod]
    public async Task UploadAsync_FolderTakenWhileArriving_RemovesTheContent()
    {
        SetupCommit().ThrowsAsync(new FolderUnavailableException());

        var result = await _manager.UploadAsync(Request() with { Folder = "x" }, TestContext.CancellationToken);

        Assert.AreEqual(UploadOutcome.FolderUnavailable, result.Outcome);
        VerifyDeleted(Times.Once());
    }

    [TestMethod]
    public async Task ListAsync_OfAFolder_AsksForItWithinTheUsersOwn()
    {
        var file = Record(Guid.NewGuid(), Bytes) with { Path = "7/Family/a.jpg" };
        _index.Setup(i => i.ListAsync(UserId, null, 3, "7/Family", It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);

        var page = await _manager.ListAsync(Caller, null, 2, "Family", cancellationToken: TestContext.CancellationToken);

        Assert.IsNotNull(page);
        Assert.AreEqual("Family", Assert.ContainsSingle(page.Files).Folder);
    }

    [TestMethod]
    public async Task ListFoldersAsync_GivesEveryFolderAndItsParentsOnce()
    {
        _index.Setup(i => i.ListPathsAsync(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["7/a/b/c/1.jpg", "7/a/b/2.jpg", "7/a/b/c/3.jpg", "7/2026/03/4.jpg", "7/5.jpg"]);

        var folders = await _manager.ListFoldersAsync(Caller, TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { "2026", "2026/03", "a", "a/b", "a/b/c" }, folders);
    }

    [TestMethod]
    public async Task ListFoldersAsync_NewUser_HasNone()
    {
        SetUser(null);

        Assert.IsEmpty(await _manager.ListFoldersAsync(Caller, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ChangeDetailsAsync_FileChangedMeanwhile_DropsTheNewCopyOnly()
    {
        var file = Movable();

        var result = await RenameAsync(file);

        Assert.AreEqual(FileDetailsOutcome.Busy, result.Outcome);
        _contents.Verify(c => c.RemoveAsync("7/Family/b.jpg", It.IsAny<CancellationToken>()), Times.Once);
        VerifyDeleted(Times.Never());
    }

    [TestMethod]
    public async Task ChangeDetailsAsync_UnclearWhetherTheRowChanged_KeepsBothCopies()
    {
        var file = Movable();
        SetupSwitch().ThrowsAsync(new DataStoreException("down", new TimeoutException()));

        await Assert.ThrowsExactlyAsync<DataStoreException>(() => RenameAsync(file));

        _contents.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task ChangeDetailsAsync_NoRoom_ChangesNothing()
    {
        var file = Movable();
        SetupLink().ThrowsAsync(new StorageFullException());

        Assert.AreEqual(FileDetailsOutcome.ServerStorageFull, (await RenameAsync(file)).Outcome);
        SetupSwitch().ThrowsAsync(new StorageFullException());
        SetupLink().ReturnsAsync("7/Family/b.jpg");
        Assert.AreEqual(FileDetailsOutcome.ServerStorageFull, (await RenameAsync(file)).Outcome);

        _contents.Verify(c => c.RemoveAsync("7/Family/b.jpg", It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task ChangeDetailsAsync_FolderTaken_IsRefused()
    {
        var file = Movable();
        SetupLink().ThrowsAsync(new FolderUnavailableException());

        Assert.AreEqual(FileDetailsOutcome.FolderUnavailable, (await RenameAsync(file)).Outcome);
    }

    [TestMethod]
    [DataRow(EncryptionState.Converting)]
    [DataRow(EncryptionState.Replacing)]
    [DataRow(EncryptionState.Cancelling)]
    public async Task ChangeDetailsAsync_WhileEncrypting_IsRefused(EncryptionState state)
    {
        var file = Movable();
        SetUser(new UserRecord(UserId, null) { Encryption = state });

        Assert.AreEqual(FileDetailsOutcome.EncryptionInProgress, (await RenameAsync(file)).Outcome);
        _contents.VerifyNoOtherCalls();
    }

    private FileRecord Movable()
    {
        var file = Record(Guid.NewGuid(), Bytes) with { Path = "7/Family/a.jpg" };
        SetFound(file);
        SetupLink().ReturnsAsync("7/Family/b.jpg");
        SetupSwitch().ReturnsAsync(false);
        return file;
    }

    private Task<FileDetailsResult> RenameAsync(FileRecord file) =>
        _manager.ChangeDetailsAsync(
            new FileDetailsChange(Caller, file.PublicId, Name: "b.jpg"), TestContext.CancellationToken);

    private Moq.Language.Flow.ISetup<IFileContentAccessor, Task<string>> SetupLink() =>
        _contents.Setup(c => c.LinkAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()));

    private Moq.Language.Flow.ISetup<IFileIndexAccessor, Task<bool>> SetupSwitch() =>
        _index.Setup(i => i.SwitchContentAsync(
            UserId, It.IsAny<FileRecord>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
}
