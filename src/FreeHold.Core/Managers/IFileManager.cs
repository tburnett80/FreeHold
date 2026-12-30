namespace FreeHold.Core.Managers;

/// <summary>Stores a user's files and gives them back. A user only ever reaches their own files.</summary>
public interface IFileManager
{
    Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists files oldest first. Returns null when <paramref name="after"/> is not one of the user's files.</summary>
    Task<FilePage?> ListAsync(UserIdentity user, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns null when the user has no such file. The caller disposes the content stream.</summary>
    Task<FileDownload?> DownloadAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a file to the user's bin, from where it can be restored until it is erased. Safe to repeat. False when
    /// the user has no such file.
    /// </summary>
    Task<bool> DeleteAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Lists the bin, oldest file first. Returns null when <paramref name="after"/> is not one of the user's files.</summary>
    Task<FilePage?> ListDeletedAsync(
        UserIdentity user, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes a file out of the bin. Safe to repeat. False when the user has no such file, or it has been erased.
    /// </summary>
    Task<bool> RestoreAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Erases a file in the bin for good, which frees its share of the user's limit. Asking again finishes an erase
    /// that was cut short. False when the file is not in the bin and never was erased.
    /// </summary>
    Task<bool> EraseAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Erases everything in the user's bin.</summary>
    Task EmptyBinAsync(UserIdentity user, CancellationToken cancellationToken = default);

    /// <summary>
    /// For every user, erases what has been in the bin longer than it is kept, and finishes erases that were cut
    /// short.
    /// </summary>
    Task EraseExpiredAsync(CancellationToken cancellationToken = default);
}
