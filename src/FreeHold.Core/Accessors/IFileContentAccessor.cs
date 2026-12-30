namespace FreeHold.Core.Accessors;

/// <summary>
/// Stores file content. It is received as an upload that can be continued after an interruption, then moved into the
/// library under its name.
/// </summary>
public interface IFileContentAccessor
{
    /// <summary>
    /// Adds content to one user's upload of one file, where it cannot be read yet, and stops once the whole exceeds
    /// the expected length. A complete upload is staged under the storage key. An incomplete one, also one whose
    /// content failed to arrive, is kept to be continued. While another call is receiving the same upload, one that
    /// starts from zero is received apart from it and cannot be continued, and one that continues from where the
    /// upload stands takes it over.
    /// </summary>
    /// <param name="offset">How much of the file was already received. Zero starts again.</param>
    /// <param name="expectedLength">The length of the whole file.</param>
    /// <returns>The length and checksum of everything received, this time and before.</returns>
    /// <exception cref="StorageFullException">There is no room for the content.</exception>
    /// <exception cref="UploadInProgressException">
    /// Another call is receiving the upload, and it has not stopped at the offset.
    /// </exception>
    /// <exception cref="UploadStalledException">
    /// Nothing arrived for too long, or a newer call took the upload over. What did arrive is kept.
    /// </exception>
    /// <exception cref="OffsetMismatchException">The offset is not what has been received.</exception>
    Task<StagedContent> StageAsync(
        long userId,
        Guid publicId,
        Guid storageKey,
        Stream content,
        long offset,
        long expectedLength,
        CancellationToken cancellationToken = default);

    /// <summary>How much of an incomplete upload has been received. Zero when there is none.</summary>
    Task<long> GetReceivedLengthAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>Removes uploads, incomplete or staged, that nothing has been added to since a time.</summary>
    Task DeleteAbandonedAsync(DateTimeOffset notWrittenSince, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether content can be committed to a folder of the library, so that content for one that cannot is not
    /// received at all.
    /// </summary>
    /// <param name="chosen">The user chose the folder, so it is refused when a file has the name of one of its parts
    /// or one of them is a link.</param>
    Task<bool> IsFolderUsableAsync(string folder, bool chosen, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes staged content permanent in a folder of the library, and returns its path there. A file already using
    /// the name is never replaced: the new one gets a number added to its name. A folder that differs from an existing
    /// one only in case or Unicode form is that one.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for the content.</exception>
    /// <exception cref="FolderUnavailableException">The folder cannot be used.</exception>
    Task<string> CommitAsync(
        Guid storageKey,
        string folder,
        string fileName,
        bool chosen = false,
        CancellationToken cancellationToken = default);

    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null for content stored before the library.</param>
    Task<Stream> OpenAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);

    /// <summary>Removes content, staged or permanent. Does nothing if there is none.</summary>
    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null when the content was never committed, or
    /// was stored before the library.</param>
    Task DeleteAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Frees the space of permanent content for good. Unlike <see cref="DeleteAsync"/> it remembers having done so:
    /// asking again never removes a file that has since taken the same place in the library.
    /// </summary>
    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null for content stored before the library.</param>
    Task EraseAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);
}

/// <summary>What was actually written.</summary>
public sealed record StagedContent(long Length, byte[] Sha256);
