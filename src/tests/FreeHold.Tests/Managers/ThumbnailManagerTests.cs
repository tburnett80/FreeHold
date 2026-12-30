using FreeHold.Core.Accessors;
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
        _manager = new ThumbnailManager(
            _users.Object,
            _index.Object,
            _thumbnails.Object,
            new ThumbnailLimits(MaxBytes),
            NullLogger<ThumbnailManager>.Instance);
    }

    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SaveAsync_OwnFile_StoresItUnderTheFilesStorageKey(bool inTheBin)
    {
        SetFile(inTheBin ? _file with { DeletedAt = _file.CreatedAt } : _file);

        var outcome = await SaveAsync(MaxBytes);

        Assert.AreEqual(ThumbnailOutcome.Stored, outcome);
        _thumbnails.Verify(
            t => t.SaveAsync(_file.StorageKey, _content, MaxBytes, Hash, It.IsAny<CancellationToken>()), Times.Once);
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
        _thumbnails.Verify(t => t.DeleteAsync(_file.StorageKey, CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task OpenAsync_OwnFile_ReturnsItsThumbnail()
    {
        _thumbnails.Setup(t => t.OpenAsync(_file.StorageKey, It.IsAny<CancellationToken>())).ReturnsAsync(_content);

        Assert.AreSame(_content, await _manager.OpenAsync(Caller, FileId, TestContext.CancellationToken));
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

    private void SetFile(FileRecord? file) =>
        _index.Setup(i => i.FindAsync(UserId, FileId, It.IsAny<CancellationToken>())).ReturnsAsync(file);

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
