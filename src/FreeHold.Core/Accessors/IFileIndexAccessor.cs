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

    /// <summary>
    /// The user's files changed after a version, in version order, deleted and erased ones too, with what a client
    /// needs to tell whether it can rely on them. All of it is read at one moment.
    /// </summary>
    Task<FileChanges> ListChangesAsync(
        long userId, long after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the files in the user's bin new versions, for when what is said about them changes without their rows.
    /// </summary>
    Task TouchDeletedAsync(long userId, CancellationToken cancellationToken = default);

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
    /// Does the same as <see cref="MarkErasedAsync"/> for the user's files deleted at or before a time.
    /// </summary>
    Task MarkExpiredErasedAsync(
        long userId,
        DateTimeOffset deletedBefore,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Marks every file of a removed user as deleted and to be erased, in the bin or not.</summary>
    Task MarkAllErasedAsync(long userId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    /// <summary>How many files each user stores, and their size. Users with none are left out.</summary>
    Task<IReadOnlyList<UserUsage>> GetUsageAsync(CancellationToken cancellationToken = default);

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

    /// <summary>Every file of the user, deleted and erased ones too, in the order they were added.</summary>
    Task<IReadOnlyList<FileRecord>> ListAllAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Points a file at another copy of its content: its details, path, checksum, tag and key become those given, and
    /// the path it had is noted as replaced. False when the file is erased, its path is no longer the expected one, or
    /// an earlier replaced copy is still noted.
    /// </summary>
    Task<bool> SwitchContentAsync(
        long userId, FileRecord file, string expectedPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives a file another thumbnail, noting the one it had as replaced. False when the file is erased, its
    /// thumbnail is no longer the expected one, or an earlier replaced one is still noted.
    /// </summary>
    Task<bool> SetThumbnailAsync(
        long userId,
        Guid publicId,
        ThumbnailDetails thumbnail,
        Guid? expectedId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes a file's thumbnail off its row and notes it, to be deleted. False when the file no longer has that one,
    /// or an older copy is still noted.
    /// </summary>
    Task<bool> ClearThumbnailAsync(
        long userId, Guid publicId, Guid expectedId, CancellationToken cancellationToken = default);

    /// <summary>Stores a thumbnail's code, when the thumbnail still has this payload.</summary>
    Task<bool> SetThumbnailCodeAsync(
        long userId, Guid publicId, byte[] payloadSha256, string code, CancellationToken cancellationToken = default);

    /// <summary>Stores a content tag, and the key it was made with, for a file that is not encrypted.</summary>
    Task SetContentTagAsync(
        long userId,
        Guid publicId,
        string contentTag,
        string publicKey,
        CancellationToken cancellationToken = default);

    /// <summary>Forgets the replaced copies of a file, once they are deleted.</summary>
    Task ClearReplacedAsync(long userId, Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>Removes the name, checksum and other details from the rows of the user's erased files.</summary>
    Task ScrubErasedAsync(long userId, CancellationToken cancellationToken = default);
}

/// <param name="Id">Names the thumbnail on disk.</param>
/// <param name="Key">The age recipient it is encrypted to. Null when it is not.</param>
/// <param name="Code">Made by the client. The server only gives it back.</param>
/// <param name="PayloadSha256">Of the thumbnail without its age header. Null when it is not encrypted.</param>
public sealed record ThumbnailDetails(Guid Id, string? Key = null, string? Code = null, byte[]? PayloadSha256 = null);

/// <param name="PublicId">Identifies the file to clients.</param>
/// <param name="StorageKey">Identifies the content on disk. Never leaves the server.</param>
/// <param name="Name">Empty for an encrypted file, whose name is in its details file.</param>
/// <param name="TakenAt">When the photo or video was taken, to the second, in the time where it was taken.</param>
/// <param name="Path">Where the content is in the library.</param>
/// <param name="GroupId">Shared by files that make up one item, such as the photo and video of a Live Photo.</param>
/// <param name="DeletedAt">When the user moved the file to the bin.</param>
/// <param name="ErasedAt">When its content was given up for good. The row is kept.</param>
/// <param name="ContentTagKey">The age recipient the content tag was made with.</param>
/// <param name="EncryptionKey">The age recipient of the stored content. Null when it is not encrypted.</param>
/// <param name="EditOf">The file this is the edited version of.</param>
/// <param name="ReplacedPath">An old copy that is still to be deleted.</param>
/// <param name="Version">Rises with every change to the file's row, among all of the user's files.</param>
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
    DateTimeOffset? ErasedAt = null,
    string? ContentTag = null,
    string? ContentTagKey = null,
    string? EncryptionKey = null,
    Guid? EditOf = null,
    ThumbnailDetails? Thumbnail = null,
    string? ReplacedPath = null,
    Guid? ReplacedThumbnailId = null,
    long Version = 0);

/// <param name="ListId">Changes when the database is rebuilt, so versions from before mean nothing.</param>
/// <param name="LastVersion">The highest version of the user's files. 0 when there are none.</param>
/// <param name="LiveCount">How many of the user's files are neither deleted nor erased.</param>
public sealed record FileChanges(string ListId, long LastVersion, long LiveCount, IReadOnlyList<FileRecord> Files);

public sealed record UserUsage(long UserId, long Files, long Bytes);

public enum AddFileOutcome
{
    Added,
    IdAlreadyUsed,
    LimitReached,

    /// <summary>The user has a public key, and the file was not sent as encrypted.</summary>
    EncryptionRequired,

    /// <summary>The file was encrypted to a key that is not the user's current one.</summary>
    WrongKey,
}

/// <summary>Where the content of a deleted file is, or was.</summary>
public sealed record DeletedContent(Guid StorageKey, string? Path, Guid? ThumbnailId = null);
