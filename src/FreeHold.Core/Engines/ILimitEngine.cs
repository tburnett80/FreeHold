using FreeHold.Core.Accessors;

namespace FreeHold.Core.Engines;

/// <summary>Works out which limits apply to a user.</summary>
public interface ILimitEngine
{
    Task<EffectiveLimits> GetAsync(UserRecord user, CancellationToken cancellationToken = default);
}

/// <summary><see cref="long.MaxValue"/> where there is no limit.</summary>
public sealed record EffectiveLimits(long MaxFileBytes, long MaxUserBytes);
