using System.Globalization;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>
/// Keeps contacts and events in "records/&lt;user&gt;/&lt;kind&gt;", one file each, apart from the library so that no
/// folder of a user's can collide with them.
/// </summary>
public sealed class DiskRecordContentAccessor(DiskStorageSettings settings) : IRecordContentAccessor
{
    private readonly string _root = Path.GetFullPath(settings.RootPath);

    public async Task SaveAsync(
        long userId,
        string kind,
        Guid contentId,
        bool encrypted,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        if (new DriveInfo(_root).AvailableFreeSpace - content.Length < settings.MinFreeBytes)
        {
            throw new StorageFullException();
        }

        await DurableFiles.WriteAsync(
            Path.Combine(_root, "incoming"),
            PathOf(userId, kind, contentId, encrypted),
            (file, cancel) => file.WriteAsync(content, cancel).AsTask(),
            cancellationToken);
    }

    public async Task<byte[]?> ReadAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default)
    {
        var path = PathOf(userId, kind, contentId, encrypted);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    public Task<Stream?> OpenAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(userId, kind, contentId, encrypted);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task DeleteAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(userId, kind, contentId, encrypted);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task NotePendingAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default) =>
        DurableFiles.WriteAsync(
            Path.Combine(_root, "incoming"),
            PendingPathOf(userId, kind, contentId, encrypted),
            (_, _) => Task.CompletedTask,
            cancellationToken);

    public Task ClearPendingAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PendingPathOf(userId, kind, contentId, encrypted);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PendingContent>> ListPendingAsync(
        DateTimeOffset notedBefore, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var folder = new DirectoryInfo(Path.Combine(_root, "pending"));
        var found = new List<PendingContent>();
        foreach (var file in folder.Exists ? folder.EnumerateFiles() : [])
        {
            // Named "<user>.<kind>.<content>.<json or age>".
            if (file.LastWriteTimeUtc < notedBefore.UtcDateTime
                && file.Name.Split('.') is [var user, var kind and ("contacts" or "events"), var id, var type]
                && long.TryParse(user, NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
                && Guid.TryParseExact(id, "N", out var contentId))
            {
                found.Add(new PendingContent(userId, kind, contentId, type == "age"));
            }
        }

        return Task.FromResult<IReadOnlyList<PendingContent>>(found);
    }

    private string PendingPathOf(long userId, string kind, Guid contentId, bool encrypted) =>
        Path.Combine(
            _root,
            "pending",
            string.Create(
                CultureInfo.InvariantCulture,
                $"{userId}.{kind}.{contentId:N}.{(encrypted ? "age" : "json")}"));

    private string PathOf(long userId, string kind, Guid contentId, bool encrypted) =>
        kind is "contacts" or "events"
            ? Path.Combine(
                _root,
                "records",
                userId.ToString(CultureInfo.InvariantCulture),
                kind,
                contentId.ToString("N", CultureInfo.InvariantCulture) + (encrypted ? ".age" : ".json"))
            : throw new ArgumentException("Unknown kind of record.", nameof(kind));
}
