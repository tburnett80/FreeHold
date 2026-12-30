using FreeHold.Core.Accessors;

namespace FreeHold.Core.Managers;

/// <summary>Who may use the server, and what users set about their own accounts.</summary>
public interface IAccessManager
{
    bool IsAdmin(SignInProfile profile);

    /// <summary>Whether the caller may use the server. A caller not seen before becomes a request for access.</summary>
    Task<AccessState> CheckAsync(SignInProfile profile, CancellationToken cancellationToken = default);

    Task<Account> GetAccountAsync(SignInProfile profile, CancellationToken cancellationToken = default);

    Task<string?> GetPublicKeyAsync(UserIdentity user, CancellationToken cancellationToken = default);

    /// <param name="days">Null goes back to the server's setting.</param>
    Task SetDeletedRetentionAsync(UserIdentity user, int? days, CancellationToken cancellationToken = default);
}
