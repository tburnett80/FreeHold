using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace FreeHold.Core.Accessors.Disk;

/// <param name="RootPath">Folder that holds all file content.</param>
/// <param name="MinFreeBytes">Uploads that would leave less free space than this are refused.</param>
public sealed record DiskStorageSettings(string RootPath, long MinFreeBytes);

/// <summary>
/// Keeps content in files named after their storage key. Nothing supplied by a client is used in a path.
/// </summary>
public sealed class DiskFileContentAccessor(DiskStorageSettings settings) : IFileContentAccessor
{
    private const int BufferSize = 128 * 1024;

    // "No space left" and "quota exceeded" on Linux, then "disk full" on Windows
    private static readonly int[] DiskFullErrors = [28, 122, unchecked((int)0x80070070)];

    private readonly string _root = Path.GetFullPath(settings.RootPath);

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

    public Task CommitAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var path = PermanentPath(storageKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(StagedPath(storageKey), path);
        return Task.CompletedTask;
    }

    public Task<Stream> OpenAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<Stream>(new FileStream(PermanentPath(storageKey), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        }));
    }

    public Task DeleteAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var path in new[] { StagedPath(storageKey), PermanentPath(storageKey) })
        {
            // File.Delete ignores a missing file but not a missing folder.
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        return Task.CompletedTask;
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

    // Split into 256 folders so no single folder grows too large.
    private string PermanentPath(Guid storageKey)
    {
        var name = FileName(storageKey);
        return Path.Combine(_root, "content", name[..2], name);
    }

    private static string FileName(Guid storageKey) => storageKey.ToString("N", CultureInfo.InvariantCulture);
}
