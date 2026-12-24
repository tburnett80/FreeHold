using FreeHold.Core.Accessors;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class FileManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IFileContentAccessor contents,
    UploadLimits limits,
    TimeProvider timeProvider,
    ILogger<FileManager> logger) : IFileManager
{
    public async Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Length > limits.MaxFileBytes)
        {
            return new UploadResult(UploadOutcome.FileTooLarge, LimitBytes: limits.MaxFileBytes);
        }

        var user = await users.GetOrCreateAsync(request.User.Issuer, request.User.Subject, cancellationToken);

        var existing = await index.FindAsync(user.Id, request.FileId, cancellationToken);
        if (existing is not null)
        {
            return CompareWithExisting(request, existing);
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
            timeProvider.GetUtcNow());

        var refused = await StoreContentAsync(file, request.Content, cancellationToken);
        return refused ?? await AddToIndexAsync(user.Id, request, file, userLimit);
    }

    public async Task<FilePage?> ListAsync(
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

        // One extra shows whether there is another page.
        var files = await index.ListAsync(record.Id, after, limit + 1, cancellationToken);
        var page = files.Take(limit).Select(ToStoredFile).ToList();
        return new FilePage(page, files.Count > limit ? page[^1].Id : null);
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
        if (file is null)
        {
            return null;
        }

        var content = await contents.OpenAsync(file.StorageKey, cancellationToken);
        return new FileDownload(ToStoredFile(file), content);
    }

    /// <summary>Returns the reason the content was refused, or null when it is stored.</summary>
    private async Task<UploadResult?> StoreContentAsync(
        FileRecord file, Stream content, CancellationToken cancellationToken)
    {
        var stored = false;
        try
        {
            var staged = await contents.StageAsync(file.StorageKey, content, file.SizeBytes, cancellationToken);
            if (staged.Length != file.SizeBytes || !staged.Sha256.AsSpan().SequenceEqual(file.Sha256))
            {
                return new UploadResult(UploadOutcome.ContentMismatch);
            }

            await contents.CommitAsync(file.StorageKey, cancellationToken);
            stored = true;
            return null;
        }
        catch (StorageFullException)
        {
            logger.LogError("Upload refused: the file storage is full.");
            return new UploadResult(UploadOutcome.ServerStorageFull);
        }
        finally
        {
            if (!stored)
            {
                await UndoContentAsync(file.StorageKey);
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
            await UndoContentIfUnusedAsync(userId, file.StorageKey);
            throw;
        }

        if (outcome == AddFileOutcome.Added)
        {
            return new UploadResult(UploadOutcome.Created, ToStoredFile(file));
        }

        await UndoContentAsync(file.StorageKey);
        if (outcome == AddFileOutcome.LimitReached)
        {
            return new UploadResult(UploadOutcome.UserLimitReached, LimitBytes: userLimit);
        }

        // Another upload with the same id finished first.
        var winner = await index.FindAsync(userId, request.FileId, CancellationToken.None);
        return winner is null
            ? new UploadResult(UploadOutcome.Conflict)
            : CompareWithExisting(request, winner);
    }

    // The failed call may still have saved the file. Deleting its content then would lose data, so an unused file is
    // left behind when the index cannot confirm.
    private async Task UndoContentIfUnusedAsync(long userId, Guid storageKey)
    {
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

        await UndoContentAsync(storageKey);
    }

    // A failed cleanup only wastes space, so it must not hide the result or the original error.
    private async Task UndoContentAsync(Guid storageKey)
    {
        try
        {
            await contents.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove unused content {StorageKey}.", storageKey);
        }
    }

    private static UploadResult CompareWithExisting(UploadRequest request, FileRecord existing) =>
        existing.SizeBytes == request.Length && existing.Sha256.AsSpan().SequenceEqual(request.Sha256)
            ? new UploadResult(UploadOutcome.AlreadyStored, ToStoredFile(existing))
            : new UploadResult(UploadOutcome.Conflict);

    private static StoredFile ToStoredFile(FileRecord file) =>
        new(file.PublicId, file.Name, file.ContentType, file.SizeBytes, file.Sha256, file.CreatedAt);
}
