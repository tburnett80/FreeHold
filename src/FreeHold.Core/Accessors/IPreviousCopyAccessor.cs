namespace FreeHold.Core.Accessors;

/// <summary>
/// What a key replacement changes is small: headers, details files and codes. It is kept here until the replacement
/// ends, so that it can be cancelled.
/// </summary>
public interface IPreviousCopyAccessor
{
    /// <summary>Keeps what an item had, on the disk when the call ends. An item already kept is left as it is.</summary>
    Task SaveAsync(long userId, string item, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Null when nothing is kept of the item.</summary>
    Task<byte[]?> ReadAsync(long userId, string item, CancellationToken cancellationToken = default);

    Task DeleteAsync(long userId, string item, CancellationToken cancellationToken = default);

    Task DeleteAllAsync(long userId, CancellationToken cancellationToken = default);
}
