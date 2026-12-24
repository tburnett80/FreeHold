using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;

namespace FreeHold.Tests.Accessors.Disk;

[TestClass]
[TestCategory("Integration")]
public sealed class DiskFileContentAccessorTests : IDisposable
{
    private const string SmallDiskVariable = "FREEHOLD_TEST_SMALL_DISK";

    private readonly string _root = Directory.CreateTempSubdirectory("freehold-test-").FullName;
    private readonly Guid _key = Guid.NewGuid();
    private readonly DiskFileContentAccessor _accessor;

    public DiskFileContentAccessorTests() => _accessor = new(new DiskStorageSettings(_root, 0));

    public required TestContext TestContext { get; set; }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(300_000)]
    public async Task StageAndCommit_AnySize_ReturnsIdenticalContent(int size)
    {
        var bytes = RandomNumberGenerator.GetBytes(size);
        using var content = new MemoryStream(bytes);

        var staged = await _accessor.StageAsync(_key, content, size, TestContext.CancellationToken);
        await _accessor.CommitAsync(_key, TestContext.CancellationToken);

        Assert.AreEqual(size, staged.Length);
        Assert.AreSequenceEqual(SHA256.HashData(bytes), staged.Sha256);
        await using var stored = await _accessor.OpenAsync(_key, TestContext.CancellationToken);
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy, TestContext.CancellationToken);
        Assert.AreSequenceEqual(bytes, copy.ToArray());
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task StageAsync_BeforeCommit_CannotBeOpened()
    {
        await StageAsync([1, 2, 3]);

        await Assert.ThrowsAsync<IOException>(
            async () => await _accessor.OpenAsync(_key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task StageAsync_MoreThanExpected_StopsReading()
    {
        using var content = new MemoryStream(new byte[10_000_000]);

        var staged = await _accessor.StageAsync(_key, content, 10, TestContext.CancellationToken);

        Assert.IsGreaterThan(10, staged.Length);
        Assert.IsLessThan(content.Length, content.Position);
    }

    [TestMethod]
    public async Task StageAsync_TooLittleFreeSpace_ThrowsBeforeWriting()
    {
        var accessor = new DiskFileContentAccessor(new DiskStorageSettings(_root, long.MaxValue));

        await Assert.ThrowsExactlyAsync<StorageFullException>(
            () => accessor.StageAsync(_key, Stream.Null, 0, TestContext.CancellationToken));

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task StageAsync_DiskFillsUpWhileWriting_ThrowsStorageFull()
    {
        if (Environment.GetEnvironmentVariable(SmallDiskVariable) is not { Length: > 0 } smallDisk)
        {
            Assert.Inconclusive($"{SmallDiskVariable} is not set. Use ./scripts/test.sh.");
            return;
        }

        var accessor = new DiskFileContentAccessor(new DiskStorageSettings(smallDisk, 0));
        var free = new DriveInfo(smallDisk).AvailableFreeSpace;

        // The space is there when the upload starts, then something else takes half of it.
        using var content = new CallbackStream(
            new MemoryStream(new byte[free]),
            () => File.WriteAllBytes(Path.Combine(smallDisk, "other"), new byte[free / 2]));
        try
        {
            await Assert.ThrowsExactlyAsync<StorageFullException>(
                () => accessor.StageAsync(_key, content, free, TestContext.CancellationToken));
        }
        finally
        {
            await accessor.DeleteAsync(_key, CancellationToken.None);
            File.Delete(Path.Combine(smallDisk, "other"));
        }
    }

    [TestMethod]
    public async Task StageAsync_ReadingFailsWithTheSameErrorCode_IsNotReportedAsStorageFull()
    {
        using var content = new CallbackStream(
            Stream.Null, () => throw new IOException("client went away", 28));

        await Assert.ThrowsExactlyAsync<IOException>(
            () => _accessor.StageAsync(_key, content, 5, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeleteAsync_StagedOrCommitted_RemovesIt(bool committed)
    {
        await StageAsync([1, 2, 3]);
        if (committed)
        {
            await _accessor.CommitAsync(_key, TestContext.CancellationToken);
        }

        await _accessor.DeleteAsync(_key, TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task DeleteAsync_NothingStored_DoesNothing()
    {
        await _accessor.DeleteAsync(_key, TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    private async Task StageAsync(byte[] bytes)
    {
        using var content = new MemoryStream(bytes);
        await _accessor.StageAsync(_key, content, bytes.Length, TestContext.CancellationToken);
    }

    private string[] StoredFiles() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

    /// <summary>Runs an action once, before the first read.</summary>
    private sealed class CallbackStream(Stream inner, Action beforeFirstRead) : MemoryStream
    {
        private bool _started;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                beforeFirstRead();
            }

            return inner.ReadAsync(buffer, cancellationToken);
        }
    }
}
