using System.Globalization;
using System.Text.Json;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>Keeps them in "folders/&lt;user&gt;", one file each.</summary>
public sealed class DiskFolderAccessor(DiskStorageSettings settings) : IFolderAccessor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _root = System.IO.Path.GetFullPath(settings.RootPath);

    public async Task<IReadOnlyList<FolderEntry>> ListAsync(
        long userId, CancellationToken cancellationToken = default)
    {
        var folder = new DirectoryInfo(FolderOf(userId));
        var found = new List<FolderEntry>();
        foreach (var file in folder.Exists ? folder.EnumerateFiles("*.json").OrderBy(f => f.Name).ToArray() : [])
        {
            if (!Guid.TryParseExact(System.IO.Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
            {
                continue;
            }

            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(
                    await File.ReadAllBytesAsync(file.FullName, cancellationToken), Json);
                if (stored is not null)
                {
                    found.Add(new FolderEntry(id, stored.Path, stored.Key, stored.Info));
                }
            }
            catch (FileNotFoundException)
            {
                // Deleted since the folder was listed.
            }
        }

        return found;
    }

    public async Task SaveAsync(long userId, FolderEntry folder, CancellationToken cancellationToken = default)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(new Stored(folder.Path, folder.Key, folder.Info), Json);
        Directory.CreateDirectory(_root);
        if (new DriveInfo(_root).AvailableFreeSpace - content.Length < settings.MinFreeBytes)
        {
            throw new StorageFullException();
        }

        await DurableFiles.WriteAsync(
            System.IO.Path.Combine(_root, "incoming"),
            PathOf(userId, folder.Id),
            (file, cancel) => file.WriteAsync(content, cancel).AsTask(),
            cancellationToken);
    }

    public Task<bool> DeleteAsync(long userId, Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(userId, id);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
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
        System.IO.Path.Combine(_root, "folders", userId.ToString(CultureInfo.InvariantCulture));

    private string PathOf(long userId, Guid id) =>
        System.IO.Path.Combine(FolderOf(userId), id.ToString("N", CultureInfo.InvariantCulture) + ".json");

    private sealed record Stored(string? Path, string? Key, byte[]? Info);
}
