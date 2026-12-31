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

    /// <summary>Removes one incomplete upload, unless a call is receiving it. Does nothing if there is none.</summary>
    Task DiscardUploadAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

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

    /// <summary>
    /// Makes a file in the library from what <paramref name="write"/> writes, replacing one already at the path. It is
    /// on the disk, and so is its folder's entry, when the call ends.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for it.</exception>
    Task<StagedContent> CreateAsync(
        string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default);

    /// <summary>Content that is staged and not yet committed, to be looked at.</summary>
    Task<Stream> OpenStagedAsync(Guid storageKey, CancellationToken cancellationToken = default);

    /// <summary>Stores the details file that goes with encrypted content.</summary>
    /// <param name="path">Of the content.</param>
    Task WriteInfoAsync(string path, ReadOnlyMemory<byte> info, CancellationToken cancellationToken = default);

    /// <summary>Null when there is none.</summary>
    Task<byte[]?> ReadInfoAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives content a second place in the library and leaves the first. A second name for the same data is used
    /// where the file system can, so nothing is copied. A name that is taken gets a number. An encrypted file's
    /// details file is not brought along.
    /// </summary>
    /// <returns>The new path.</returns>
    /// <exception cref="FolderUnavailableException">A file or link has the folder's place.</exception>
    /// <exception cref="StorageFullException">There is no room for a copy.</exception>
    Task<string> LinkAsync(
        Guid storageKey,
        string path,
        string folder,
        string fileName,
        bool chosen = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an old copy of content, its details file, and the folders that leaves empty. Does nothing if there is
    /// none. Unlike <see cref="EraseAsync"/> it remembers nothing.
    /// </summary>
    Task RemoveAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Gives up every upload of the user's that is still incomplete.</summary>
    Task DiscardUploadsAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Removes files the server was writing when it last stopped. Only for startup.</summary>
    Task DeleteTemporaryAsync(CancellationToken cancellationToken = default);

    /// <summary>The size of the disk that holds the content, and what is left of it.</summary>
    Task<StorageSpace> GetSpaceAsync(CancellationToken cancellationToken = default);
}

/// <param name="MinFreeBytes">Uploads that would leave less than this free are refused.</param>
public sealed record StorageSpace(long TotalBytes, long FreeBytes, long MinFreeBytes);

/// <summary>What was actually written.</summary>
public sealed record StagedContent(long Length, byte[] Sha256);
