using System.Globalization;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>Keeps it in "previous/&lt;user&gt;", one file for each item.</summary>
public sealed class DiskPreviousCopyAccessor(DiskStorageSettings settings) : IPreviousCopyAccessor
{
    private readonly string _root = Path.GetFullPath(settings.RootPath);

    public async Task SaveAsync(
        long userId, string item, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var path = PathOf(userId, item);
        if (File.Exists(path))
        {
            return;
        }

        await DurableFiles.WriteAsync(
            Path.Combine(_root, "incoming"),
            path,
            (file, cancel) => file.WriteAsync(data, cancel).AsTask(),
            cancellationToken);
    }

    public async Task<byte[]?> ReadAsync(long userId, string item, CancellationToken cancellationToken = default)
    {
        var path = PathOf(userId, item);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    public Task DeleteAsync(long userId, string item, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(userId, item);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAllAsync(long userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var folder = FolderOf(userId);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    private string FolderOf(long userId) =>
        Path.Combine(_root, "previous", userId.ToString(CultureInfo.InvariantCulture));

    // Names are the server's own: letters, digits and hyphens.
    private string PathOf(long userId, string item) =>
        item.Length > 0 && item.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? Path.Combine(FolderOf(userId), item)
            : throw new ArgumentException("Not an item's name.", nameof(item));
}
