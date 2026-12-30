using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;

namespace FreeHold.Tests.Accessors.Disk;

[TestClass]
[TestCategory("Integration")]
public sealed class DiskThumbnailAccessorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("freehold-test-").FullName;
    private readonly Guid _key = Guid.NewGuid();
    private readonly DiskThumbnailAccessor _accessor;

    public DiskThumbnailAccessorTests() => _accessor = new(new DiskStorageSettings(_root, 0));

    public required TestContext TestContext { get; set; }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task SaveAsync_Matching_IsStoredApartAndReadBackUnchanged()
    {
        var bytes = RandomNumberGenerator.GetBytes(100_000);

        var saved = await SaveAsync(bytes);

        Assert.IsTrue(saved);
        Assert.IsTrue(await _accessor.ExistsAsync(_key, TestContext.CancellationToken));
        Assert.AreSequenceEqual(bytes, await ReadAsync());
        var name = _key.ToString("N");
        Assert.AreSequenceEqual(new[] { Path.Combine(_root, "thumbnails", name[..2], name) }, StoredFiles());
    }

    [TestMethod]
    public async Task SaveAsync_Again_ReplacesTheEarlierOne()
    {
        await SaveAsync([1, 2, 3]);

        await SaveAsync([4, 5]);

        Assert.AreSequenceEqual(new byte[] { 4, 5 }, await ReadAsync());
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    [DataRow(2, false)]
    [DataRow(4, false)]
    [DataRow(3, true)]
    public async Task SaveAsync_NotAsStated_KeepsTheEarlierOneAndNothingElse(int statedLength, bool wrongHash)
    {
        await SaveAsync([9]);
        byte[] bytes = [1, 2, 3];
        using var content = new MemoryStream(bytes);

        var saved = await _accessor.SaveAsync(
            _key,
            content,
            statedLength,
            wrongHash ? new byte[32] : SHA256.HashData(bytes),
            TestContext.CancellationToken);

        Assert.IsFalse(saved);
        Assert.AreSequenceEqual(new byte[] { 9 }, await ReadAsync());
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task SaveAsync_DiskAlmostFull_IsRefused()
    {
        var accessor = new DiskThumbnailAccessor(new DiskStorageSettings(_root, long.MaxValue));
        using var content = new MemoryStream([1]);

        await Assert.ThrowsExactlyAsync<StorageFullException>(() => accessor.SaveAsync(
            _key, content, 1, SHA256.HashData([1]), TestContext.CancellationToken));

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task SaveAsync_DiskFillsUpWhileWriting_ThrowsStorageFullAndLeavesNothing()
    {
        if (Environment.GetEnvironmentVariable("FREEHOLD_TEST_SMALL_DISK") is not { Length: > 0 } smallDisk)
        {
            Assert.Inconclusive("FREEHOLD_TEST_SMALL_DISK is not set. Use ./scripts/test.sh.");
            return;
        }

        var accessor = new DiskThumbnailAccessor(new DiskStorageSettings(smallDisk, 0));
        var free = new DriveInfo(smallDisk).AvailableFreeSpace;
        var other = Path.Combine(smallDisk, "other-thumbnail");

        // The space is there when the call starts, then something else takes half of it.
        using var content = new DiskFileContentAccessorTests.CallbackStream(
            new MemoryStream(new byte[free]), () => File.WriteAllBytes(other, new byte[free / 2]));
        try
        {
            await Assert.ThrowsExactlyAsync<StorageFullException>(
                () => accessor.SaveAsync(_key, content, free, new byte[32], TestContext.CancellationToken));
        }
        finally
        {
            File.Delete(other);
        }

        Assert.IsFalse(await accessor.ExistsAsync(_key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task SaveAsync_SenderGivesUp_LeavesNothing()
    {
        using var content = new MemoryStream([1]);

        await Assert.ThrowsAsync<OperationCanceledException>(() => _accessor.SaveAsync(
            _key, content, 1, SHA256.HashData([1]), new CancellationToken(canceled: true)));

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task OpenAndExists_NoThumbnail_SayThereIsNone()
    {
        Assert.IsNull(await _accessor.OpenAsync(_key, TestContext.CancellationToken));
        Assert.IsFalse(await _accessor.ExistsAsync(_key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task DeleteAsync_Repeated_RemovesItOnce()
    {
        await SaveAsync([1]);

        await _accessor.DeleteAsync(_key, TestContext.CancellationToken);
        await _accessor.DeleteAsync(_key, TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    private async Task<bool> SaveAsync(byte[] bytes)
    {
        using var content = new MemoryStream(bytes);
        return await _accessor.SaveAsync(
            _key, content, bytes.Length, SHA256.HashData(bytes), TestContext.CancellationToken);
    }

    private async Task<byte[]> ReadAsync()
    {
        await using var stored = await _accessor.OpenAsync(_key, TestContext.CancellationToken);
        Assert.IsNotNull(stored);
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy, TestContext.CancellationToken);
        return copy.ToArray();
    }

    private string[] StoredFiles() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
}
