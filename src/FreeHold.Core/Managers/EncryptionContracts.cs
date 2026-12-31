namespace FreeHold.Core.Managers;

/// <param name="State">"off", "converting", "signing", "on", "replacing" or "cancelling".</param>
/// <param name="PreviousKey">The key being replaced, or while cancelling the one being given up.</param>
/// <param name="RecordsRemaining">Contacts, events and their kept versions.</param>
/// <param name="Error">"server_storage_full" when the server cannot carry on.</param>
/// <param name="Failed">Items a conversion could not encrypt.</param>
public sealed record EncryptionStatus(
    string State,
    string? PreviousKey,
    long FilesRemaining,
    long ThumbnailsRemaining,
    long RecordsRemaining,
    string? Error,
    IReadOnlyList<FailedItem> Failed,
    long FoldersRemaining = 0);

/// <param name="Type">"file", "thumbnail", "record", "replaced" or "folder".</param>
/// <param name="Reason">"missing" or "corrupt".</param>
public sealed record FailedItem(string Type, Guid Id, string? Kind, string Reason);

/// <param name="ContentTag">Made by the client from the file's listed checksum and size.</param>
public sealed record FileContentTag(Guid Id, string ContentTag);

public enum EncryptionOutcome
{
    /// <summary>Done at once.</summary>
    Done,

    /// <summary>There is work to do, which the status shows.</summary>
    Started,
    KeyExists,
    TagsMissing,
    ReplacementInProgress,
    NotOn,
    NotReplacing,
    NotSigning,
    WrongKey,

    /// <summary>The app cannot re-lock the stored folders, so replacing the key would lose their names.</summary>
    AppUpdateNeeded,
}

public sealed record EncryptionResult(EncryptionOutcome Outcome, long Missing = 0);

/// <summary>An item a request named that no longer is as the request says.</summary>
public sealed record SkippedItem(string Type, Guid Id);

public sealed record UnsignedThumbnail(Guid FileId, string PayloadSha256);

public sealed record UnsignedRecord(
    string Kind,
    Guid Id,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    bool Deleted,
    string PayloadSha256);

public sealed record UnsignedVersion(
    Guid EntryId,
    string Kind,
    Guid Id,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    string PayloadSha256);

public sealed record UnsignedPage(
    IReadOnlyList<UnsignedThumbnail> Thumbnails,
    IReadOnlyList<UnsignedRecord> Records,
    IReadOnlyList<UnsignedVersion> Replaced,
    string? Next);

public sealed record ThumbnailCode(Guid FileId, string PayloadSha256, string Code);

public sealed record RecordCode(string Kind, Guid Id, string PayloadSha256, string Code, string? DeleteCode = null);

public sealed record VersionCode(Guid EntryId, string PayloadSha256, string Code);

public sealed record CodeSet(
    string Key,
    IReadOnlyList<ThumbnailCode>? Thumbnails = null,
    IReadOnlyList<RecordCode>? Records = null,
    IReadOnlyList<VersionCode>? Replaced = null);

public sealed record FileHeader(Guid Id, string Sha256, byte[] Header, byte[] Info, string? ContentTag);

public sealed record ThumbnailHeader(Guid FileId, byte[] Header, string PayloadSha256, string? Code);

public sealed record RecordHeader(
    string Kind,
    Guid Id,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    bool Deleted,
    byte[] Header,
    string PayloadSha256,
    string? Code,
    string? DeleteCode);

public sealed record VersionHeader(
    Guid EntryId,
    string Kind,
    Guid Id,
    DateTimeOffset EditedAt,
    DateTimeOffset ContentEditedAt,
    byte[] Header,
    string PayloadSha256,
    string? Code);

public sealed record ReplacementPage(
    IReadOnlyList<FileHeader> Files,
    IReadOnlyList<ThumbnailHeader> Thumbnails,
    IReadOnlyList<RecordHeader> Records,
    IReadOnlyList<VersionHeader> Replaced,
    string? Next,
    IReadOnlyList<FolderHeader> Folders);

/// <param name="Info">The whole stored age file of the folder's details.</param>
/// <param name="Sha256">Of "Info".</param>
public sealed record FolderHeader(Guid Id, byte[] Info, string Sha256);

/// <param name="Sha256">Of the details file the new one was made from.</param>
public sealed record NewFolderHeader(Guid Id, string Sha256, byte[] Info);

public sealed record NewFileHeader(Guid Id, string Sha256, byte[] Header, byte[] Info, string ContentTag);

public sealed record NewThumbnailHeader(
    Guid FileId, string PayloadSha256, string HeaderSha256, byte[] Header, string Code);

public sealed record NewRecordHeader(
    string Kind,
    Guid Id,
    string PayloadSha256,
    string HeaderSha256,
    byte[] Header,
    string Code,
    string? DeleteCode = null);

public sealed record NewVersionHeader(
    Guid EntryId, string PayloadSha256, string HeaderSha256, byte[] Header, string Code);

public sealed record HeaderSet(
    string Key,
    IReadOnlyList<NewFileHeader>? Files = null,
    IReadOnlyList<NewThumbnailHeader>? Thumbnails = null,
    IReadOnlyList<NewRecordHeader>? Records = null,
    IReadOnlyList<NewVersionHeader>? Replaced = null,
    IReadOnlyList<NewFolderHeader>? Folders = null);

public sealed record ReplacementProgress(
    long FilesRemaining,
    long ThumbnailsRemaining,
    long RecordsRemaining,
    IReadOnlyList<SkippedItem> Skipped,
    long FoldersRemaining = 0);

public sealed record OtherKeyFile(Guid Id, string Key);

public sealed record OtherKeyRecord(string Kind, Guid Id, string Key);

public sealed record OtherKeyVersion(Guid EntryId, string Kind, Guid Id, string Key);

public sealed record OtherKeyFolder(Guid Id, string Key);

public sealed record OtherKeyItems(
    IReadOnlyList<OtherKeyFile> Files,
    IReadOnlyList<OtherKeyRecord> Records,
    IReadOnlyList<OtherKeyVersion> Replaced,
    IReadOnlyList<OtherKeyFolder> Folders);
