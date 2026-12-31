namespace FreeHold.Core.Managers;

/// <summary>Who is calling, as stated by the identity provider. A subject is only unique within its issuer.</summary>
public sealed record UserIdentity(string Issuer, string Subject);

/// <param name="FileId">Chosen by the client, so a repeated upload is recognised.</param>
/// <param name="Length">The size the client says the whole file has.</param>
/// <param name="Sha256">The checksum the client says the content has.</param>
/// <param name="TakenAt">When the photo or video was taken, to the second, in the time where it was taken.</param>
/// <param name="GroupId">Shared by files that make up one item.</param>
/// <param name="Offset">How much of the file an earlier attempt sent. The content starts from there.</param>
/// <param name="Folder">Where the user wants the file, relative to their own folder, as sent. Null files it by when
/// it was taken.</param>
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
    long Offset = 0,
    string? Folder = null,
    string? ContentTag = null,
    string? Key = null,
    byte[]? Info = null,
    Guid? EditOf = null,
    bool InPieces = false);

/// <summary>Another name or folder for a stored file.</summary>
/// <param name="Name">For an unencrypted file. Null leaves it.</param>
/// <param name="Folder">For an unencrypted file: a folder, or "/" for the top. Null leaves it.</param>
/// <param name="Key">The age recipient the new details are encrypted to.</param>
/// <param name="Info">The whole new details file of an encrypted file.</param>
public sealed record FileDetailsChange(
    UserIdentity User,
    Guid FileId,
    string? Name = null,
    string? Folder = null,
    string? Key = null,
    byte[]? Info = null);

public enum FileDetailsOutcome
{
    Changed,
    FileNotFound,
    InvalidFolder,
    FolderUnavailable,
    EncryptionRequired,
    WrongKey,
    NotEncrypted,

    /// <summary>A name or folder was sent in the clear for an encrypted file.</summary>
    DetailsNotAllowed,
    EncryptionInProgress,
    ServerStorageFull,

    /// <summary>The file changed meanwhile.</summary>
    Busy,
}

public sealed record FileDetailsResult(FileDetailsOutcome Outcome, StoredFile? File = null, string? CurrentKey = null);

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

    /// <summary>The chosen folder has a name that is refused, or is too long or too deep.</summary>
    InvalidFolder,

    /// <summary>A file has the name of the chosen folder, or the folder is a link.</summary>
    FolderUnavailable,

    /// <summary>A public key was stored while an unencrypted file arrived.</summary>
    EncryptionRequired,

    /// <summary>The file was encrypted to a key that is not the user's current one.</summary>
    WrongKey,

    /// <summary>What was sent as encrypted is not an age file for one X25519 recipient.</summary>
    NotEncrypted,

    /// <summary>The file this is an edit of is not one of the user's.</summary>
    UnknownOriginal,

    /// <summary>A piece was stored, and more of the file is still to come.</summary>
    Incomplete,
}

/// <param name="File">Set when the file is stored.</param>
/// <param name="LimitBytes">The limit that was hit, if any.</param>
/// <param name="OffsetBytes">How much of the file the server has, when the offset was wrong.</param>
public sealed record UploadResult(
    UploadOutcome Outcome,
    StoredFile? File = null,
    long? LimitBytes = null,
    long? OffsetBytes = null,
    string? CurrentKey = null);

/// <param name="Name">Null for an encrypted file, as are its type, when it was taken and its folder.</param>
/// <param name="Info">The encrypted details file of an encrypted file.</param>
public sealed record StoredFile(
    Guid Id,
    string? Name,
    string? ContentType,
    long SizeBytes,
    byte[] Sha256,
    DateTimeOffset UploadedAt,
    DateTimeOffset? TakenAt = null,
    Guid? GroupId = null,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? EraseAt = null,
    bool HasThumbnail = false,
    string? Folder = null,
    string? ContentTag = null,
    Guid? EditOf = null,
    string? Key = null,
    byte[]? Info = null);

/// <summary>A file in a list of changes whose content is gone for good. Nothing else is said about it.</summary>
public sealed record ErasedFile(Guid Id)
{
    public bool Erased => true;
}

/// <param name="List">Names the list these versions belong to. Send it back with "next".</param>
/// <param name="Files">In the order they changed. Each is a <see cref="StoredFile"/> or an
/// <see cref="ErasedFile"/>.</param>
/// <param name="Next">Pass as "after" to get what changed since.</param>
/// <param name="More">Whether there are more changes to get now.</param>
/// <param name="LiveCount">How many files are neither deleted nor erased.</param>
public sealed record FileChangePage(string List, IReadOnlyList<object> Files, long Next, bool More, long LiveCount);

/// <param name="Next">Pass as "after" to get the next page. Null on the last page.</param>
public sealed record FilePage(IReadOnlyList<StoredFile> Files, Guid? Next);

/// <param name="Folders">Relative to the user's own folder, with "/" between their parts.</param>
public sealed record FolderList(IReadOnlyList<string> Folders);

public sealed record FileDownload(StoredFile File, Stream Content);

/// <param name="FileId">The file the thumbnail shows.</param>
/// <param name="Length">The size the client says the thumbnail has.</param>
/// <param name="Sha256">The checksum the client says it has.</param>
public sealed record ThumbnailUpload(
    UserIdentity User,
    Guid FileId,
    long Length,
    byte[] Sha256,
    Stream Content,
    string? Key = null,
    string? Code = null);

public sealed record ThumbnailDownload(Stream Content, string? Key, string? Code);

public enum ThumbnailOutcome
{
    Stored,

    /// <summary>The user has no such file, or it has been erased.</summary>
    FileNotFound,
    TooLarge,

    /// <summary>The content received does not match the stated size and checksum.</summary>
    ContentMismatch,
    ServerStorageFull,
    WrongKey,
    NotEncrypted,

    /// <summary>The file is not encrypted yet.</summary>
    EncryptionInProgress,
}

/// <summary>The largest thumbnail that is kept. Thumbnails do not count towards a user's limit.</summary>
public sealed record ThumbnailLimits(long MaxBytes);

/// <summary>How long a file stays in the bin before the server erases it.</summary>
public sealed record BinRetention(TimeSpan Period);

/// <summary>How long an incomplete upload is kept after its last byte.</summary>
public sealed record UploadRetention(TimeSpan Period);

/// <summary>How long a removed user's data is kept before it is erased.</summary>
public sealed record RemovedRetention(TimeSpan Period);

/// <summary>Limits for users who have none of their own.</summary>
public sealed record UploadLimits(long MaxFileBytes, long MaxUserBytes);
