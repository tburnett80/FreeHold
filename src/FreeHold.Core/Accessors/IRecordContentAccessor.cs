namespace FreeHold.Core.Accessors;

/// <summary>
/// The files that hold contacts and calendar entries, apart from the library. A record is small, so it is handled
/// whole.
/// </summary>
public interface IRecordContentAccessor
{
    /// <summary>Writes the content so that it is on the disk when the call ends.</summary>
    /// <exception cref="StorageFullException">There is no room for it.</exception>
    Task SaveAsync(
        long userId, string kind, Guid contentId, bool encrypted, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default);

    /// <summary>Null when there is no such file.</summary>
    Task<byte[]?> ReadAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default);

    /// <summary>The same, to read only part of it. Null when there is no such file.</summary>
    Task<Stream?> OpenAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default);

    Task DeleteAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default);

    /// <summary>Notes, so that it lasts, that content is about to be written for a change not yet saved.</summary>
    /// <exception cref="StorageFullException">There is no room for it.</exception>
    Task NotePendingAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default);

    Task ClearPendingAsync(
        long userId, string kind, Guid contentId, bool encrypted, CancellationToken cancellationToken = default);

    /// <summary>The notes written before a time and never cleared.</summary>
    Task<IReadOnlyList<PendingContent>> ListPendingAsync(
        DateTimeOffset notedBefore, CancellationToken cancellationToken = default);
}

public sealed record PendingContent(long UserId, string Kind, Guid ContentId, bool Encrypted);
