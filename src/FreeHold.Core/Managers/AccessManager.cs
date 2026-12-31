using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;

namespace FreeHold.Core.Managers;

public sealed class AccessManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    ILimitEngine limits,
    AccessSettings settings,
    BinRetention retention) : IAccessManager
{
    private const int MaxNameLength = 255;
    private const int MaxEmailLength = 320;

    public bool IsAdmin(SignInProfile profile) =>
        settings.Subjects.Contains(profile.User.Subject, StringComparer.Ordinal)
        || (profile is { EmailVerified: true, Email: { } email }
            && settings.Emails.Contains(email, StringComparer.OrdinalIgnoreCase));

    public async Task<AccessState> CheckAsync(SignInProfile profile, CancellationToken cancellationToken = default)
    {
        var open = !settings.RequireApproval || IsAdmin(profile);
        var user = await users.FindAsync(profile.User.Issuer, profile.User.Subject, cancellationToken);
        if (user is null)
        {
            // Someone allowed in gets an account when they first store something.
            if (open)
            {
                return AccessState.Allowed;
            }

            user = await users.GetOrCreateAsync(profile.User.Issuer, profile.User.Subject, cancellationToken);
        }

        await UpdateProfileAsync(user, profile, cancellationToken);
        return StateOf(user, profile);
    }

    public async Task<Account> GetAccountAsync(SignInProfile profile, CancellationToken cancellationToken = default)
    {
        var user = await users.GetOrCreateAsync(profile.User.Issuer, profile.User.Subject, cancellationToken);
        await UpdateProfileAsync(user, profile, cancellationToken);
        var limit = await limits.GetAsync(user, cancellationToken);
        var state = StateOf(user, profile);
        return new Account(
            state == AccessState.Allowed ? "approved" : state.ToString().ToLowerInvariant(),
            IsAdmin(profile),
            await index.GetUsedBytesAsync(user.Id, cancellationToken),
            OrNone(limit.MaxUserBytes),
            OrNone(limit.MaxFileBytes),
            user.DeletedRetentionDays ?? (int)retention.Period.TotalDays,
            user.PublicKey);
    }

    public async Task<string?> GetPublicKeyAsync(UserIdentity user, CancellationToken cancellationToken = default) =>
        (await users.FindAsync(user.Issuer, user.Subject, cancellationToken))?.PublicKey;

    public async Task SetDeletedRetentionAsync(
        UserIdentity user, int? days, CancellationToken cancellationToken = default)
    {
        var record = await users.GetOrCreateAsync(user.Issuer, user.Subject, cancellationToken);
        await users.SetDeletedRetentionAsync(record.Id, days, cancellationToken);

        // It changes when each file in the bin is erased, which clients keeping a list have to hear of.
        await index.TouchDeletedAsync(record.Id, cancellationToken);
    }

    private static long? OrNone(long limit) => limit == long.MaxValue ? null : limit;

    private static string? Trim(string? value, int length) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= length ? value : value[..length];

    private AccessState StateOf(UserRecord user, SignInProfile profile) => user.Status switch
    {
        // Admins are named in the settings, so nothing stored can lock one out.
        _ when IsAdmin(profile) => AccessState.Allowed,
        UserStatus.Declined => AccessState.Declined,
        UserStatus.Removed => AccessState.Removed,
        UserStatus.Pending when settings.RequireApproval => AccessState.Pending,
        _ => AccessState.Allowed,
    };

    private async Task UpdateProfileAsync(
        UserRecord user, SignInProfile profile, CancellationToken cancellationToken)
    {
        var name = Trim(profile.Name, MaxNameLength) ?? user.Name;

        // Only a verified address is stored, so that a stored one can be trusted to name an admin. A token that states
        // an unverified one takes the old one away; a token without any address says nothing about it.
        var email = Trim(profile.Email, MaxEmailLength) is not { } stated
            ? user.Email
            : profile.EmailVerified ? stated : null;

        // Only what has changed, as this runs on every request.
        if (name != user.Name || email != user.Email)
        {
            await users.SetProfileAsync(user.Id, name, email, cancellationToken);
        }
    }
}
