using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;

namespace FreeHold.Core.Managers;

public sealed class AdminManager(
    IUserAccessor users,
    IFileIndexAccessor index,
    IFileContentAccessor contents,
    ILimitEngine limits,
    AccessSettings settings,
    RemovedRetention removed,
    ServerVersion version,
    TimeProvider timeProvider) : IAdminManager
{
    public async Task<ServerOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var all = await users.ListAsync(cancellationToken);
        var usage = (await index.GetUsageAsync(cancellationToken)).ToDictionary(u => u.UserId);
        var space = await contents.GetSpaceAsync(cancellationToken);
        var everyone = await limits.GetAsync(new UserRecord(0, null), cancellationToken);

        var atLimit = 0;
        foreach (var user in all.Where(u => usage.ContainsKey(u.Id)))
        {
            var limit = await limits.GetAsync(user, cancellationToken);
            if (usage[user.Id].Bytes >= limit.MaxUserBytes * 0.95)
            {
                atLimit++;
            }
        }

        return new ServerOverview(
            version.Version,
            space.TotalBytes,
            space.FreeBytes,
            space.FreeBytes <= space.MinFreeBytes,
            usage.Values.Sum(u => u.Files),
            usage.Values.Sum(u => u.Bytes),
            all.Count,
            all.Count(u => u.Status == UserStatus.Pending && settings.RequireApproval && !IsAdmin(u)),
            atLimit,
            OrNone(everyone.MaxUserBytes),
            OrNone(everyone.MaxFileBytes),
            await users.GetServerLimitsAsync(cancellationToken),
            (int)removed.Period.TotalDays);
    }

    public async Task<IReadOnlyList<AdminUser>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        var usage = (await index.GetUsageAsync(cancellationToken)).ToDictionary(u => u.UserId);
        return [.. (await users.ListAsync(cancellationToken)).Select(user =>
        {
            var used = usage.GetValueOrDefault(user.Id);
            var admin = IsAdmin(user);
            var status = admin || (user.Status == UserStatus.Pending && !settings.RequireApproval)
                ? UserStatus.Approved
                : user.Status;
            return new AdminUser(
                user.PublicId,
                user.Name,
                user.Email,
                status.ToString().ToLowerInvariant(),
                admin,
                user.PublicKey is not null,
                used?.Files ?? 0,
                used?.Bytes ?? 0,
                user.StorageLimitBytes,
                user.FileLimitBytes,
                user.CreatedAt,
                status == UserStatus.Removed ? user.StatusChangedAt + removed.Period : null);
        })];
    }

    public async Task<AdminOutcome> SetStatusAsync(
        Guid userId, UserStatus status, CancellationToken cancellationToken = default)
    {
        if (await users.FindByPublicIdAsync(userId, cancellationToken) is not { } user)
        {
            return AdminOutcome.UserNotFound;
        }

        if (status != UserStatus.Approved && IsAdmin(user))
        {
            return AdminOutcome.IsAdmin;
        }

        // Repeating a removal must not put off when the data is erased.
        if (user.Status != status)
        {
            await users.SetStatusAsync(user.Id, status, timeProvider.GetUtcNow(), cancellationToken);
        }

        return AdminOutcome.Done;
    }

    public async Task<AdminOutcome> SetUserLimitsAsync(
        Guid userId, ServerLimits newLimits, CancellationToken cancellationToken = default)
    {
        if (await users.FindByPublicIdAsync(userId, cancellationToken) is not { } user)
        {
            return AdminOutcome.UserNotFound;
        }

        await users.SetLimitsAsync(
            user.Id, newLimits.StorageLimitBytes, newLimits.FileLimitBytes, cancellationToken);
        return AdminOutcome.Done;
    }

    public Task SetServerLimitsAsync(ServerLimits newLimits, CancellationToken cancellationToken = default) =>
        users.SetServerLimitsAsync(newLimits, cancellationToken);

    private static long? OrNone(long limit) => limit == long.MaxValue ? null : limit;

    private bool IsAdmin(UserRecord user) => settings.Names(user);
}
