using FreeHold.Core.Accessors;

namespace FreeHold.Core.Managers;

/// <param name="Path">For an unencrypted account.</param>
/// <param name="Key">The age recipient the details are encrypted to.</param>
/// <param name="Info">The encrypted details of an encrypted account's folder.</param>
public sealed record FolderChange(
    UserIdentity User, Guid Id, string? Path = null, string? Key = null, byte[]? Info = null);

public enum FolderOutcome
{
    Stored,
    InvalidFolder,
    EncryptionRequired,
    WrongKey,
    NotEncrypted,
    DetailsNotAllowed,
    EncryptionInProgress,
    TooMany,
    ServerStorageFull,
}

public sealed record FolderResult(FolderOutcome Outcome, string? CurrentKey = null);

public sealed record StoredFolders(IReadOnlyList<FolderEntry> Folders);
