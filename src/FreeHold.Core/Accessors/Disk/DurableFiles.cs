using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>
/// Writes a file so that it, and its name, are on the disk before the caller gives up any older copy: into a temporary
/// file, which is flushed, then renamed, and the folder flushed.
/// </summary>
internal static class DurableFiles
{
    public const string TemporaryPrefix = "tmp-";

    public static async Task<StagedContent> WriteAsync(
        string temporaryFolder,
        string target,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(temporaryFolder, $"{TemporaryPrefix}{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporaryFolder);
            StagedContent written;
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                await write(file, cancellationToken);
                file.Flush(flushToDisk: true);
                file.Position = 0;
                written = new StagedContent(file.Length, await SHA256.HashDataAsync(file, cancellationToken));
            }

            var folder = Path.GetDirectoryName(target)!;
            var existing = folder;
            while (!Directory.Exists(existing))
            {
                existing = Path.GetDirectoryName(existing)!;
            }

            Directory.CreateDirectory(folder);
            File.Move(temporary, target, overwrite: true);

            // Also the folders made just now, whose own names are in the folders above.
            for (var flush = folder; flush.Length >= existing.Length; flush = Path.GetDirectoryName(flush)!)
            {
                FlushFolder(flush);
            }

            return written;
        }
        catch (IOException exception) when (DiskFileContentAccessor.IsDiskFull(exception))
        {
            throw new StorageFullException(exception);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    // .NET cannot open a folder to flush it. Windows needs no such step for a rename.
    private static void FlushFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var descriptor = Open(folder, 0);
        if (descriptor < 0)
        {
            throw new IOException("Could not open a folder to flush it.");
        }

        try
        {
            if (Sync(descriptor) != 0)
            {
                throw new IOException("Could not flush a folder to the disk.");
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Sync(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);
}
