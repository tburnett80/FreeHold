using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;

namespace FreeHold.Core.Engines;

/// <summary>A user's own limit comes first, then the one set for everyone, then the server's settings.</summary>
public sealed class LimitEngine(IUserAccessor users, UploadLimits settings) : ILimitEngine
{
    public async Task<EffectiveLimits> GetAsync(UserRecord user, CancellationToken cancellationToken = default)
    {
        var everyone = await users.GetServerLimitsAsync(cancellationToken) ?? new ServerLimits();
        return new EffectiveLimits(
            Resolve(user.FileLimitBytes ?? everyone.FileLimitBytes ?? settings.MaxFileBytes),
            Resolve(user.StorageLimitBytes ?? everyone.StorageLimitBytes ?? settings.MaxUserBytes));
    }

    private static long Resolve(long limit) => limit < 0 ? long.MaxValue : limit;
}
