using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace FreeHold.Core.Accessors.Disk;

/// <param name="RootPath">Folder that holds all file content.</param>
/// <param name="MinFreeBytes">Uploads that would leave less free space than this are refused.</param>
public sealed record DiskStorageSettings(string RootPath, long MinFreeBytes);

/// <summary>
/// Keeps content in "library", in folders and under names the caller chooses, and refuses any that lead out of it.
/// Content still arriving is kept apart, named after its storage key. Register it as a singleton: its lock keeps two
/// uploads from taking the same name.
/// </summary>
public sealed class DiskFileContentAccessor(DiskStorageSettings settings) : IFileContentAccessor
{
    private const int BufferSize = 128 * 1024;

    // "No space left" and "quota exceeded" on Linux, then "disk full" on Windows
    private static readonly int[] DiskFullErrors = [28, 122, unchecked((int)0x80070070)];

    private readonly string _root = Path.GetFullPath(settings.RootPath);
    private readonly Lock _naming = new();

    public async Task<StagedContent> StageAsync(
        Guid storageKey, Stream content, long expectedLength, CancellationToken cancellationToken = default)
    {
        var path = StagedPath(storageKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (new DriveInfo(_root).AvailableFreeSpace - expectedLength < settings.MinFreeBytes)
        {
            throw new StorageFullException();
        }

        await using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous,
            BufferSize = 0,
        });

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long length = 0;
            int read;
            while (length <= expectedLength && (read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                length += read;
                hash.AppendData(buffer, 0, read);
                await WriteAsync(file, buffer.AsMemory(0, read), cancellationToken);
            }

            Flush(file);
            return new StagedContent(length, hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Task<string> CommitAsync(
        Guid storageKey, string folder, string fileName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(LibraryPath($"{folder}/{fileName}"))!;
        try
        {
            lock (_naming)
            {
                Directory.CreateDirectory(directory);
                var name = FreeName(directory, fileName);

                // Without overwrite, so a file put there by something else meanwhile is not lost.
                File.Move(StagedPath(storageKey), Path.Combine(directory, name), overwrite: false);
                return Task.FromResult($"{folder}/{name}");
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

    private static string FileName(Guid storageKey) => storageKey.ToString("N", CultureInfo.InvariantCulture);
}
