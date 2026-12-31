namespace FreeHold.Core.Managers;

/// <summary>Stores a user's files and gives them back. A user only ever reaches their own files.</summary>
public interface IFileManager
{
    /// <summary>
    /// Stores a file. When the content fails to arrive, what did arrive is kept, and a later call continues from
    /// there.
    /// </summary>
    Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken cancellationToken = default);

    /// <summary>Renames a file or moves it to another folder. Its content stays as it is.</summary>
    Task<FileDetailsResult> ChangeDetailsAsync(
        FileDetailsChange change, CancellationToken cancellationToken = default);

    /// <summary>
    /// How much of a file the server has: the offset to continue an upload from. The whole size once the file is
    /// stored, and zero when there is nothing.
    /// </summary>
    Task<long> GetUploadOffsetAsync(UserIdentity user, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Lists files oldest first. Returns null when <paramref name="after"/> is not one of the user's files.</summary>
    /// <param name="folder">Only files directly in this folder, spelled as <see cref="ListFoldersAsync"/> gives it.
    /// Null for all.</param>
    Task<FilePage?> ListAsync(
        UserIdentity user,
        Guid? after,
        int limit,
        string? folder = null,
        CancellationToken cancellationToken = default);

    /// <summary>Every folder that holds one of the user's files, and the folders above those, in order.</summary>
    /// <summary>
    /// The user's files changed after a version. Null when the caller has to start again from nothing: the list it
    /// names is not the user's, or the version is one the list has not reached.
    /// </summary>
    Task<FileChangePage?> ListChangesAsync(
        UserIdentity user, string? list, long after, int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListFoldersAsync(UserIdentity user, CancellationToken cancellationToken = default);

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
    /// For every user, erases what has been in the bin longer than it is kept, finishes erases that were cut short,
    /// and removes incomplete uploads that were abandoned.
    /// </summary>
    Task EraseExpiredAsync(CancellationToken cancellationToken = default);
}
