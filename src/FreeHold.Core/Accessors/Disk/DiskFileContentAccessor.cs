using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FreeHold.Core.Accessors.Disk;

/// <param name="RootPath">Folder that holds all file content.</param>
/// <param name="MinFreeBytes">Uploads that would leave less free space than this are refused.</param>
public sealed record DiskStorageSettings(string RootPath, long MinFreeBytes)
{
    /// <summary>How long an upload may send nothing before it is given up.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Keeps content in "library", in folders and under names the caller chooses, and refuses any that lead out of it.
/// Content still arriving is kept apart in "incoming", named after its user and file, and once complete after its
/// storage key. Register it as a singleton: it keeps two uploads from taking the same name, and two calls from
/// receiving one upload.
/// </summary>
public sealed class DiskFileContentAccessor(DiskStorageSettings settings) : IFileContentAccessor
{
    private const int BufferSize = 128 * 1024;

    // "No space left" and "quota exceeded" on Linux, then "disk full" on Windows
    private static readonly int[] DiskFullErrors = [28, 122, unchecked((int)0x80070070)];

    private readonly string _root = Path.GetFullPath(settings.RootPath);
    private readonly Lock _naming = new();
    private readonly ConcurrentDictionary<string, Claim> _receiving = new();

    public async Task<StagedContent> StageAsync(
        long userId,
        Guid publicId,
        Guid storageKey,
        Stream content,
        long offset,
        long expectedLength,
        CancellationToken cancellationToken = default)
    {
        var path = IncomingPath(userId, publicId);
        var claim = new Claim();
        var claimed = true;
        while (!_receiving.TryAdd(path, claim))
        {
            if (offset == 0)
            {
                // Another call has the upload. This one brings the whole file, so it is received apart, not to be
                // continued.
                path = StagedPath(storageKey);
                claimed = false;
                break;
            }

            if (_receiving.TryGetValue(path, out var holder))
            {
                // A call that continues from where the upload now stands takes it over: the holder's connection is
                // most likely lost. Waiting until it has let go keeps two calls from writing to one file.
                if (offset != ReceivedLength(path))
                {
                    throw new UploadInProgressException();
                }

                await holder.TakeOver.CancelAsync();
                await holder.Released.Task.WaitAsync(cancellationToken);
            }
        }

        try
        {
            var received = ReceivedLength(path);
            if (offset != 0 && offset != received)
            {
                throw new OffsetMismatchException(received);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (new DriveInfo(_root).AvailableFreeSpace - (expectedLength - offset) < settings.MinFreeBytes)
            {
                throw new StorageFullException();
            }

            StagedContent staged;
            try
            {
                staged = await ReceiveAsync(
                    path, content, offset, expectedLength, claim.TakeOver.Token, cancellationToken);
            }
            catch (StorageFullException)
            {
                // Gives the space back. A refusal above writes nothing, so what was received before is kept then.
                File.Delete(path);
                throw;
            }

            if (claimed && staged.Length >= expectedLength)
            {
                // Moved while this call still has the upload, so that a later one cannot change what is committed.
                // The time starts again, so that the clean-up does not take it for an abandoned one.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                File.Move(path, StagedPath(storageKey));
            }

            return staged;
        }
        finally
        {
            if (claimed)
            {
                Release(path, claim);
            }
        }
    }

    public async Task<StagedContent> CreateAsync(
        string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default)
    {
        var target = LibraryPath(path);
        if (new DriveInfo(_root).AvailableFreeSpace < settings.MinFreeBytes)
        {
            throw new StorageFullException();
        }

        var staged = await DurableFiles.WriteAsync(
            Path.Combine(_root, "incoming"), target, write, cancellationToken);
        return staged;
    }

    public Task<Stream> OpenStagedAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(File.OpenRead(StagedPath(storageKey)));
    }

    public async Task WriteInfoAsync(
        string path, ReadOnlyMemory<byte> info, CancellationToken cancellationToken = default) =>
        await DurableFiles.WriteAsync(
            Path.Combine(_root, "incoming"),
            LibraryPath(InfoPath(path)),
            (file, cancel) => file.WriteAsync(info, cancel).AsTask(),
            cancellationToken);

    public async Task<byte[]?> ReadInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = LibraryPath(InfoPath(path));
        return File.Exists(info) ? await File.ReadAllBytesAsync(info, cancellationToken) : null;
    }

    public Task RemoveAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var full = LibraryPath(path);
        try
        {
            lock (_naming)
            {
                foreach (var file in IsEncryptedName(path) ? new[] { full, LibraryPath(InfoPath(path)) } : [full])
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }

                // The folders of the old names go too, up to the user's own.
                var library = Path.Combine(_root, "library");
                for (var folder = Path.GetDirectoryName(full)!;
                    Path.GetDirectoryName(folder) is { } above && above != library && folder != library;
                    folder = above)
                {
                    if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
                    {
                        break;
                    }

                    Directory.Delete(folder);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not remove replaced content ({exception.GetType().Name}).", exception.HResult);
        }

        return Task.CompletedTask;
    }

    public Task DiscardUploadAsync(long userId, Guid publicId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DeleteUnclaimed(new FileInfo(IncomingPath(userId, publicId)));
        return Task.CompletedTask;
    }

    public Task DiscardUploadsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var incoming = new DirectoryInfo(Path.Combine(_root, "incoming"));
        if (!incoming.Exists)
        {
            return Task.CompletedTask;
        }

        var prefix = string.Create(CultureInfo.InvariantCulture, $"{userId}-");
        foreach (var file in incoming.EnumerateFiles($"{prefix}*"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // One being received is stopped when it ends, as the file is then refused.
            DeleteUnclaimed(file);
        }

        return Task.CompletedTask;
    }

    public Task DeleteTemporaryAsync(CancellationToken cancellationToken = default)
    {
        var incoming = new DirectoryInfo(Path.Combine(_root, "incoming"));
        if (incoming.Exists)
        {
            foreach (var file in incoming.EnumerateFiles($"{DurableFiles.TemporaryPrefix}*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                file.Delete();
            }
        }

        return Task.CompletedTask;
    }

    public Task<StorageSpace> GetSpaceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var drive = new DriveInfo(_root);
        return Task.FromResult(new StorageSpace(drive.TotalSize, drive.AvailableFreeSpace, settings.MinFreeBytes));
    }

    public Task<long> GetReceivedLengthAsync(
        long userId, Guid publicId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(ReceivedLength(IncomingPath(userId, publicId)));
    }

    public Task DeleteAbandonedAsync(DateTimeOffset notWrittenSince, CancellationToken cancellationToken = default)
    {
        var incoming = new DirectoryInfo(Path.Combine(_root, "incoming"));
        if (!incoming.Exists)
        {
            return Task.CompletedTask;
        }

        foreach (var file in incoming.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // An upload being received is left alone, however long ago its last byte came.
            if (file.LastWriteTimeUtc < notWrittenSince.UtcDateTime)
            {
                DeleteUnclaimed(file);
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> IsFolderUsableAsync(
        string folder, bool chosen, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            ResolveFolder(folder, chosen);
            return Task.FromResult(true);
        }
        catch (FolderUnavailableException)
        {
            return Task.FromResult(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The system's message has the path, which holds the user's folder names.
            throw new IOException($"Could not look up a folder ({exception.GetType().Name}).", exception.HResult);
        }
    }

    public Task<string> CommitAsync(
        Guid storageKey,
        string folder,
        string fileName,
        bool chosen = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Refuses a path that leads out before the disk is looked at.
        LibraryPath($"{folder}/{fileName}");
        try
        {
            lock (_naming)
            {
                var actual = ResolveFolder(folder, chosen);
                var directory = Path.GetDirectoryName(LibraryPath($"{actual}/{fileName}"))!;
                Directory.CreateDirectory(directory);
                var name = FreeName(directory, fileName);

                // Without overwrite, so a file put there by something else meanwhile is not lost.
                File.Move(StagedPath(storageKey), Path.Combine(directory, name), overwrite: false);
                return Task.FromResult($"{actual}/{name}");
            }
        }
        catch (IOException exception) when (DiskFullErrors.Contains(exception.HResult))
        {
            throw new StorageFullException();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unnamed("store", storageKey, exception);
        }
    }

    public async Task<string> LinkAsync(
        Guid storageKey,
        string path,
        string folder,
        string fileName,
        bool chosen = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = LibraryPath(path);
        LibraryPath($"{folder}/{fileName}");
        try
        {
            string target;
            string result;
            bool linked;
            lock (_naming)
            {
                var actual = ResolveFolder(folder, chosen);
                var directory = Path.GetDirectoryName(LibraryPath($"{actual}/{fileName}"))!;
                Directory.CreateDirectory(directory);
                var name = FreeName(directory, fileName);
                target = Path.Combine(directory, name);
                result = $"{actual}/{name}";
                linked = HardLinks.TryCreate(source, target);
                if (!linked)
                {
                    // Holds the name while the content is copied.
                    File.Create(target).Dispose();
                }
            }

            if (linked)
            {
                DurableFiles.FlushFolder(Path.GetDirectoryName(target)!);
                return result;
            }

            var copied = false;
            try
            {
                await DurableFiles.WriteAsync(
                    Path.Combine(_root, "incoming"),
                    target,
                    async (output, cancel) =>
                    {
                        await using var input = File.OpenRead(source);
                        await input.CopyToAsync(output, cancel);
                    },
                    cancellationToken);
                copied = true;
                return result;
            }
            finally
            {
                if (!copied)
                {
                    File.Delete(target);
                }
            }
        }
        catch (IOException exception) when (DiskFullErrors.Contains(exception.HResult))
        {
            throw new StorageFullException();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unnamed("move", storageKey, exception);
        }
    }

    // Returns the folder as it is spelled on disk, so that one folder never gets a second spelling beside it.
    private string ResolveFolder(string folder, bool chosen)
    {
        var directory = Path.Combine(_root, "library");
        var parts = folder.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var matches = Directory.Exists(directory)
                ? Directory.EnumerateFileSystemEntries(directory)
                    .Select(entry => Path.GetFileName(entry))
                    .Where(entry => SameName(entry, parts[i]))
                    .Order(StringComparer.Ordinal)
                    .ToList()
                : [];
            if (matches.Count > 0)
            {
                parts[i] = matches.Contains(parts[i]) ? parts[i] : matches[0];
                var found = new DirectoryInfo(Path.Combine(directory, parts[i]));

                // The first part is the user's own folder, which the server's owner may have put elsewhere.
                if (chosen && (File.Exists(found.FullName) || (i > 0 && found.LinkTarget is not null)))
                {
                    throw new FolderUnavailableException();
                }
            }

            directory = Path.Combine(directory, parts[i]);
        }

        return string.Join('/', parts);
    }

    private static bool SameName(string one, string other) =>
        string.Equals(Composed(one), Composed(other), StringComparison.OrdinalIgnoreCase);

    // A name put on the disk by something else need not be valid text, which cannot be normalized.
    private static string Composed(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    public Task<Stream> OpenAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return Task.FromResult<Stream>(new FileStream(PermanentPath(storageKey, path), new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unnamed("open", storageKey, exception);
        }
    }

    public Task DeleteAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            foreach (var file in new[] { StagedPath(storageKey), PermanentPath(storageKey, path) })
            {
                // File.Delete ignores a missing file but not a missing folder.
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unnamed("delete", storageKey, exception);
        }

        return Task.CompletedTask;
    }

    public Task EraseAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var source = PermanentPath(storageKey, path);
        var erased = Path.Combine(_root, "erased", FileName(storageKey));
        try
        {
            lock (_naming)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(erased)!);

                // Done before. This runs for every erased file each hour, so it writes nothing.
                if (File.Exists(erased) && new FileInfo(erased).Length == 0)
                {
                    return Task.CompletedTask;
                }

                // The content is moved to a name of its own before it is removed. Once something is there, the place
                // in the library may belong to a newer file.
                if (!File.Exists(erased) && File.Exists(source))
                {
                    File.Move(source, erased);
                }

                // An empty file replaces the content in one step, and stays as the record that it was erased. A
                // download already running keeps reading what it opened.
                var empty = erased + ".empty";
                File.Create(empty).Dispose();
                File.Move(empty, erased, overwrite: true);

                if (path is not null && IsEncryptedName(path))
                {
                    var info = LibraryPath(InfoPath(path));
                    if (File.Exists(info))
                    {
                        File.Delete(info);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unnamed("erase", storageKey, exception);
        }

        return Task.CompletedTask;
    }

    // A path in the library holds the user's file name, which must not reach the logs. So the system's error, whose
    // message has the path, is not passed on.
    private static IOException Unnamed(string action, Guid storageKey, Exception exception) =>
        new(
            $"Could not {action} content {FileName(storageKey)} ({exception.GetType().Name}).",
            exception.HResult);

    // Names that differ only in case are one name on Windows and macOS, where the folders may be copied.
    private static string FreeName(string directory, string fileName)
    {
        var used = Directory.EnumerateFileSystemEntries(directory)
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var start = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        var name = fileName;
        for (var number = 2; used.Contains(name); number++)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{start} ({number}){extension}");
        }

        return name;
    }

    private void DeleteUnclaimed(FileInfo file)
    {
        var claim = new Claim();
        if (!file.Exists || !_receiving.TryAdd(file.FullName, claim))
        {
            return;
        }

        try
        {
            file.Delete();
        }
        finally
        {
            Release(file.FullName, claim);
        }
    }

    private void Release(string path, Claim claim)
    {
        _receiving.TryRemove(path, out _);
        claim.Released.SetResult();
    }

    private async Task<StagedContent> ReceiveAsync(
        string path,
        Stream content,
        long offset,
        long expectedLength,
        CancellationToken takenOver,
        CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = offset == 0 ? FileMode.Create : FileMode.Open,
            Access = FileAccess.ReadWrite,
            Options = FileOptions.Asynchronous,
            BufferSize = 0,
        });

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            // Reading what is there already also leaves the file at its end.
            long length = 0;
            int read;
            while (length < offset && (read = await file.ReadAsync(buffer, cancellationToken)) > 0)
            {
                length += read;
                hash.AppendData(buffer, 0, read);
            }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(takenOver, cancellationToken);
            while (length <= expectedLength && (read = await ReadAsync(content, buffer, waiting)) > 0)
            {
                length += read;
                hash.AppendData(buffer, 0, read);

                // Not cancellable: what has arrived is kept for the next attempt.
                await WriteAsync(file, buffer.AsMemory(0, read), CancellationToken.None);
            }

            Flush(file);
            return new StagedContent(length, hash.GetHashAndReset());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UploadStalledException();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The web server's own minimum speed is an average over the whole request, so after much data it allows hours of
    // silence.
    private async ValueTask<int> ReadAsync(Stream content, byte[] buffer, CancellationTokenSource waiting)
    {
        waiting.CancelAfter(settings.IdleTimeout);
        var read = await content.ReadAsync(buffer, waiting.Token);
        waiting.CancelAfter(Timeout.InfiniteTimeSpan);
        return read;
    }

    private static long ReceivedLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    // Only writes are translated. An error reading the client's stream must not look like a full disk.
    private static async Task WriteAsync(
        FileStream file, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        try
        {
            await file.WriteAsync(data, cancellationToken);
        }
        catch (IOException exception) when (DiskFullErrors.Contains(exception.HResult))
        {
            throw new StorageFullException(exception);
        }
    }

    // .NET has no async call that forces data onto the disk.
    private static void Flush(FileStream file)
    {
        try
        {
            file.Flush(flushToDisk: true);
        }
        catch (IOException exception) when (DiskFullErrors.Contains(exception.HResult))
        {
            throw new StorageFullException(exception);
        }
    }

    private string StagedPath(Guid storageKey) => Path.Combine(_root, "incoming", FileName(storageKey));

    private string IncomingPath(long userId, Guid publicId) =>
        Path.Combine(_root, "incoming", string.Create(CultureInfo.InvariantCulture, $"{userId}-{publicId:N}"));

    private string PermanentPath(Guid storageKey, string? path)
    {
        if (path is not null)
        {
            return LibraryPath(path);
        }

        // Where content was kept before the library.
        var name = FileName(storageKey);
        return Path.Combine(_root, "content", name[..2], name);
    }

    private string LibraryPath(string path)
    {
        var library = Path.Combine(_root, "library");
        var full = Path.GetFullPath(Path.Combine(library, path));
        return full.StartsWith(library + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new InvalidOperationException("A path led out of the library.");
    }

    // "<user>/<xx>/<32 hex characters starting xx>.age", as encrypted content is stored.
    private static bool IsEncryptedName(string path) =>
        path.Split('/') is [_, var shard, var name]
        && shard.Length == 2
        && name.Length == 36
        && name.EndsWith(".age", StringComparison.Ordinal)
        && name.StartsWith(shard, StringComparison.Ordinal)
        && name.AsSpan(0, 32).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string InfoPath(string path) => $"{path[..^".age".Length]}.info.age";

    internal static bool IsDiskFull(IOException exception) => DiskFullErrors.Contains(exception.HResult);

    private static string FileName(Guid storageKey) => storageKey.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>A call's hold on an upload. Its token source has no timer, so it needs no disposing.</summary>
    private sealed class Claim
    {
        public CancellationTokenSource TakeOver { get; } = new();

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
