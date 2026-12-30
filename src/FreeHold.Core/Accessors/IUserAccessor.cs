namespace FreeHold.Core.Accessors;

/// <summary>The people who have signed in, what each may do, and the limits set for them.</summary>
public interface IUserAccessor
{
    Task<UserRecord?> FindAsync(string issuer, string subject, CancellationToken cancellationToken = default);

    /// <summary>A new user is waiting for approval.</summary>
    Task<UserRecord> GetOrCreateAsync(string issuer, string subject, CancellationToken cancellationToken = default);

    Task<UserRecord?> FindByPublicIdAsync(Guid publicId, CancellationToken cancellationToken = default);

    /// <summary>Every user, oldest first.</summary>
    Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken cancellationToken = default);

    Task SetProfileAsync(long userId, string? name, string? email, CancellationToken cancellationToken = default);

    Task SetStatusAsync(
        long userId, UserStatus status, DateTimeOffset changedAt, CancellationToken cancellationToken = default);

    /// <summary>Null leaves the server's limit in place; -1 means no limit.</summary>
    Task SetLimitsAsync(
        long userId, long? storageLimitBytes, long? fileLimitBytes, CancellationToken cancellationToken = default);

    Task SetDeletedRetentionAsync(long userId, int? days, CancellationToken cancellationToken = default);

    /// <summary>
    /// Turns encryption on by storing the public key: at once for an account with nothing stored, and otherwise as a
    /// conversion that is still to be done, which needs a content tag made with this key for every file. Holds off
    /// files being added meanwhile.
    /// </summary>
    Task<TurnOnResult> TurnOnEncryptionAsync(
        long userId, string publicKey, CancellationToken cancellationToken = default);

    /// <summary>Moves the account's encryption on. False when it is no longer in the expected state.</summary>
    Task<bool> SetEncryptionAsync(
        long userId,
        EncryptionState expected,
        EncryptionState state,
        string? publicKey,
        string? previousKey,
        CancellationToken cancellationToken = default);

    Task<ServerLimits> GetServerLimitsAsync(CancellationToken cancellationToken = default);

    Task SetServerLimitsAsync(ServerLimits limits, CancellationToken cancellationToken = default);
}

public enum UserStatus
{
    Pending,
    Approved,
    Declined,
    Removed,
}

public enum EncryptionState
{
    Off,

    /// <summary>The server is encrypting what was stored before there was a key.</summary>
    Converting,

    /// <summary>The app is to make codes for what the server encrypted.</summary>
    Signing,
    On,

    /// <summary>The app is moving everything to a new key.</summary>
    Replacing,

    /// <summary>The server is putting back what a replacement had changed.</summary>
    Cancelling,
}

public enum TurnOnOutcome
{
    /// <summary>Turned on now, or with the same key before.</summary>
    Stored,
    Converting,
    KeyExists,
    TagsMissing,
}

public sealed record TurnOnResult(TurnOnOutcome Outcome, long Missing = 0);

/// <param name="StorageLimitBytes">Null when the server's default applies, -1 for no limit.</param>
/// <param name="FileLimitBytes">As <paramref name="StorageLimitBytes"/>, for one file.</param>
/// <param name="Subject">As the sign-in provider states it.</param>
/// <param name="PublicId">Names the user in the admin interface.</param>
/// <param name="DeletedRetentionDays">How long the user keeps deleted items. Null for the server's setting.</param>
/// <param name="PublicKey">The age recipient the user's files are encrypted to. Null when they are not.</param>
/// <param name="PreviousKey">The key being replaced. Null unless a replacement is under way.</param>
public sealed record UserRecord(
    long Id,
    long? StorageLimitBytes,
    Guid PublicId = default,
    UserStatus Status = UserStatus.Approved,
    string? Name = null,
    string? Email = null,
    DateTimeOffset CreatedAt = default,
    DateTimeOffset? StatusChangedAt = null,
    long? FileLimitBytes = null,
    int? DeletedRetentionDays = null,
    string? PublicKey = null,
    string Subject = "",
    string? PreviousKey = null,
    EncryptionState Encryption = EncryptionState.Off);

/// <summary>Limits an admin set for everyone. Null leaves the server's setting in place; -1 means no limit.</summary>
public sealed record ServerLimits(long? StorageLimitBytes = null, long? FileLimitBytes = null);
