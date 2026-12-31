namespace FreeHold.Core.Managers;

/// <summary>Keeps contacts and calendar entries the same on a user's devices, without reading them.</summary>
public interface ISyncManager
{
    /// <summary>
    /// What changed after a version of a list. The result says to start over when the list is not the user's, or the
    /// version is one it has not reached: the database was rebuilt or restored since.
    /// </summary>
    Task<SyncResult<ChangePage>> ListChangesAsync(
        UserIdentity user,
        string kind,
        string? list,
        long after,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a change. The last to arrive wins, and a version it replaces that the device had not seen is kept.
    /// </summary>
    Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancellationToken = default);

    /// <summary>The earlier versions that were kept, oldest first.</summary>
    Task<SyncResult<ReplacedPage>> ListReplacedAsync(
        UserIdentity user, string kind, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Erases a kept version for good. False when there is none with this id.</summary>
    Task<bool> EraseReplacedAsync(
        UserIdentity user, string kind, Guid entryId, CancellationToken cancellationToken = default);

    /// <summary>Erases a deleted record for good. False when there is no such deleted record.</summary>
    Task<bool> EraseDeletedAsync(
        UserIdentity user, string kind, Guid id, CancellationToken cancellationToken = default);
}

/// <param name="Content">Null deletes the record. It can be restored by sending its content again.</param>
/// <param name="BaseVersion">The version the change started from. Null for a new record.</param>
/// <param name="Key">The age recipient the content, or the delete's code, was made with.</param>
/// <param name="Code">Of the content, or of the delete.</param>
public sealed record RecordWrite(
    UserIdentity User,
    string Kind,
    Guid Id,
    byte[]? Content,
    DateTimeOffset EditedAt,
    long? BaseVersion = null,
    string? Key = null,
    string? Code = null);

/// <summary>A contact or event.</summary>
/// <param name="Version">Rises with every change to any of the user's records.</param>
/// <param name="ContentEditedAt">When the content was edited. A delete leaves it.</param>
/// <param name="Content">As the client sent it. Empty once erased, and null when its file is missing.</param>
/// <param name="ContentMissing">The server has lost the content. It is not an empty record.</param>
public sealed record SyncRecord(
    Guid Id,
    long Version,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    byte[]? Content,
    DateTimeOffset? DeletedAt = null,
    string? Key = null,
    string? Code = null,
    string? DeleteCode = null,
    string? ContentSha256 = null,
    bool ContentMissing = false);

public enum RecordWriteOutcome
{
    Stored,
    NotFound,

    /// <summary>The record does not fit in the user's storage limit.</summary>
    LimitReached,
    ServerStorageFull,

    /// <summary>Not made with the key the account takes, or without one when it needs one.</summary>
    WrongKey,
    NotEncrypted,

    /// <summary>The account is being encrypted.</summary>
    EncryptionInProgress,

    /// <summary>Other changes to the record kept arriving.</summary>
    Busy,
}

public sealed record RecordWriteResult(
    RecordWriteOutcome Outcome, SyncRecord? Record = null, long? LimitBytes = null, string? CurrentKey = null);

/// <summary>Null value while the account is being encrypted, or when the caller has to start over.</summary>
public sealed record SyncResult<T>(T? Value, bool ListReset = false)
    where T : class;

/// <param name="List">Pass back with "next". Another one means the versions start again.</param>
/// <param name="Next">Pass as "after" to get what changed since. Stays the same when nothing has.</param>
/// <param name="More">There is more to get now.</param>
public sealed record ChangePage(string List, IReadOnlyList<SyncRecord> Records, long Next, bool More);

/// <param name="EntryId">Names the kept version.</param>
/// <param name="Id">The record it was.</param>
public sealed record ReplacedRecord(
    Guid EntryId,
    Guid Id,
    DateTimeOffset EditedAt,
    DateTimeOffset ReplacedAt,
    DateTimeOffset EraseAt,
    byte[]? Content,
    string? Key,
    string? Code,
    string? ContentSha256 = null,
    bool ContentMissing = false);

public sealed record ReplacedPage(IReadOnlyList<ReplacedRecord> Records, Guid? Next);

/// <param name="MaxContentBytes">
/// The largest content of one record, which is held whole in memory. It only guards against abuse: what a user
/// stores in all is limited separately.
/// </param>
public sealed record SyncLimits(int MaxContentBytes)
{
    /// <summary>The most content one page holds, which bounds the memory an answer takes.</summary>
    public long MaxPageBytes { get; init; } = 4 * 1024 * 1024;
}
