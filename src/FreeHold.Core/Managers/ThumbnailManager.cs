using FreeHold.Core.Accessors;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class ThumbnailManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IThumbnailAccessor thumbnails,
    ThumbnailLimits limits,
    ILogger<ThumbnailManager> logger) : IThumbnailManager
{
    public async Task<ThumbnailOutcome> SaveAsync(
        ThumbnailUpload upload, CancellationToken cancellationToken = default)
    {
        if (upload.Length > limits.MaxBytes)
        {
            return ThumbnailOutcome.TooLarge;
        }

        var (userId, file) = await FindAsync(upload.User, upload.FileId, cancellationToken);
        if (file is null)
        {
            return ThumbnailOutcome.FileNotFound;
        }

        try
        {
            if (!await thumbnails.SaveAsync(
                file.StorageKey, upload.Content, upload.Length, upload.Sha256, cancellationToken))
            {
                return ThumbnailOutcome.ContentMismatch;
            }
        }
        catch (StorageFullException)
        {
            logger.LogError("Thumbnail refused: the file storage is full.");
            return ThumbnailOutcome.ServerStorageFull;
        }

        // The file may have been erased while its thumbnail arrived, which must not outlive it.
        var now = await index.FindAsync(userId, upload.FileId, CancellationToken.None);
        if (now is null || now.ErasedAt is not null)
        {
            await thumbnails.DeleteAsync(file.StorageKey, CancellationToken.None);
            return ThumbnailOutcome.FileNotFound;
        }

        return ThumbnailOutcome.Stored;
    }

    public async Task<Stream?> OpenAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (_, file) = await FindAsync(user, fileId, cancellationToken);
        return file is null ? null : await thumbnails.OpenAsync(file.StorageKey, cancellationToken);
    }

    /// <summary>The user's file, unless it has been erased.</summary>
    private async Task<(long UserId, FileRecord? File)> FindAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return (0, null);
        }

        var file = await index.FindAsync(record.Id, fileId, cancellationToken);
        return (record.Id, file?.ErasedAt is null ? file : null);
    }
}
