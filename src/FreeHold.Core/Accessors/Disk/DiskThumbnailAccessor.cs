using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>
/// Keeps thumbnails in "thumbnails", named after the storage key of their file, so the library holds only the files
/// themselves. One still arriving is kept in "incoming", where the clean-up of abandoned uploads also finds it.
/// </summary>
public sealed class DiskThumbnailAccessor(DiskStorageSettings settings) : IThumbnailAccessor
{
    private const int BufferSize = 32 * 1024;

    private readonly string _root = Path.GetFullPath(settings.RootPath);

    public async Task<bool> SaveAsync(
        Guid storageKey, Stream content, long length, byte[] sha256, CancellationToken cancellationToken = default)
    {
        var incoming = Path.Combine(_root, "incoming", $"thumbnail-{FileName(Guid.NewGuid())}");
        Directory.CreateDirectory(Path.GetDirectoryName(incoming)!);
        if (new DriveInfo(_root).AvailableFreeSpace - length < settings.MinFreeBytes)
        {
            throw new StorageFullException();
        }

        try
        {
            if (!await ReceiveAsync(incoming, content, length, sha256, cancellationToken))
            {
                return false;
            }

            var path = ThumbnailPath(storageKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Replaces in one step, so a reader gets the earlier thumbnail or this one, never a part.
            File.Move(incoming, path, overwrite: true);
            return true;
        }
        finally
        {
            // Gone already when it was stored.
            File.Delete(incoming);
        }
    }

    public Task<Stream?> OpenAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return Task.FromResult<Stream?>(new FileStream(ThumbnailPath(storageKey), new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    public Task<bool> ExistsAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(File.Exists(ThumbnailPath(storageKey)));
    }

    public Task DeleteAsync(Guid storageKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // File.Delete ignores a missing file but not a missing folder.
        var path = ThumbnailPath(storageKey);
        if (File.Exists(path))
        {
            try
            {
                File.Delete(path);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new IOException($"Could not delete thumbnail {FileName(storageKey)}.", exception);
            }
        }

        return Task.CompletedTask;
    }

    private static async Task<bool> ReceiveAsync(
        string path, Stream content, long length, byte[] sha256, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
            });
            long received = 0;
            int read;
            while (received <= length && (read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                received += read;
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            if (received != length || !hash.GetHashAndReset().AsSpan().SequenceEqual(sha256))
            {
                return false;
            }

            // On the disk before it takes the place of an earlier one.
            file.Flush(flushToDisk: true);
            return true;
        }
        // An error reading the client's stream has no disk code, so it does not look like a full disk.
        catch (IOException exception) when (DiskFileContentAccessor.IsDiskFull(exception))
        {
            throw new StorageFullException(exception);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private string ThumbnailPath(Guid storageKey)
    {
        var name = FileName(storageKey);
        return Path.Combine(_root, "thumbnails", name[..2], name);
    }

    private static string FileName(Guid storageKey) => storageKey.ToString("N", CultureInfo.InvariantCulture);
}
