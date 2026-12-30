using FreeHold.Core.Accessors;

namespace FreeHold.Core.Managers;

/// <summary>
/// What an admin does to run the server. It shows how much users store, never their files, file names, contacts or
/// calendars.
/// </summary>
public interface IAdminManager
{
    Task<ServerOverview> GetOverviewAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdminUser>> ListUsersAsync(CancellationToken cancellationToken = default);

    /// <summary>Approving also takes back a decline, or a removal whose data is still there.</summary>
    Task<AdminOutcome> SetStatusAsync(
        Guid userId, UserStatus status, CancellationToken cancellationToken = default);

    Task<AdminOutcome> SetUserLimitsAsync(
        Guid userId, ServerLimits limits, CancellationToken cancellationToken = default);

    Task SetServerLimitsAsync(ServerLimits limits, CancellationToken cancellationToken = default);
}

public enum AdminOutcome
{
    Done,
    UserNotFound,

    /// <summary>Admins are named in the server's settings, and cannot be declined or removed here.</summary>
    IsAdmin,
}

/// <param name="Id">Names the user to the admin interface only.</param>
/// <param name="StorageLimitBytes">The user's own limit: null for everyone's, -1 for none.</param>
/// <param name="FileLimitBytes">As <paramref name="StorageLimitBytes"/>, for one file.</param>
/// <param name="EraseAt">When a removed user's data is erased.</param>
public sealed record AdminUser(
    Guid Id,
    string? Name,
    string? Email,
    string Status,
    bool IsAdmin,
    bool Encrypted,
    long Files,
    long UsedBytes,
    long? StorageLimitBytes,
    long? FileLimitBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EraseAt);

/// <param name="StorageLimitBytes">What applies to users without a limit of their own. Null for none.</param>
/// <param name="SetLimits">What an admin has set for everyone: null where the server's settings apply.</param>
/// <param name="FileLimitBytes">As <paramref name="StorageLimitBytes"/>, for one file.</param>
/// <param name="DiskFull">The free space is down to what uploads must leave, so they are refused.</param>
/// <param name="UsersAtLimit">Users with 95% of their limit or more in use.</param>
public sealed record ServerOverview(
    string Version,
    long DiskTotalBytes,
    long DiskFreeBytes,
    bool DiskFull,
    long Files,
    long UsedBytes,
    int Users,
    int PendingUsers,
    int UsersAtLimit,
    long? StorageLimitBytes,
    long? FileLimitBytes,
    ServerLimits SetLimits,
    int RemovedRetentionDays);

/// <summary>What the server is running.</summary>
public sealed record ServerVersion(string Version);
