namespace FreeHold.Core.Managers;

/// <summary>
/// Turns a user's encryption on, and replaces their key, without ever having a private key. Changing keys rewrites
/// only the small header of each item, which the user's device makes.
/// </summary>
public interface IEncryptionManager
{
    /// <summary>True for an age X25519 recipient. Keeps a private key from ever being stored.</summary>
    bool IsKey(string? key);

    Task<EncryptionStatus> GetStatusAsync(UserIdentity user, CancellationToken cancellationToken = default);

    Task SetContentTagsAsync(
        UserIdentity user,
        string publicKey,
        IReadOnlyList<FileContentTag> tags,
        CancellationToken cancellationToken = default);

    Task<EncryptionResult> TurnOnAsync(
        UserIdentity user, string publicKey, CancellationToken cancellationToken = default);

    /// <summary>What the device has still to make codes for. Null when the account is not waiting for codes.</summary>
    Task<UnsignedPage> ListUnsignedAsync(
        UserIdentity user, string? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Null when the account is not waiting for codes, or takes another key.</summary>
    Task<IReadOnlyList<SkippedItem>?> SetCodesAsync(
        UserIdentity user, CodeSet codes, CancellationToken cancellationToken = default);

    /// <param name="movesFolders">The caller re-locks stored folders while it replaces the key.</param>
    Task<EncryptionResult> StartReplacementAsync(
        UserIdentity user,
        string publicKey,
        bool movesFolders = false,
        CancellationToken cancellationToken = default);

    Task<EncryptionResult> CancelReplacementAsync(
        UserIdentity user, CancellationToken cancellationToken = default);

    /// <summary>Null when no replacement is under way.</summary>
    Task<ReplacementPage?> ListReplacementItemsAsync(
        UserIdentity user, string? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Null when no replacement to this key is under way.</summary>
    Task<ReplacementProgress?> ReplaceHeadersAsync(
        UserIdentity user, HeaderSet headers, CancellationToken cancellationToken = default);

    /// <summary>Items that are not on the account's current key.</summary>
    Task<OtherKeyItems> ListOtherKeyItemsAsync(UserIdentity user, CancellationToken cancellationToken = default);

    /// <summary>
    /// Does the work that waits on the server: encrypting what was stored before there was a key, putting back a
    /// cancelled replacement, and moving accounts with nothing left to do to "on". Safe to call at any time.
    /// </summary>
    Task ProcessPendingAsync(CancellationToken cancellationToken = default);
}
