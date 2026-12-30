namespace FreeHold.Core.Managers;

/// <summary>Who is calling, as stated by the identity provider. A subject is only unique within its issuer.</summary>
public sealed record UserIdentity(string Issuer, string Subject);

/// <param name="FileId">Chosen by the client, so a repeated upload is recognised.</param>
/// <param name="Length">The size the client says the whole file has.</param>
/// <param name="Sha256">The checksum the client says the content has.</param>
/// <param name="TakenAt">When the photo or video was taken, to the second, in the time where it was taken.</param>
/// <param name="GroupId">Shared by files that make up one item.</param>
/// <param name="Offset">How much of the file an earlier attempt sent. The content starts from there.</param>
public sealed record UploadRequest(
    UserIdentity User,
    Guid FileId,
    string Name,
    string ContentType,
    long Length,
    byte[] Sha256,
    Stream Content,
    DateTimeOffset? TakenAt = null,
    Guid? GroupId = null,
    long Offset = 0);

public enum UploadOutcome
{
    Created,

    /// <summary>The same content was already stored under this id.</summary>
    AlreadyStored,

    /// <summary>Different content is already stored under this id.</summary>
    Conflict,

    /// <summary>The content received does not match the stated size and checksum.</summary>
    ContentMismatch,
    FileTooLarge,
    UserLimitReached,
    ServerStorageFull,

    /// <summary>Another request is receiving the upload, and it has not stopped at the offset.</summary>
    UploadInProgress,

    /// <summary>The offset is not how much of the file the server has.</summary>
    OffsetMismatch,

    /// <summary>The content stopped arriving, or a newer request continued it. What arrived is kept.</summary>
    Stalled,
}

/// <param name="File">Set when the file is stored.</param>
/// <param name="LimitBytes">The limit that was hit, if any.</param>
/// <param name="OffsetBytes">How much of the file the server has, when the offset was wrong.</param>
public sealed record UploadResult(
    UploadOutcome Outcome, StoredFile? File = null, long? LimitBytes = null, long? OffsetBytes = null);

public sealed record StoredFile(
    Guid Id,
    string Name,
    string ContentType,
    long SizeBytes,
    byte[] Sha256,
    DateTimeOffset UploadedAt,
    DateTimeOffset? TakenAt = null,
    Guid? GroupId = null,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? EraseAt = null);

/// <param name="Next">Pass as "after" to get the next page. Null on the last page.</param>
public sealed record FilePage(IReadOnlyList<StoredFile> Files, Guid? Next);

public sealed record FileDownload(StoredFile File, Stream Content);

/// <summary>How long a file stays in the bin before the server erases it.</summary>
public sealed record BinRetention(TimeSpan Period);

/// <summary>How long an incomplete upload is kept after its last byte.</summary>
public sealed record UploadRetention(TimeSpan Period);

/// <summary>Limits for users who have none of their own.</summary>
public sealed record UploadLimits(long MaxFileBytes, long MaxUserBytes);
