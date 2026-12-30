using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FreeHold.Tests.Managers;

[TestClass]
[TestCategory("Unit")]
public sealed class ThumbnailManagerTests
{
    private const long UserId = 7;
    private const long MaxBytes = 10;

    private static readonly UserIdentity Caller = new("https://issuer.test", "subject-1");
    private static readonly Guid FileId = Guid.NewGuid();
    private static readonly byte[] Hash = new byte[32];

    private readonly Mock<IUserAccessor> _users = new();
    private readonly Mock<IFileIndexAccessor> _index = new();
    private readonly Mock<IThumbnailAccessor> _thumbnails = new();
    private static readonly Guid Stored = Guid.NewGuid();
    private readonly Mock<IReplacedCopyEngine> _replaced = new();
    private readonly FileRecord _file = new(
        FileId, Guid.NewGuid(), "a.jpg", "image/jpeg", 4, Hash, new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private readonly MemoryStream _content = new([1, 2, 3]);
    private readonly ThumbnailManager _manager;

    public ThumbnailManagerTests()
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRecord(UserId, null));
        SetFile(_file);
        SetSaved().ReturnsAsync(true);
        SetKept(true);
        _manager = new ThumbnailManager(
            _users.Object,
            _index.Object,
            _thumbnails.Object,
            new AgeEngine(),
            _replaced.Object,
            new ThumbnailLimits(MaxBytes),
            NullLogger<ThumbnailManager>.Instance);
    }

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SaveAsync_OwnFile_StoresItUnderANewIdAndNotesItOnTheFile(bool inTheBin)
    {
        SetFile(inTheBin ? _file with { DeletedAt = _file.CreatedAt } : _file);
        var saved = Guid.Empty;
        SetSaved().Callback((Guid id, Stream _, long _, byte[] _, CancellationToken _) => saved = id)
            .ReturnsAsync(true);

        var outcome = await SaveAsync(MaxBytes);

        Assert.AreEqual(ThumbnailOutcome.Stored, outcome);
        _index.Verify(
            i => i.SetThumbnailAsync(
                UserId, FileId, new ThumbnailDetails(saved, null, null, null), null, CancellationToken.None),
            Times.Once);
        _thumbnails.Verify(t => t.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [DataRow("age1key", null, null, ThumbnailOutcome.EncryptionInProgress)]
    [DataRow(null, "age1key", "code", ThumbnailOutcome.WrongKey)]
    public async Task SaveAsync_KeyDoesNotSuit_IsRefused(
        string? userKey, string? sentKey, string? code, ThumbnailOutcome expected)
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRecord(UserId, null, PublicKey: userKey));

        var outcome = await _manager.SaveAsync(
            new ThumbnailUpload(Caller, FileId, 3, Hash, _content, sentKey, code), TestContext.CancellationToken);

        Assert.AreEqual(expected, outcome);
        VerifyNotSaved();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("other")]
    public async Task SaveAsync_EncryptedFileWithoutTheKeyOrCode_IsRefused(string? sentKey)
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRecord(UserId, null, PublicKey: "age1key"));
        SetFile(_file with { EncryptionKey = "age1key" });

        var outcome = await _manager.SaveAsync(
            new ThumbnailUpload(Caller, FileId, 3, Hash, _content, sentKey, "code"), TestContext.CancellationToken);

        Assert.AreEqual(ThumbnailOutcome.WrongKey, outcome);
    }

    [TestMethod]
    public async Task SaveAsync_EncryptedButNotAnAgeFile_IsRefusedAndRemoved()
    {
        _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRecord(UserId, null, PublicKey: "age1key"));
        SetFile(_file with { EncryptionKey = "age1key" });
        _thumbnails.Setup(t => t.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(_content);

        var outcome = await _manager.SaveAsync(
            new ThumbnailUpload(Caller, FileId, 3, Hash, _content, "age1key", "code"),
            TestContext.CancellationToken);

        Assert.AreEqual(ThumbnailOutcome.NotEncrypted, outcome);
        _thumbnails.Verify(t => t.DeleteAsync(It.IsAny<Guid>(), CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task SaveAsync_OverTheLimit_IsRefusedWithoutStoring()
    {
        Assert.AreEqual(ThumbnailOutcome.TooLarge, await SaveAsync(MaxBytes + 1));
        VerifyNotSaved();
    }

    [TestMethod]
    [DataRow("unknown user")]
    [DataRow("unknown file")]
    [DataRow("erased file")]
    public async Task SaveAsync_NoSuchFile_IsRefusedWithoutStoring(string why)
    {
        Remove(why);

        Assert.AreEqual(ThumbnailOutcome.FileNotFound, await SaveAsync(3));
        VerifyNotSaved();
    }

    [TestMethod]
    public async Task SaveAsync_ContentDiffers_ReportsMismatch()
    {
        SetSaved().ReturnsAsync(false);

        Assert.AreEqual(ThumbnailOutcome.ContentMismatch, await SaveAsync(3));
    }

    [TestMethod]
    public async Task SaveAsync_StorageFull_ReportsIt()
    {
        SetSaved().ThrowsAsync(new StorageFullException());

        Assert.AreEqual(ThumbnailOutcome.ServerStorageFull, await SaveAsync(3));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SaveAsync_FileErasedMeanwhile_RemovesTheThumbnail(bool stillListed)
    {
        SetSaved()
            .Callback(() => SetFile(stillListed ? _file with { ErasedAt = _file.CreatedAt } : null))
            .ReturnsAsync(true);

        Assert.AreEqual(ThumbnailOutcome.FileNotFound, await SaveAsync(3));
        _thumbnails.Verify(t => t.DeleteAsync(It.IsAny<Guid>(), CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task SaveAsync_AnotherKeepsArrivingFirst_RemovesItsOwn()
    {
        SetKept(false);

        Assert.AreEqual(ThumbnailOutcome.FileNotFound, await SaveAsync(3));
        _thumbnails.Verify(t => t.DeleteAsync(It.IsAny<Guid>(), CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task OpenAsync_OwnFile_ReturnsItsThumbnail()
    {
        SetFile(_file with { Thumbnail = new ThumbnailDetails(Stored, "key", "code", null) });
        _thumbnails.Setup(t => t.OpenAsync(Stored, It.IsAny<CancellationToken>())).ReturnsAsync(_content);

        var download = await _manager.OpenAsync(Caller, FileId, TestContext.CancellationToken);

        Assert.AreEqual(new ThumbnailDownload(_content, "key", "code"), download);
    }

    [TestMethod]
    [DataRow("unknown user")]
    [DataRow("unknown file")]
    [DataRow("erased file")]
    public async Task OpenAsync_NoSuchFile_ReturnsNull(string why)
    {
        Remove(why);

        Assert.IsNull(await _manager.OpenAsync(Caller, FileId, TestContext.CancellationToken));
        _thumbnails.Verify(t => t.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void Remove(string why)
    {
        if (why == "unknown user")
        {
            _users.Setup(u => u.FindAsync(Caller.Issuer, Caller.Subject, It.IsAny<CancellationToken>()))
                .ReturnsAsync((UserRecord?)null);
        }
        else
        {
            SetFile(why == "erased file" ? _file with { ErasedAt = _file.CreatedAt } : null);
        }
    }

    [TestMethod]
    public async Task DeleteAsync_ThumbnailChangingEveryTime_GivesUp()
    {
        SetFile(_file with { Thumbnail = new ThumbnailDetails(Stored) });

        var deleted = await _manager.DeleteAsync(Caller, FileId, TestContext.CancellationToken);

        Assert.IsFalse(deleted);
        _index.Verify(
            i => i.ClearThumbnailAsync(UserId, FileId, Stored, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    public async Task DeleteAsync_NoThumbnail_ChangesNothing()
    {
        var deleted = await _manager.DeleteAsync(Caller, FileId, TestContext.CancellationToken);

        Assert.IsFalse(deleted);
        _index.Verify(
            i => i.ClearThumbnailAsync(
                It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void SetFile(FileRecord? file) =>
        _index.Setup(i => i.FindAsync(UserId, FileId, It.IsAny<CancellationToken>())).ReturnsAsync(file);

    private void SetKept(bool kept) =>
        _index.Setup(i => i.SetThumbnailAsync(
                UserId, FileId, It.IsAny<ThumbnailDetails>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(kept);

    private Moq.Language.Flow.ISetup<IThumbnailAccessor, Task<bool>> SetSaved() =>
        _thumbnails.Setup(t => t.SaveAsync(
            It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<long>(), It.IsAny<byte[]>(),
            It.IsAny<CancellationToken>()));

    private Task<ThumbnailOutcome> SaveAsync(long length) =>
        _manager.SaveAsync(
            new ThumbnailUpload(Caller, FileId, length, Hash, _content), TestContext.CancellationToken);

    private void VerifyNotSaved() =>
        _thumbnails.Verify(
            t => t.SaveAsync(
                It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<long>(), It.IsAny<byte[]>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
}
