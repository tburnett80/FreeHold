using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using FreeHold.Tests.Accessors.Disk;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FreeHold.Tests.Managers;

/// <summary>A lost upload that the server has not noticed yet, and the client sending the whole file again.</summary>
[TestClass]
[TestCategory("Integration")]
public sealed class UploadLeftoverTests : IDisposable
{
    private const long UserId = 7;

    private readonly string _root = Directory.CreateTempSubdirectory("freehold-test-").FullName;

    public required TestContext TestContext { get; set; }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task UploadAsync_SentWholeWhileTheLostOneStillHolds_LeavesNothingOnceThatEnds()
    {
        byte[] bytes = [1, 2, 3, 4];
        FileRecord? stored = null;
        var users = new Mock<IUserAccessor>();
        users.Setup(u => u.GetOrCreateAsync("issuer", "subject", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRecord(UserId, null));
        var index = new Mock<IFileIndexAccessor>();
        index.Setup(i => i.FindAsync(UserId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => stored);
        index.Setup(i => i.AddAsync(UserId, It.IsAny<FileRecord>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback((long _, FileRecord file, long _, CancellationToken _) => stored = file)
            .ReturnsAsync(AddFileOutcome.Added);
        var contents = new DiskFileContentAccessor(
            new DiskStorageSettings(_root, 0) { IdleTimeout = TimeSpan.FromSeconds(1) });
        var manager = new FileManager(
            users.Object,
            index.Object,
            contents,
            new Mock<IThumbnailAccessor>().Object,
            new LibraryPathEngine(),
            new AgeEngine(),
            new Mock<IReplacedCopyEngine>().Object,
            new LimitEngine(users.Object, new UploadLimits(100, 1000)),
            new BinRetention(TimeSpan.FromDays(30)),
            new RemovedRetention(TimeSpan.FromDays(10)),
            new Mock<IRecordAccessor>().Object,
            new Mock<IFolderAccessor>().Object,
            new AccessSettings([], [], true),
            new UploadRetention(TimeSpan.FromDays(7)),
            TimeProvider.System,
            NullLogger<FileManager>.Instance);
        var id = Guid.NewGuid();
        UploadRequest Request(Stream content) => new(
            new UserIdentity("issuer", "subject"), id, "a.mov", "video/quicktime", bytes.Length,
            SHA256.HashData(bytes), content);
        using var lost = new DiskFileContentAccessorTests.SilentStream([1, 2]);
        var first = manager.UploadAsync(Request(lost), TestContext.CancellationToken);
        await lost.Silent;

        using var whole = new MemoryStream(bytes);
        var second = await manager.UploadAsync(Request(whole), TestContext.CancellationToken);

        // The lost one still holds its partial, so that is left alone.
        Assert.AreEqual(UploadOutcome.Created, second.Outcome);
        Assert.AreEqual(2, await contents.GetReceivedLengthAsync(UserId, id, TestContext.CancellationToken));
        Assert.AreEqual(UploadOutcome.Stalled, (await first).Outcome);
        Assert.AreEqual(0, await contents.GetReceivedLengthAsync(UserId, id, TestContext.CancellationToken));
        Assert.IsEmpty(Directory.EnumerateFiles(Path.Combine(_root, "incoming")));
    }
}
