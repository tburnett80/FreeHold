namespace FreeHold.Core.Accessors;

/// <summary>
/// Stores the small preview a client makes of a file, apart from the file itself. The bytes are kept and given back as
/// they are: they are never read for what they show.
/// </summary>
public interface IThumbnailAccessor
{
    /// <summary>
    /// Stores a thumbnail, replacing any there is. False, with the earlier one kept, when what arrived does not have
    /// the stated length and checksum.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for it.</exception>
    Task<bool> SaveAsync(
        Guid storageKey, Stream content, long length, byte[] sha256, CancellationToken cancellationToken = default);

    /// <summary>Returns null when there is none.</summary>
    Task<Stream?> OpenAsync(Guid storageKey, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(Guid storageKey, CancellationToken cancellationToken = default);

    /// <summary>Removes a thumbnail. Does nothing if there is none.</summary>
    Task DeleteAsync(Guid storageKey, CancellationToken cancellationToken = default);
}
