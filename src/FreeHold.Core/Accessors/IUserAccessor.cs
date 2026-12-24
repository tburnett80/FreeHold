namespace FreeHold.Core.Accessors;

public interface IUserAccessor
{
    Task<UserRecord?> FindAsync(string issuer, string subject, CancellationToken cancellationToken = default);

    Task<UserRecord> GetOrCreateAsync(string issuer, string subject, CancellationToken cancellationToken = default);
}

/// <param name="StorageLimitBytes">Null when the server's default applies.</param>
public sealed record UserRecord(long Id, long? StorageLimitBytes);
