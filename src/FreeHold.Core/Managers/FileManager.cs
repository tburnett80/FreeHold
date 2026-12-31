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
    IAgeEngine age,
    IReplacedCopyEngine replaced,
    ILimitEngine limits,
    BinRetention retention,
    RemovedRetention removed,
    IRecordAccessor records,
    AccessSettings access,
    UploadRetention uploadRetention,
    TimeProvider timeProvider,
    ILogger<FileManager> logger) : IFileManager
{
    private const string BinaryType = "application/octet-stream";

    // How many files of a bin are read at a time when it is emptied.
    private const int BinBatch = 100;

    public async Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default)
    {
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
        if (request.Key != user.PublicKey)
        {
            return request.Key is null
                ? new UploadResult(UploadOutcome.EncryptionRequired)
                : new UploadResult(UploadOutcome.WrongKey, CurrentKey: user.PublicKey);
        }

        var encrypted = request.Key is not null;
        if (encrypted && !await IsAgeFileAsync(request.Info, cancellationToken))
        {
            return new UploadResult(UploadOutcome.NotEncrypted);
        }

        var limit = await limits.GetAsync(user, cancellationToken);
        if (request.Length > limit.MaxFileBytes)
        {
            return new UploadResult(UploadOutcome.FileTooLarge, LimitBytes: limit.MaxFileBytes);
        }

        var existing = await index.FindAsync(user.Id, request.FileId, cancellationToken);
        if (existing is not null)
        {
            return await CompareWithExistingAsync(request, existing, cancellationToken);
        }

        if (request.EditOf is { } original
            && await index.FindAsync(user.Id, original, cancellationToken) is not { ErasedAt: null })
        {
            return new UploadResult(UploadOutcome.UnknownOriginal);
        }

        // Checked again when the file is added. This check avoids receiving content that cannot be kept.
        var userLimit = limit.MaxUserBytes;
        var used = await index.GetUsedBytesAsync(user.Id, cancellationToken);
        if (request.Length > userLimit - used)
        {
            return new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: userLimit);
        }

        var file = new FileRecord(
            request.FileId,
            Guid.NewGuid(),
            encrypted ? "" : request.Name,
            encrypted ? BinaryType : request.ContentType,
            request.Length,
            request.Sha256,
            timeProvider.GetUtcNow(),
            encrypted ? null : request.TakenAt,
            GroupId: request.GroupId,
            ContentTag: request.ContentTag,
            ContentTagKey: request.ContentTag is null ? null : request.Key,
            EncryptionKey: request.Key,
            EditOf: request.EditOf);

        var place = encrypted
            ? paths.PlaceEncrypted(user.Id, file.StorageKey)
            : paths.Place(user.Id, request.TakenAt, request.Name, folder);
        if (!await contents.IsFolderUsableAsync(place.Folder, place.Chosen, cancellationToken))
        {
            return new UploadResult(UploadOutcome.FolderUnavailable);
        }

        try
        {
            var (refused, path) = await StoreContentAsync(user.Id, request, file, place, cancellationToken);
            return refused ?? await AddToIndexAsync(user.Id, request, file with { Path = path }, userLimit);
        }
        finally
        {
            await DiscardLeftoverAsync(user.Id, request.FileId);
        }
    }

    // Once a file is stored, an incomplete upload of it can never be continued. One that another call was receiving
    // when the file was stored is removed here when that call ends without finishing it.
    private async Task DiscardLeftoverAsync(long userId, Guid fileId)
    {
        try
        {
            if (await contents.GetReceivedLengthAsync(userId, fileId, CancellationToken.None) > 0
                && await index.FindAsync(userId, fileId, CancellationToken.None) is not null)
            {
                await contents.DiscardUploadAsync(userId, fileId, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is DataStoreException or IOException or UnauthorizedAccessException)
        {
            // The clean-up of abandoned uploads removes it later.
            logger.LogWarning(exception, "Could not remove what was left of an upload of file {FileId}.", fileId);
        }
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
        return await ToPageAsync(files, limit, RetentionOf(record), cancellationToken);
    }

    public async Task<FileChangePage?> ListChangesAsync(
        UserIdentity user, string? list, long after, int limit, CancellationToken cancellationToken = default)
    {
        var record = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);

        // One extra shows whether there is another page.
        var changes = await index.ListChangesAsync(record.Id, after, limit + 1, cancellationToken);
        var known = list is null ? after == 0 : list == changes.ListId && after <= changes.LastVersion;
        if (!known)
        {
            return null;
        }

        var kept = RetentionOf(record);
        var page = new List<object>();
        var next = after;
        foreach (var file in changes.Files.Take(limit))
        {
            page.Add(file.ErasedAt is null
                ? await ToStoredFileAsync(file, kept, cancellationToken)
                : new ErasedFile(file.PublicId));
            next = file.Version;
        }

        return new FileChangePage(changes.ListId, page, next, changes.Files.Count > limit, changes.LiveCount);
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

        Stream content;
        try
        {
            content = await contents.OpenAsync(file.StorageKey, file.Path, cancellationToken);
        }
        catch (IOException)
        {
            // The content may have been given a new place just now.
            file = await index.FindAsync(record.Id, fileId, cancellationToken) ?? file;
            content = await contents.OpenAsync(file.StorageKey, file.Path, cancellationToken);
        }

        return new FileDownload(await ToStoredFileAsync(file, RetentionOf(record), cancellationToken), content);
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
        return await ToPageAsync(files, limit, RetentionOf(record), cancellationToken);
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
        await EraseContentAsync(record.Id, fileId, CancellationToken.None);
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
                    await EraseContentAsync(record.Id, file.PublicId, CancellationToken.None);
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
            await replaced.RemoveAbandonedAsync(now - uploadRetention.Period, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove abandoned uploads and content.");
        }

        foreach (var user in await users.ListAsync(cancellationToken))
        {
            var status = user.Status;
            if (status is UserStatus.Removed or UserStatus.Declined && access.Names(user))
            {
                // Named an admin since. Their data is theirs again, also should they later not be named.
                await users.SetStatusAsync(user.Id, UserStatus.Approved, now, cancellationToken);
                status = UserStatus.Approved;
            }

            // A removed user's data is kept a while, so that the removal can be undone.
            if (status == UserStatus.Removed && user.StatusChangedAt <= now - removed.Period)
            {
                await index.MarkAllErasedAsync(user.Id, now, cancellationToken);
                await records.EraseAllAsync(user.Id, now, cancellationToken);
                await RemoveReplacedAsync(user.Id, cancellationToken);
                continue;
            }

            var cutoff = now - RetentionOf(user);
            await index.MarkExpiredErasedAsync(user.Id, cutoff, now, cancellationToken);
            await records.EraseExpiredAsync(user.Id, cutoff, now, cancellationToken);
            await RemoveReplacedAsync(user.Id, cancellationToken);
        }

        foreach (var erased in await index.ListErasedAsync(cancellationToken))
        {
            try
            {
                await EraseContentAsync(erased, cancellationToken);
            }
            catch (IOException exception)
            {
                logger.LogWarning(exception, "Could not erase deleted content {StorageKey}.", erased.StorageKey);
            }
        }
    }

    // The thumbnail goes first: should it fail, the file's place is not yet free, so the next clean-up tries both again.
    private async Task EraseContentAsync(DeletedContent erased, CancellationToken cancellationToken)
    {
        if (erased.ThumbnailId is { } thumbnail)
        {
            await thumbnails.DeleteAsync(thumbnail, cancellationToken);
        }

        await contents.EraseAsync(erased.StorageKey, erased.Path, cancellationToken);
    }

    // Read again, as the content may have been given a new place since the file was looked up.
    private async Task EraseContentAsync(long userId, Guid fileId, CancellationToken cancellationToken)
    {
        if (await index.FindAsync(userId, fileId, cancellationToken) is { } file)
        {
            await EraseContentAsync(
                new DeletedContent(file.StorageKey, file.Path, file.Thumbnail?.Id), cancellationToken);
            await replaced.RemoveAsync(userId, file, cancellationToken);
        }
    }

    // An old copy that could not be deleted when it was replaced is tried again here.
    private async Task RemoveReplacedAsync(long userId, CancellationToken cancellationToken)
    {
        try
        {
            await replaced.RemoveAllAsync(userId, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove replaced copies.");
        }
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

            if (file.EncryptionKey is not null && !await IsStagedAgeFileAsync(file.StorageKey, cancellationToken))
            {
                return (new UploadResult(UploadOutcome.NotEncrypted), null);
            }

            var path = await contents.CommitAsync(
                file.StorageKey, place.Folder, place.FileName, place.Chosen, cancellationToken);
            if (request.Info is not null)
            {
                try
                {
                    await contents.WriteInfoAsync(path, request.Info, cancellationToken);
                    stored = true;
                }
                finally
                {
                    if (!stored)
                    {
                        await UndoContentAsync(file.StorageKey, path);
                    }
                }
            }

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
            return new UploadResult(UploadOutcome.Created, ToStoredFile(file, request.Info, retention.Period));
        }

        await UndoContentAsync(file.StorageKey, file.Path);
        if (outcome is AddFileOutcome.EncryptionRequired or AddFileOutcome.WrongKey)
        {
            return new UploadResult(
                outcome == AddFileOutcome.WrongKey ? UploadOutcome.WrongKey : UploadOutcome.EncryptionRequired);
        }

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
            if (path is not null)
            {
                await contents.RemoveAsync(path, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove unused content {StorageKey}.", storageKey);
        }
    }

    private async Task<UploadResult> CompareWithExistingAsync(
        UploadRequest request, FileRecord existing, CancellationToken cancellationToken) =>
        existing.DeletedAt is null && existing.SizeBytes == request.Length && existing.Sha256.AsSpan().SequenceEqual(request.Sha256)
            ? new UploadResult(
                UploadOutcome.AlreadyStored, await ToStoredFileAsync(existing, retention.Period, cancellationToken))
            : new UploadResult(UploadOutcome.Conflict);

    private async Task<FilePage> ToPageAsync(
        IReadOnlyList<FileRecord> files, int limit, TimeSpan kept, CancellationToken cancellationToken)
    {
        var page = new List<StoredFile>();
        foreach (var file in files.Take(limit))
        {
            page.Add(await ToStoredFileAsync(file, kept, cancellationToken));
        }

        return new FilePage(page, files.Count > limit ? page[^1].Id : null);
    }

    private TimeSpan RetentionOf(UserRecord user) =>
        user.DeletedRetentionDays is { } days ? TimeSpan.FromDays(days) : retention.Period;

    private async Task<StoredFile> ToStoredFileAsync(
        FileRecord file, TimeSpan kept, CancellationToken cancellationToken) =>
        ToStoredFile(
            file,
            file.EncryptionKey is null || file.Path is null
                ? null
                : await contents.ReadInfoAsync(file.Path, cancellationToken),
            kept);

    private StoredFile ToStoredFile(FileRecord file, byte[]? info, TimeSpan kept)
    {
        var encrypted = file.EncryptionKey is not null;
        return new(
            file.PublicId,
            encrypted ? null : file.Name,
            encrypted ? null : file.ContentType,
            file.SizeBytes,
            file.Sha256,
            file.CreatedAt,
            file.TakenAt,
            file.GroupId,
            file.DeletedAt,
            file.DeletedAt + kept,
            file.Thumbnail is not null,
            encrypted || file.Path is null ? null : paths.FolderOf(file.Path),
            file.ContentTag,
            file.EditOf,
            file.EncryptionKey,
            info);
    }

    private async Task<bool> IsAgeFileAsync(byte[]? file, CancellationToken cancellationToken)
    {
        if (file is null)
        {
            return false;
        }

        using var stream = new MemoryStream(file, writable: false);
        return await age.ReadHeaderAsync(stream, cancellationToken) is not null;
    }

    private async Task<bool> IsStagedAgeFileAsync(Guid storageKey, CancellationToken cancellationToken)
    {
        await using var stream = await contents.OpenStagedAsync(storageKey, cancellationToken);
        return await age.ReadHeaderAsync(stream, cancellationToken) is not null;
    }
}
