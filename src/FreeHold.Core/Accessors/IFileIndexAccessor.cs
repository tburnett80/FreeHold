namespace FreeHold.Core.Accessors;

/// <summary>Knows which files exist and who owns them. Every call is limited to one user.</summary>
public interface IFileIndexAccessor
{
    Task<FileRecord?> FindAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>Lists files in the order they were added, starting after the given file.</summary>
    Task<IReadOnlyList<FileRecord>> ListAsync(
        long userId, Guid? afterPublicId, int limit, CancellationToken cancellationToken = default);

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
public sealed record FileRecord(
    Guid PublicId,
    Guid StorageKey,
    string Name,
    string ContentType,
    long SizeBytes,
    byte[] Sha256,
    DateTimeOffset CreatedAt);

public enum AddFileOutcome
{
    Added,
    IdAlreadyUsed,
    LimitReached,
}
