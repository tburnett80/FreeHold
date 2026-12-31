namespace FreeHold.Core.Accessors;

/// <summary>
/// What is known about contacts and calendar entries, whose content is in files. Every call is limited to one user.
/// </summary>
public interface IRecordAccessor
{
    /// <summary>Which list the user's versions belong to, and the highest of them.</summary>
    Task<RecordList> GetListAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Records changed after a version, deleted ones too, in the order they changed.</summary>
    Task<IReadOnlyList<RecordRow>> ListChangesAsync(
        long userId, string kind, long afterVersion, int limit, CancellationToken cancellationToken = default);

    Task<RecordRow?> FindAsync(long userId, string kind, Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecordRow>> ListAllAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or changes a record and gives it the next version. Changes for one user run one at a time, together with
    /// their files, so that the storage limit holds.
    /// </summary>
    /// <param name="expectedVersion">The version the record had when the change was worked out. Null for none.</param>
    /// <param name="keep">What the record was before, to be kept. Null to give up the old content.</param>
    Task<RecordSaveResult> SaveAsync(
        long userId,
        RecordRow record,
        long? expectedVersion,
        RecordVersionRow? keep,
        long userLimitBytes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes how a record is stored, not the record: its version stays. False when its content is no longer the
    /// expected one, or a replaced copy is still noted.
    /// </summary>
    Task<bool> UpdateAsync(
        long userId, RecordRow record, Guid expectedContentId, CancellationToken cancellationToken = default);

    /// <summary>The kept earlier versions, erased ones too, in the order they were kept.</summary>
    Task<IReadOnlyList<RecordVersionRow>> ListVersionsAsync(
        long userId, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="UpdateAsync"/>, for a kept version.</summary>
    Task<bool> UpdateVersionAsync(
        long userId, RecordVersionRow version, Guid expectedContentId, CancellationToken cancellationToken = default);

    /// <summary>Erases a deleted record for good. False when there is no such deleted record.</summary>
    Task<bool> EraseAsync(
        long userId, string kind, Guid id, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    Task<bool> EraseVersionAsync(
        long userId, string kind, Guid entryId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    /// <summary>Gives up records deleted, and versions kept, at or before a time. The rows stay.</summary>
    Task EraseExpiredAsync(
        long userId,
        DateTimeOffset deletedBefore,
        DateTimeOffset erasedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Gives up all a removed user's records.</summary>
    Task EraseAllAsync(long userId, DateTimeOffset erasedAt, CancellationToken cancellationToken = default);

    /// <summary>Forgets a replaced copy, once it is deleted.</summary>
    Task ClearReplacedAsync(long userId, Guid contentId, CancellationToken cancellationToken = default);
}

/// <param name="ListId">Changes when the database is rebuilt or restored, so versions from before mean nothing.</param>
public sealed record RecordList(string ListId, long LastVersion);

/// <param name="Version">Rises with every change to any of the user's records.</param>
/// <param name="EditedAt">When the user made the change, as the client sent it.</param>
/// <param name="ContentEditedAt">When the content was edited. A delete leaves it.</param>
/// <param name="ContentId">Names the content's file.</param>
/// <param name="EncryptionKey">The age recipient of the content. Null when it is not encrypted.</param>
/// <param name="PayloadSha256">Of the content without its age header; of all of it when not encrypted.</param>
/// <param name="ReplacedContentId">An old copy that is still to be deleted.</param>
public sealed record RecordRow(
    string Kind,
    Guid Id,
    long Version,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    Guid ContentId,
    long SizeBytes,
    string? EncryptionKey = null,
    string? Code = null,
    string? DeleteCode = null,
    byte[]? PayloadSha256 = null,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? ErasedAt = null,
    Guid? ReplacedContentId = null);

/// <param name="EntryId">Names the kept version.</param>
/// <param name="EditedAt">When its content was edited.</param>
public sealed record RecordVersionRow(
    Guid EntryId,
    string Kind,
    Guid RecordId,
    DateTimeOffset EditedAt,
    DateTimeOffset ReplacedAt,
    Guid ContentId,
    long SizeBytes,
    string? EncryptionKey = null,
    string? Code = null,
    byte[]? PayloadSha256 = null,
    DateTimeOffset? ErasedAt = null,
    Guid? ReplacedContentId = null);

public enum RecordSaveOutcome
{
    Saved,

    /// <summary>The record changed meanwhile. Work the change out again.</summary>
    Changed,
    LimitReached,

    /// <summary>The content's key is not the one the account now takes.</summary>
    WrongKey,
}

public sealed record RecordSaveResult(RecordSaveOutcome Outcome, long Version = 0);
