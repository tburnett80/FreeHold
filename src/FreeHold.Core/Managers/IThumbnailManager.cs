namespace FreeHold.Core.Managers;

/// <summary>
/// Keeps the thumbnail a client made of a file, and gives it back. A user only ever reaches the thumbnails of their
/// own files.
/// </summary>
public interface IThumbnailManager
{
    /// <summary>
    /// Stores a file's thumbnail, replacing any there is. A file in the bin can have one too; an erased file cannot.
    /// </summary>
    Task<ThumbnailOutcome> SaveAsync(ThumbnailUpload upload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a file's thumbnail and keeps the file. False when the user has no such file, or it has no thumbnail.
    /// </summary>
    Task<bool> DeleteAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns null when the user has no such file, or it has no thumbnail. The caller disposes the stream.
    /// </summary>
    Task<ThumbnailDownload?> OpenAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);
}
