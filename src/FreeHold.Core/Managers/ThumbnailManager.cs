using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;
using Microsoft.Extensions.Logging;

namespace FreeHold.Core.Managers;

public sealed class ThumbnailManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IThumbnailAccessor thumbnails,
    IAgeEngine age,
    IReplacedCopyEngine replaced,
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

        var (user, file) = await FindAsync(upload.User, upload.FileId, cancellationToken);
        if (user is null || file is null)
        {
            return ThumbnailOutcome.FileNotFound;
        }

        // A thumbnail is encrypted when its file is, to the current key.
        if (file.EncryptionKey is null && user.PublicKey is not null)
        {
            return ThumbnailOutcome.EncryptionInProgress;
        }

        if (upload.Key != user.PublicKey || (upload.Key is not null && upload.Code is null))
        {
            return ThumbnailOutcome.WrongKey;
        }

        var id = Guid.NewGuid();
        var kept = false;
        try
        {
            if (!await thumbnails.SaveAsync(id, upload.Content, upload.Length, upload.Sha256, cancellationToken))
            {
                return ThumbnailOutcome.ContentMismatch;
            }

            byte[]? payload = null;
            if (upload.Key is not null)
            {
                payload = await PayloadHashAsync(id, cancellationToken);
                if (payload is null)
                {
                    return ThumbnailOutcome.NotEncrypted;
                }
            }

            var details = new ThumbnailDetails(id, upload.Key, upload.Key is null ? null : upload.Code, payload);

            // Not cancellable: the thumbnail has arrived, so finish even if the client has gone. A second try covers
            // another one for the same file arriving at the same moment.
            for (var attempt = 0; attempt < 2 && !kept; attempt++)
            {
                await replaced.RemoveAsync(user.Id, file, CancellationToken.None);
                file = await index.FindAsync(user.Id, upload.FileId, CancellationToken.None);
                if (file is null || file.ErasedAt is not null)
                {
                    return ThumbnailOutcome.FileNotFound;
                }

                kept = await index.SetThumbnailAsync(
                    user.Id, upload.FileId, details, file.Thumbnail?.Id, CancellationToken.None);
            }

            if (!kept)
            {
                return ThumbnailOutcome.FileNotFound;
            }

            if (await index.FindAsync(user.Id, upload.FileId, CancellationToken.None) is { } stored)
            {
                await replaced.RemoveAsync(user.Id, stored, CancellationToken.None);
            }

            return ThumbnailOutcome.Stored;
        }
        catch (StorageFullException)
        {
            logger.LogError("Thumbnail refused: the file storage is full.");
            return ThumbnailOutcome.ServerStorageFull;
        }
        finally
        {
            if (!kept)
            {
                await thumbnails.DeleteAsync(id, CancellationToken.None);
            }
        }
    }

    public async Task<bool> DeleteAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (account, file) = await FindAsync(user, fileId, cancellationToken);

        // A second try covers another thumbnail for the same file arriving at the same moment.
        for (var attempt = 0; attempt < 2 && account is not null && file?.Thumbnail is not null; attempt++)
        {
            await replaced.RemoveAsync(account.Id, file, cancellationToken);
            file = await index.FindAsync(account.Id, fileId, cancellationToken);
            if (file is { ErasedAt: null, Thumbnail: { } thumbnail }
                && await index.ClearThumbnailAsync(account.Id, fileId, thumbnail.Id, cancellationToken))
            {
                // Not cancellable: the row no longer names it.
                if (await index.FindAsync(account.Id, fileId, CancellationToken.None) is { } cleared)
                {
                    await replaced.RemoveAsync(account.Id, cleared, CancellationToken.None);
                }

                return true;
            }
        }

        return false;
    }

    public async Task<ThumbnailDownload?> OpenAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken = default)
    {
        var (_, file) = await FindAsync(user, fileId, cancellationToken);
        if (file?.Thumbnail is not { } thumbnail)
        {
            return null;
        }

        var content = await thumbnails.OpenAsync(thumbnail.Id, cancellationToken);
        return content is null ? null : new ThumbnailDownload(content, thumbnail.Key, thumbnail.Code);
    }

    // Null when it is not an age file.
    private async Task<byte[]?> PayloadHashAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var content = await thumbnails.OpenAsync(id, cancellationToken);
        return content is null || await age.ReadHeaderAsync(content, cancellationToken) is null
            ? null
            : await SHA256.HashDataAsync(content, cancellationToken);
    }

    /// <summary>The user's file, unless it has been erased.</summary>
    private async Task<(UserRecord? User, FileRecord? File)> FindAsync(
        UserIdentity user, Guid fileId, CancellationToken cancellationToken)
    {
        var record = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        if (record is null)
        {
            return (null, null);
        }

        var file = await index.FindAsync(record.Id, fileId, cancellationToken);
        return (record, file?.ErasedAt is null ? file : null);
    }
}
