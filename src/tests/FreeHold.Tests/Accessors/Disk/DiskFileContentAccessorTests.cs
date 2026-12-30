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

        var staged = await _accessor.StageAsync(1, _key, _key, content, 0, size, TestContext.CancellationToken);
        await _accessor.CommitAsync(_key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual(size, staged.Length);
        Assert.AreSequenceEqual(SHA256.HashData(bytes), staged.Sha256);
        await using var stored = await _accessor.OpenAsync(_key, "1/2030/01/a.jpg", TestContext.CancellationToken);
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
            async () => await _accessor.OpenAsync(_key, "1/2030/01/a.jpg", TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task StageAsync_MoreThanExpected_StopsReading()
    {
        using var content = new MemoryStream(new byte[10_000_000]);

        var staged = await _accessor.StageAsync(1, _key, _key, content, 0, 10, TestContext.CancellationToken);

        Assert.IsGreaterThan(10, staged.Length);
        Assert.IsLessThan(content.Length, content.Position);
    }

    [TestMethod]
    public async Task StageAsync_TooLittleFreeSpace_ThrowsBeforeWriting()
    {
        var accessor = new DiskFileContentAccessor(new DiskStorageSettings(_root, long.MaxValue));

        await Assert.ThrowsExactlyAsync<StorageFullException>(
            () => accessor.StageAsync(1, _key, _key, Stream.Null, 0, 0, TestContext.CancellationToken));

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
                () => accessor.StageAsync(1, _key, _key, content, 0, free, TestContext.CancellationToken));
        }
        finally
        {
            Assert.AreEqual(0, await accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken));
            File.Delete(Path.Combine(smallDisk, "other"));
        }
    }

    [TestMethod]
    public async Task StageAsync_ReadingFailsWithTheSameErrorCode_IsNotReportedAsStorageFull()
    {
        using var content = new CallbackStream(
            Stream.Null, () => throw new IOException("client went away", 28));

        await Assert.ThrowsExactlyAsync<IOException>(
            () => _accessor.StageAsync(1, _key, _key, content, 0, 5, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeleteAsync_StagedOrCommitted_RemovesIt(bool committed)
    {
        await StageAsync([1, 2, 3]);
        if (committed)
        {
            await _accessor.CommitAsync(_key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken);
        }

        await _accessor.DeleteAsync(
            _key, committed ? "1/2030/01/a.jpg" : null, TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    public async Task DeleteAsync_NothingStored_DoesNothing()
    {
        await _accessor.DeleteAsync(_key, "1/2030/01/a.jpg", TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    [TestMethod]
    [DataRow("a.jpg")]
    [DataRow("A.JPG")]
    public async Task CommitAsync_NameTaken_AddsANumberAndKeepsBoth(string first)
    {
        var paths = new List<string>();
        foreach (var (name, value) in new[] { (first, (byte)1), ("a.jpg", (byte)2), ("a.jpg", (byte)3) })
        {
            var key = Guid.NewGuid();
            using var content = new MemoryStream([value]);
            await _accessor.StageAsync(1, key, key, content, 0, 1, TestContext.CancellationToken);
            paths.Add(await _accessor.CommitAsync(key, "1/2030/01", name, cancellationToken: TestContext.CancellationToken));
        }

        Assert.AreSequenceEqual(
            new[] { $"1/2030/01/{first}", "1/2030/01/a (2).jpg", "1/2030/01/a (3).jpg" }, paths);
        Assert.AreSequenceEqual(
            new byte[] { 1, 2, 3 },
            paths.Select(p => File.ReadAllBytes(Path.Combine(_root, "library", p))[0]).ToArray());
    }

    [TestMethod]
    public async Task CommitAsync_SameNameAtTheSameTime_KeepsEveryFile()
    {
        var keys = Enumerable.Range(0, 16).Select(_ => Guid.NewGuid()).ToList();
        foreach (var key in keys)
        {
            using var content = new MemoryStream([1]);
            await _accessor.StageAsync(1, key, key, content, 0, 1, TestContext.CancellationToken);
        }

        var paths = await Task.WhenAll(keys.Select(key => Task.Run(
            () => _accessor.CommitAsync(key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken))));

        Assert.HasCount(16, paths.Distinct().ToList());
        Assert.HasCount(16, StoredFiles());
    }

    [TestMethod]
    [DataRow("../x", "a.jpg")]
    [DataRow("1", "../../a.jpg")]
    [DataRow("/etc", "a.jpg")]
    public async Task CommitAsync_PathLeadingOutOfTheLibrary_IsRefused(string folder, string name)
    {
        await StageAsync([1]);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _accessor.CommitAsync(_key, folder, name, cancellationToken: TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task OpenAsync_ContentStoredBeforeTheLibrary_IsStillFound()
    {
        var name = _key.ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "content", name[..2]));
        await File.WriteAllBytesAsync(Path.Combine(folder.FullName, name), [4, 5], TestContext.CancellationToken);

        await using var stored = await _accessor.OpenAsync(_key, null, TestContext.CancellationToken);

        Assert.AreEqual(2, stored.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LibraryFailure_Reported_LeavesOutTheUsersFileName(bool storing)
    {
        const string name = "holiday.jpg";
        await StageAsync([1]);
        var library = Directory.CreateDirectory(Path.Combine(_root, "library", "1")).FullName;
        // A file where the month's folder belongs.
        await File.WriteAllBytesAsync(Path.Combine(library, "2030"), [1], TestContext.CancellationToken);

        var failure = await Assert.ThrowsExactlyAsync<IOException>(() => storing
            ? _accessor.CommitAsync(_key, "1/2030", name, cancellationToken: TestContext.CancellationToken)
            : _accessor.OpenAsync(_key, $"1/2030/{name}", TestContext.CancellationToken));

        Assert.DoesNotContain("holiday", failure.ToString());
    }

    [TestMethod]
    [DataRow("1/2030/01/a.jpg")]
    [DataRow(null)]
    public async Task EraseAsync_StoredContent_FreesItsSpaceAndKeepsARecord(string? path)
    {
        var name = _key.ToString("N");
        var file = path is null
            ? Path.Combine(_root, "content", name[..2], name)
            : Path.Combine(_root, "library", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, [1, 2, 3], TestContext.CancellationToken);

        await _accessor.EraseAsync(_key, path, TestContext.CancellationToken);

        var record = Assert.ContainsSingle(StoredFiles());
        Assert.AreEqual(Path.Combine(_root, "erased", name), record);
        Assert.AreEqual(0, new FileInfo(record).Length);
    }

    [TestMethod]
    public async Task EraseAsync_Repeated_LeavesANewerFileInTheSamePlace()
    {
        await StageAsync([1]);
        var path = await _accessor.CommitAsync(_key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken);
        await _accessor.EraseAsync(_key, path, TestContext.CancellationToken);
        var newer = Guid.NewGuid();
        using var content = new MemoryStream([2]);
        await _accessor.StageAsync(1, newer, newer, content, 0, 1, TestContext.CancellationToken);
        Assert.AreEqual(path, await _accessor.CommitAsync(newer, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken));

        await _accessor.EraseAsync(_key, path, TestContext.CancellationToken);

        Assert.IsTrue(File.Exists(Path.Combine(_root, "library", path)));
    }

    [TestMethod]
    public async Task EraseAsync_StoppedAfterMovingTheContent_FinishesNextTime()
    {
        var erased = Directory.CreateDirectory(Path.Combine(_root, "erased")).FullName;
        var record = Path.Combine(erased, _key.ToString("N"));
        await File.WriteAllBytesAsync(record, [1, 2, 3], TestContext.CancellationToken);

        await _accessor.EraseAsync(_key, "1/2030/01/a.jpg", TestContext.CancellationToken);

        Assert.AreEqual(0, new FileInfo(record).Length);
    }

    [TestMethod]
    public async Task EraseAsync_WhileBeingDownloaded_TheDownloadStillGetsEverything()
    {
        await StageAsync([1, 2, 3]);
        var path = await _accessor.CommitAsync(_key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken);
        await using var download = await _accessor.OpenAsync(_key, path, TestContext.CancellationToken);

        await _accessor.EraseAsync(_key, path, TestContext.CancellationToken);

        using var copy = new MemoryStream();
        await download.CopyToAsync(copy, TestContext.CancellationToken);
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3 }, copy.ToArray());
    }

    [TestMethod]
    public async Task EraseAsync_Failing_LeavesOutTheUsersFileName()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "erased"), [1], TestContext.CancellationToken);

        var failure = await Assert.ThrowsExactlyAsync<IOException>(
            () => _accessor.EraseAsync(_key, "1/2030/01/holiday.jpg", TestContext.CancellationToken));

        Assert.DoesNotContain("holiday", failure.ToString());
    }

    [TestMethod]
    public async Task StageAsync_Interrupted_IsContinuedFromWhatArrived()
    {
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        await InterruptAsync(bytes[..200_000]);
        var received = await _accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken);
        using var rest = new MemoryStream(bytes[200_000..]);

        var staged = await _accessor.StageAsync(
            1, _key, _key, rest, received, bytes.Length, TestContext.CancellationToken);
        var path = await _accessor.CommitAsync(_key, "1/2030/01", "a.jpg", cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual(200_000, received);
        Assert.AreEqual(bytes.Length, staged.Length);
        Assert.AreSequenceEqual(SHA256.HashData(bytes), staged.Sha256);
        Assert.AreSequenceEqual(
            bytes,
            await File.ReadAllBytesAsync(Path.Combine(_root, "library", path), TestContext.CancellationToken));
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task StageAsync_FromZeroAfterAnInterruption_StartsAgain()
    {
        await InterruptAsync([9, 9, 9]);

        await StageAsync([1, 2]);

        Assert.AreEqual(2, new FileInfo(Assert.ContainsSingle(StoredFiles())).Length);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    public async Task StageAsync_WrongOffset_SaysWhereItStoppedAndKeepsIt(long offset)
    {
        await InterruptAsync([1, 2, 3]);

        var refusal = await Assert.ThrowsExactlyAsync<OffsetMismatchException>(
            () => _accessor.StageAsync(1, _key, _key, Stream.Null, offset, 10, TestContext.CancellationToken));

        Assert.AreEqual(3, refusal.Received);
        Assert.AreEqual(3, await _accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task GetReceivedLengthAsync_AnotherUsersUpload_IsNotSeen()
    {
        await InterruptAsync([1, 2, 3]);

        Assert.AreEqual(0, await _accessor.GetReceivedLengthAsync(2, _key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task StageAsync_ContinuedFromElsewhereWhileBeingReceived_IsRefused()
    {
        using var silent = new SilentStream([1, 2]);
        var first = _accessor.StageAsync(1, _key, _key, silent, 0, 4, TestContext.CancellationToken);
        await silent.Silent;

        await Assert.ThrowsExactlyAsync<UploadInProgressException>(() => _accessor.StageAsync(
            1, _key, Guid.NewGuid(), Stream.Null, 1, 4, TestContext.CancellationToken));

        Assert.IsFalse(first.IsCompleted);
    }

    [TestMethod]
    public async Task StageAsync_ContinuedWhereASilentUploadStands_TakesItOver()
    {
        using var silent = new SilentStream([1, 2]);
        var first = _accessor.StageAsync(1, _key, Guid.NewGuid(), silent, 0, 4, TestContext.CancellationToken);
        await silent.Silent;
        using var rest = new MemoryStream([3, 4]);

        var second = await _accessor.StageAsync(1, _key, _key, rest, 2, 4, TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<UploadStalledException>(() => first);
        Assert.AreSequenceEqual(SHA256.HashData([1, 2, 3, 4]), second.Sha256);
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task StageAsync_SendingNothingForTooLong_IsGivenUpAndKept()
    {
        var accessor = new DiskFileContentAccessor(
            new DiskStorageSettings(_root, 0) { IdleTimeout = TimeSpan.FromMilliseconds(200) });
        using var silent = new SilentStream([1, 2]);

        await Assert.ThrowsExactlyAsync<UploadStalledException>(
            () => accessor.StageAsync(1, _key, _key, silent, 0, 4, TestContext.CancellationToken));

        Assert.AreEqual(2, await accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task StageAsync_CancelledWhileWaiting_IsNotReportedAsStalled()
    {
        using var silent = new SilentStream([1]);
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var upload = _accessor.StageAsync(1, _key, _key, silent, 0, 4, gone.Token);
        await silent.Silent;

        await gone.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => upload);
    }

    [TestMethod]
    public async Task StageAsync_WholeFileWhileBeingReceived_IsStagedApart()
    {
        var other = Guid.NewGuid();
        using var rest = new MemoryStream([7, 8]);
        Task<StagedContent>? second = null;
        using var content = new CallbackStream(
            new MemoryStream([1]),
            () => second = _accessor.StageAsync(1, _key, other, rest, 0, 2, TestContext.CancellationToken));

        var first = await _accessor.StageAsync(1, _key, _key, content, 0, 1, TestContext.CancellationToken);

        Assert.IsNotNull(second);
        Assert.AreEqual(2, (await second).Length);
        Assert.AreEqual(1, first.Length);
        Assert.HasCount(2, StoredFiles());
    }

    [TestMethod]
    public async Task StageAsync_TooLittleFreeSpaceToContinue_KeepsWhatArrived()
    {
        await InterruptAsync([1, 2, 3]);
        var accessor = new DiskFileContentAccessor(new DiskStorageSettings(_root, long.MaxValue));

        await Assert.ThrowsExactlyAsync<StorageFullException>(
            () => accessor.StageAsync(1, _key, _key, Stream.Null, 3, 10, TestContext.CancellationToken));

        Assert.AreEqual(3, await accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task DiscardUploadAsync_RemovesOnlyThatUpload()
    {
        var other = Guid.NewGuid();
        await InterruptAsync([1, 2]);
        var kept = await InterruptedFileAsync(other, DateTimeOffset.UnixEpoch);

        await _accessor.DiscardUploadAsync(1, _key, TestContext.CancellationToken);
        await _accessor.DiscardUploadAsync(2, other, TestContext.CancellationToken);

        Assert.AreEqual(0, await _accessor.GetReceivedLengthAsync(1, _key, TestContext.CancellationToken));
        Assert.IsTrue(File.Exists(kept));
    }

    [TestMethod]
    public async Task DiscardUploadAsync_UploadBeingReceived_IsLeftAlone()
    {
        await InterruptAsync([1]);
        Task? discard = null;
        using var content = new CallbackStream(
            new MemoryStream([2]),
            () => discard = _accessor.DiscardUploadAsync(1, _key, TestContext.CancellationToken));

        var staged = await _accessor.StageAsync(1, _key, _key, content, 1, 2, TestContext.CancellationToken);

        Assert.IsNotNull(discard);
        await discard;
        Assert.AreEqual(2, staged.Length);
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task DeleteAbandonedAsync_RemovesOnlyUploadsNotWrittenSince()
    {
        var cutOff = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var old = await InterruptedFileAsync(Guid.NewGuid(), cutOff.AddSeconds(-1));
        var recent = await InterruptedFileAsync(Guid.NewGuid(), cutOff);

        await _accessor.DeleteAbandonedAsync(cutOff, TestContext.CancellationToken);

        Assert.IsFalse(File.Exists(old));
        Assert.IsTrue(File.Exists(recent));
    }

    [TestMethod]
    public async Task DeleteAbandonedAsync_UploadBeingReceived_IsLeftAlone()
    {
        await InterruptAsync([1]);
        Task? cleanup = null;
        using var content = new CallbackStream(
            new MemoryStream([2]),
            () => cleanup = _accessor.DeleteAbandonedAsync(DateTimeOffset.MaxValue, TestContext.CancellationToken));

        var staged = await _accessor.StageAsync(1, _key, _key, content, 1, 2, TestContext.CancellationToken);

        Assert.IsNotNull(cleanup);
        await cleanup;
        Assert.AreEqual(2, staged.Length);
        Assert.HasCount(1, StoredFiles());
    }

    [TestMethod]
    public async Task DeleteAbandonedAsync_NothingEverReceived_DoesNothing()
    {
        await _accessor.DeleteAbandonedAsync(DateTimeOffset.MaxValue, TestContext.CancellationToken);

        Assert.IsEmpty(StoredFiles());
    }

    private async Task InterruptAsync(byte[] arrived)
    {
        using var content = new CutOffStream(arrived);
        await Assert.ThrowsExactlyAsync<IOException>(() => _accessor.StageAsync(
            1, _key, _key, content, 0, arrived.Length + 100_000, TestContext.CancellationToken));
    }

    private async Task<string> InterruptedFileAsync(Guid id, DateTimeOffset lastWritten)
    {
        using var content = new CutOffStream([1]);
        await Assert.ThrowsExactlyAsync<IOException>(
            () => _accessor.StageAsync(1, id, id, content, 0, 2, TestContext.CancellationToken));
        var path = Path.Combine(_root, "incoming", $"1-{id:N}");
        File.SetLastWriteTimeUtc(path, lastWritten.UtcDateTime);
        return path;
    }

    private async Task StageAsync(byte[] bytes)
    {
        using var content = new MemoryStream(bytes);
        await _accessor.StageAsync(1, _key, _key, content, 0, bytes.Length, TestContext.CancellationToken);
    }

    private string[] StoredFiles() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

    /// <summary>Gives its bytes, then sends nothing more, like a connection lost without being closed.</summary>
    internal sealed class SilentStream(byte[] bytes) : MemoryStream(bytes)
    {
        private readonly TaskCompletionSource _silent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Done once everything was read and more is being waited for.</summary>
        public Task Silent => _silent.Task;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }

            _silent.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>Gives its bytes, then fails like a connection that was lost.</summary>
    private sealed class CutOffStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length
                ? base.ReadAsync(buffer, cancellationToken)
                : throw new IOException("client went away");
    }

    /// <summary>Runs an action once, before the first read.</summary>
    internal sealed class CallbackStream(Stream inner, Action beforeFirstRead) : MemoryStream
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

    [TestMethod]
    [DataRow("Family/Scans", "family/SCANS")]
    [DataRow("Zo\u00EB", "ZOE\u0308")]
    public async Task CommitAsync_FolderSpelledDifferently_IsTheExistingOne(string first, string second)
    {
        await StageAsync([1]);
        await _accessor.CommitAsync(_key, $"1/{first}", "a.jpg", true, TestContext.CancellationToken);
        var other = Guid.NewGuid();
        using var content = new MemoryStream([2]);
        await _accessor.StageAsync(1, other, other, content, 0, 1, TestContext.CancellationToken);

        var path = await _accessor.CommitAsync(
            other, $"1/{second}", "A.jpg", true, TestContext.CancellationToken);

        Assert.AreEqual($"1/{first}/A (2).jpg", path);
    }

    [TestMethod]
    [DataRow("1/x")]
    [DataRow("1/x/y")]
    [DataRow("1/X")]
    public async Task CommitAsync_FileWhereTheFolderBelongs_IsRefused(string folder)
    {
        var user = Directory.CreateDirectory(Path.Combine(_root, "library", "1")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(user, "x"), [1], TestContext.CancellationToken);
        await StageAsync([1]);

        Assert.IsFalse(await _accessor.IsFolderUsableAsync(folder, true, TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<FolderUnavailableException>(
            () => _accessor.CommitAsync(_key, folder, "a.jpg", true, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow("1/link")]
    [DataRow("1/link/deeper")]
    public async Task CommitAsync_LinkInAChosenFolder_IsRefused(string folder)
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var user = Directory.CreateDirectory(Path.Combine(_root, "library", "1")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(user, "link"), elsewhere);
        await StageAsync([1]);

        Assert.IsFalse(await _accessor.IsFolderUsableAsync(folder, true, TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<FolderUnavailableException>(
            () => _accessor.CommitAsync(_key, folder, "a.jpg", true, TestContext.CancellationToken));
        Assert.IsEmpty(Directory.GetFileSystemEntries(elsewhere));
    }

    [TestMethod]
    public async Task CommitAsync_LinksTheOwnerSetUp_AreFollowed()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var library = Directory.CreateDirectory(Path.Combine(_root, "library")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(library, "1"), elsewhere);
        await StageAsync([1]);

        Assert.IsTrue(await _accessor.IsFolderUsableAsync("1/x", true, TestContext.CancellationToken));
        await _accessor.CommitAsync(_key, "1/x", "a.jpg", true, TestContext.CancellationToken);

        Assert.IsTrue(File.Exists(Path.Combine(elsewhere, "x", "a.jpg")));
    }
}
