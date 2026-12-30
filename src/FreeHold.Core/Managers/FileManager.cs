using System.Globalization;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class FileManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IFileContentAccessor contents,
    IThumbnailAccessor thumbnails,
    ILibraryPathEngine paths,
    UploadLimits limits,
    BinRetention retention,
    UploadRetention uploadRetention,
    TimeProvider timeProvider,
    ILogger<FileManager> logger) : IFileManager
{
    // How many files of a bin are read at a time when it is emptied.
    private const int BinBatch = 100;

    public async Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Length > limits.MaxFileBytes)
        {
            return new UploadResult(UploadOutcome.FileTooLarge, LimitBytes: limits.MaxFileBytes);
        }

        string? folder = null;
        if (request.Folder is not null)
        {
            folder = paths.ReadFolder(request.Folder);
            if (folder is null)
            {
                return new UploadResult(UploadOutcome.InvalidFolder);
            }
        }

        var user = await users.GetOrCreateAsync(request.User.Issuer, request.User.Subject, cancellationToken);

        var existing = await index.FindAsync(user.Id, request.FileId, cancellationToken);
        if (existing is not null)
        {
            return await CompareWithExistingAsync(request, existing, cancellationToken);
        }

        // Checked again when the file is added. This check avoids receiving content that cannot be kept.
        var userLimit = user.StorageLimitBytes ?? limits.MaxUserBytes;
        var used = await index.GetUsedBytesAsync(user.Id, cancellationToken);
        if (request.Length > userLimit - used)
        {
            return new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: userLimit);
        }

        var file = new FileRecord(
            request.FileId,
            Guid.NewGuid(),
            request.Name,
            request.ContentType,
            request.Length,
            request.Sha256,
            timeProvider.GetUtcNow(),
            request.TakenAt,
            GroupId: request.GroupId);

        var place = paths.Place(user.Id, request.TakenAt, request.Name, folder);
        if (!await contents.IsFolderUsableAsync(place.Folder, place.Chosen, cancellationToken))
        {
            return new UploadResult(UploadOutcome.FolderUnavailable);
        }

        var (refused, path) = await StoreContentAsync(user.Id, request, file, place, cancellationToken);
        return refused ?? await AddToIndexAsync(user.Id, request, file with { Path = path }, userLimit);
    }

    public async Task<long> GetUploadOffsetAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (record, file) = await FindAsync(user, fileId, cancellationToken);
        if (record is null)
        {
            return 0;
        }

        if (file is not null)
        {
            return file.DeletedAt is null ? file.SizeBytes : 0;
        }

        return await contents.GetReceivedLengthAsync(record.Id, fileId, cancellationToken);
    }

    public async Task<FilePage?> ListAsync(
        UserIdentity user,
        Guid? after,
        int limit,
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return after is null ? new FilePage([], null) : null;
        }

        if (after is { } afterId && await index.FindAsync(record.Id, afterId, cancellationToken) is null)
        {
            return null;
        }

        // One extra shows whether there is another page.
        var folderPath = folder is null
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{record.Id}/{folder}");
        var files = await index.ListAsync(record.Id, after, limit + 1, folderPath, cancellationToken);
        return await ToPageAsync(files, limit, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListFoldersAsync(
        UserIdentity user, CancellationToken cancellationToken = default)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return [];
        }

        var folders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in await index.ListPathsAsync(record.Id, cancellationToken))
        {
            // Stops at the first one already there, whose parents are too.
            var folder = paths.FolderOf(path);
            while (folder.Length > 0 && folders.Add(folder))
            {
                folder = folder[..Math.Max(folder.LastIndexOf('/'), 0)];
            }
        }

        return [.. folders];
    }

    public async Task<FileDownload?> DownloadAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return null;
        }

        var file = await index.FindAsync(record.Id, fileId, cancellationToken);
        if (file is null || file.DeletedAt is not null)
        {
            return null;
        }

        var content = await contents.OpenAsync(file.StorageKey, file.Path, cancellationToken);
        return new FileDownload(await ToStoredFileAsync(file, cancellationToken), content);
    }

    public async Task<bool> DeleteAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (record, file) = await FindAsync(user, fileId, cancellationToken);
        if (record is null || file is null || file.ErasedAt is not null)
        {
            return false;
        }

        if (file.DeletedAt is null)
        {
            await index.MarkDeletedAsync(record.Id, fileId, timeProvider.GetUtcNow(), cancellationToken);
        }

        return true;
    }

    public async Task<FilePage?> ListDeletedAsync(
        UserIdentity user, Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return after is null ? new FilePage([], null) : null;
        }

        if (after is { } afterId && await index.FindAsync(record.Id, afterId, cancellationToken) is null)
        {
            return null;
        }

        var files = await index.ListDeletedAsync(record.Id, after, limit + 1, cancellationToken);
        return await ToPageAsync(files, limit, cancellationToken);
    }

    public async Task<bool> RestoreAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (record, file) = await FindAsync(user, fileId, cancellationToken);
        if (record is null || file is null || file.ErasedAt is not null)
        {
            return false;
        }

        // Fails when an erase got there first.
        return file.DeletedAt is null || await index.RestoreAsync(record.Id, fileId, cancellationToken);
    }

    public async Task<bool> EraseAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (record, file) = await FindAsync(user, fileId, cancellationToken);
        if (record is null || file is null || file.DeletedAt is null)
        {
            return false;
        }

        // Marked first, so that nothing can restore a file whose content is going. When it was restored meanwhile,
        // it is left alone.
        if (file.ErasedAt is null
            && !await index.MarkErasedAsync(record.Id, fileId, timeProvider.GetUtcNow(), cancellationToken))
        {
            return false;
        }

        // Not cancellable: the file is already marked, so finish even if the client has gone.
        await EraseContentAsync(file.StorageKey, file.Path, CancellationToken.None);
        return true;
    }

    public async Task EmptyBinAsync(UserIdentity user, CancellationToken cancellationToken = default)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return;
        }

        IReadOnlyList<FileRecord> files;
        do
        {
            files = await index.ListDeletedAsync(record.Id, null, BinBatch, cancellationToken);
            foreach (var file in files)
            {
                if (await index.MarkErasedAsync(
                    record.Id, file.PublicId, timeProvider.GetUtcNow(), cancellationToken))
                {
                    await EraseContentAsync(file.StorageKey, file.Path, CancellationToken.None);
                }
            }
        }
        while (files.Count == BinBatch);
    }

    public async Task EraseExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        try
        {
            await contents.DeleteAbandonedAsync(now - uploadRetention.Period, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove abandoned uploads.");
        }

        await index.MarkExpiredErasedAsync(now - retention.Period, now, cancellationToken);
        foreach (var erased in await index.ListErasedAsync(cancellationToken))
        {
            try
            {
                await EraseContentAsync(erased.StorageKey, erased.Path, cancellationToken);
            }
            catch (IOException exception)
            {
                logger.LogWarning(exception, "Could not erase deleted content {StorageKey}.", erased.StorageKey);
            }
        }
    }

    // The thumbnail goes first: should it fail, the file's place is not yet free, so the next clean-up tries both again.
    private async Task EraseContentAsync(Guid storageKey, string? path, CancellationToken cancellationToken)
    {
        await thumbnails.DeleteAsync(storageKey, cancellationToken);
        await contents.EraseAsync(storageKey, path, cancellationToken);
    }

    private async Task<(UserRecord? User, FileRecord? File)> FindAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        return record is null
            ? (null, null)
            : (record, await index.FindAsync(record.Id, fileId, cancellationToken));
    }

    /// <summary>Returns the reason the content was refused, or the path where it is stored.</summary>
    private async Task<(UploadResult? Refused, string? Path)> StoreContentAsync(
        long userId,
        UploadRequest request,
        FileRecord file,
        LibraryPlace place,
        CancellationToken cancellationToken)
    {
        var stored = false;
        try
        {
            var staged = await contents.StageAsync(
                userId,
                file.PublicId,
                file.StorageKey,
                request.Content,
                request.Offset,
                file.SizeBytes,
                cancellationToken);
            if (staged.Length != file.SizeBytes || !staged.Sha256.AsSpan().SequenceEqual(file.Sha256))
            {
                return (new UploadResult(UploadOutcome.ContentMismatch), null);
            }

            var path = await contents.CommitAsync(
                file.StorageKey, place.Folder, place.FileName, place.Chosen, cancellationToken);
            stored = true;
            return (null, path);
        }
        catch (FolderUnavailableException)
        {
            // A file or link took the folder's place while the content arrived.
            return (new UploadResult(UploadOutcome.FolderUnavailable), null);
        }
        catch (UploadStalledException)
        {
            logger.LogWarning("Upload of file {FileId} given up: it stopped arriving or was taken over.", file.PublicId);
            return (new UploadResult(UploadOutcome.Stalled), null);
        }
        catch (UploadInProgressException)
        {
            logger.LogInformation("Upload of file {FileId} refused: it is still being received.", file.PublicId);
            return (new UploadResult(UploadOutcome.UploadInProgress), null);
        }
        catch (OffsetMismatchException exception)
        {
            logger.LogInformation("Upload of file {FileId} refused: wrong offset.", file.PublicId);
            return (new UploadResult(UploadOutcome.OffsetMismatch, OffsetBytes: exception.Received), null);
        }
        catch (StorageFullException)
        {
            logger.LogError("Upload refused: the file storage is full.");
            return (new UploadResult(UploadOutcome.ServerStorageFull), null);
        }
        finally
        {
            if (!stored)
            {
                await UndoContentAsync(file.StorageKey, null);
            }
        }
    }

    // Not cancellable: the content is already safe, so finish even if the client has gone.
    private async Task<UploadResult> AddToIndexAsync(
        long userId, UploadRequest request, FileRecord file, long userLimit)
    {
        AddFileOutcome outcome;
        try
        {
            outcome = await index.AddAsync(userId, file, userLimit, CancellationToken.None);
        }
        catch (DataStoreException)
        {
            await UndoContentIfUnusedAsync(userId, file);
            throw;
        }

        if (outcome == AddFileOutcome.Added)
        {
            return new UploadResult(UploadOutcome.Created, ToStoredFile(file, hasThumbnail: false));
        }

        await UndoContentAsync(file.StorageKey, file.Path);
        if (outcome == AddFileOutcome.LimitReached)
        {
            return new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: userLimit);
        }

        // Another upload with the same id finished first.
        var winner = await index.FindAsync(userId, request.FileId, CancellationToken.None);
        return winner is null
            ? new UploadResult(UploadOutcome.Conflict)
            : await CompareWithExistingAsync(request, winner, CancellationToken.None);
    }

    // The failed call may still have saved the file. Deleting its content then would lose data, so an unused file is
    // left behind when the index cannot confirm.
    private async Task UndoContentIfUnusedAsync(long userId, FileRecord file)
    {
        var storageKey = file.StorageKey;
        try
        {
            if (await index.IsContentInUseAsync(userId, storageKey, CancellationToken.None))
            {
                return;
            }
        }
        catch (DataStoreException)
        {
            logger.LogWarning("Kept content {StorageKey}: could not check whether it is in use.", storageKey);
            return;
        }

        await UndoContentAsync(storageKey, file.Path);
    }

    // A failed cleanup only wastes space, so it must not hide the result or the original error.
    private async Task UndoContentAsync(Guid storageKey, string? path)
    {
        try
        {
            await contents.DeleteAsync(storageKey, path, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove unused content {StorageKey}.", storageKey);
        }
    }

    private async Task<UploadResult> CompareWithExistingAsync(
        UploadRequest request, FileRecord existing, CancellationToken cancellationToken) =>
        existing.DeletedAt is null && existing.SizeBytes == request.Length && existing.Sha256.AsSpan().SequenceEqual(request.Sha256)
            ? new UploadResult(UploadOutcome.AlreadyStored, await ToStoredFileAsync(existing, cancellationToken))
            : new UploadResult(UploadOutcome.Conflict);

    private async Task<FilePage> ToPageAsync(
        IReadOnlyList<FileRecord> files, int limit, CancellationToken cancellationToken)
    {
        var page = new List<StoredFile>();
        foreach (var file in files.Take(limit))
        {
            page.Add(await ToStoredFileAsync(file, cancellationToken));
        }

        return new FilePage(page, files.Count > limit ? page[^1].Id : null);
    }

    private async Task<StoredFile> ToStoredFileAsync(FileRecord file, CancellationToken cancellationToken) =>
        ToStoredFile(file, await thumbnails.ExistsAsync(file.StorageKey, cancellationToken));

    private StoredFile ToStoredFile(FileRecord file, bool hasThumbnail) =>
        new(
            file.PublicId,
            file.Name,
            file.ContentType,
            file.SizeBytes,
            file.Sha256,
            file.CreatedAt,
            file.TakenAt,
            file.GroupId,
            file.DeletedAt,
            file.DeletedAt + retention.Period,
            hasThumbnail,
            file.Path is null ? null : paths.FolderOf(file.Path));
}
