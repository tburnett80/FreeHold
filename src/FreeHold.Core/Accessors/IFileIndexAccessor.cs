namespace FreeHold.Core.Accessors;

/// <summary>Knows which files exist and who owns them. Every call is limited to one user.</summary>
public interface IFileIndexAccessor
{
    /// <summary>
    /// False when the files table lacks columns this server needs, as in a database made by an earlier version.
    /// </summary>
    Task<bool> HasCurrentTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds a file, also one that was deleted.</summary>
    Task<FileRecord?> FindAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>Lists files that are not deleted, in the order they were added, after the given file.</summary>
    /// <param name="folderPath">Only files directly in this folder of the library, matched exactly. Null for
    /// all.</param>
    Task<IReadOnlyList<FileRecord>> ListAsync(
        long userId,
        Guid? afterPublicId,
        int limit,
        string? folderPath = null,
        CancellationToken cancellationToken = default);

    /// <summary>The library paths of the user's files that are not deleted.</summary>
    Task<IReadOnlyList<string>> ListPathsAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Lists the files in the user's bin: deleted and not yet erased. Paged like <see cref="ListAsync"/>.</summary>
    Task<IReadOnlyList<FileRecord>> ListDeletedAsync(
        long userId, Guid? afterPublicId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Marks a file as deleted. False when the user has no such file that is not deleted already.</summary>
    Task<bool> MarkDeletedAsync(
        long userId, Guid publicId, DateTimeOffset deletedAt, CancellationToken cancellationToken = default);

    /// <summary>Takes a file out of the bin. False when it is not in it.</summary>
    Task<bool> RestoreAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that a file in the bin is to be erased, after which it cannot be restored. False when it is not in
    /// the bin.
    /// </summary>
    Task<bool> MarkErasedAsync(
        long userId, Guid publicId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Does the same as <see cref="MarkErasedAsync"/> for every user's files deleted at or before a time.
    /// </summary>
    Task MarkExpiredErasedAsync(
        DateTimeOffset deletedBefore, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// The content of every user's erased files, leaving out any whose place in the library another file now has.
    /// </summary>
    Task<IReadOnlyList<DeletedContent>> ListErasedAsync(CancellationToken cancellationToken = default);

    /// <summary>The size of the user's files. Files in the bin count until they are erased.</summary>
    Task<long> GetUsedBytesAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the file only if the user's total stays within the limit. Concurrent calls for one user run one at a time,
    /// so together they cannot exceed it.
    /// </summary>
    Task<AddFileOutcome> AddAsync(
        long userId, FileRecord file, long userLimitBytes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether any file uses this content. Waits for an unfinished <see cref="AddAsync"/> for the same user, so the
    /// answer is final even when that call lost its connection.
    /// </summary>
    Task<bool> IsContentInUseAsync(long userId, Guid storageKey, CancellationToken cancellationToken = default);
}

/// <param name="PublicId">Identifies the file to clients.</param>
/// <param name="StorageKey">Identifies the content on disk. Never leaves the server.</param>
/// <param name="TakenAt">When the photo or video was taken, to the second, in the time where it was taken.</param>
/// <param name="Path">Where the content is in the library. Null for content stored before there was one.</param>
/// <param name="GroupId">Shared by files that make up one item, such as the photo and video of a Live Photo.</param>
/// <param name="DeletedAt">When the user moved the file to the bin.</param>
/// <param name="ErasedAt">When its content was given up for good. The row is kept.</param>
public sealed record FileRecord(
    Guid PublicId,
    Guid StorageKey,
    string Name,
    string ContentType,
    long SizeBytes,
    byte[] Sha256,
    DateTimeOffset CreatedAt,
    DateTimeOffset? TakenAt = null,
    string? Path = null,
    Guid? GroupId = null,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? ErasedAt = null);

public enum AddFileOutcome
{
    Added,
    IdAlreadyUsed,
    LimitReached,
}

/// <summary>Where the content of a deleted file is, or was.</summary>
public sealed record DeletedContent(Guid StorageKey, string? Path);
