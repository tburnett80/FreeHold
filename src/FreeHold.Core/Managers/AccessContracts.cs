using FreeHold.Core.Accessors;

namespace FreeHold.Core.Managers;

/// <summary>What the sign-in provider says about a caller, to let an admin tell people apart.</summary>
/// <param name="EmailVerified">The provider says the address is the caller's own.</param>
public sealed record SignInProfile(UserIdentity User, string? Name = null, string? Email = null, bool EmailVerified = false);

/// <param name="Subjects">Subjects, at the server's sign-in provider, of the people who run the server.</param>
/// <param name="Emails">Verified email addresses of the people who run the server.</param>
/// <param name="RequireApproval">False lets anyone who can sign in use the server.</param>
public sealed record AccessSettings(
    IReadOnlyList<string> Subjects, IReadOnlyList<string> Emails, bool RequireApproval)
{
    /// <summary>Whether a stored user is an admin. Only a verified address is ever stored.</summary>
    public bool Names(UserRecord user) =>
        Subjects.Contains(user.Subject, StringComparer.Ordinal)
        || (user.Email is { } email && Emails.Contains(email, StringComparer.OrdinalIgnoreCase));
}

public enum AccessState
{
    Allowed,
    Pending,
    Declined,
    Removed,
}

/// <summary>A user's own account.</summary>
/// <param name="Status">"approved", "pending", "declined" or "removed".</param>
/// <param name="LimitBytes">The most the user can store. Null for no limit.</param>
/// <param name="MaxFileBytes">The largest file the user can upload. Null for no limit.</param>
/// <param name="PublicKey">The age recipient the user's files are encrypted to. Null when they are not.</param>
public sealed record Account(
    string Status,
    bool IsAdmin,
    long UsedBytes,
    long? LimitBytes,
    long? MaxFileBytes,
    int DeletedRetentionDays,
    string? PublicKey,
    EncryptionStatus? Encryption = null);
