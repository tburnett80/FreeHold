namespace FreeHold.Core.Accessors;

/// <summary>
/// Stores file content. It is received under a server-generated key, then moved into the library under its name.
/// </summary>
public interface IFileContentAccessor
{
    /// <summary>
    /// Writes content where it cannot be read yet, and stops once it exceeds the expected length.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for the content.</exception>
    Task<StagedContent> StageAsync(
        Guid storageKey, Stream content, long expectedLength, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes staged content permanent in a folder of the library, and returns its path there. A file already using
    /// the name is never replaced: the new one gets a number added to its name.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for the content.</exception>
    Task<string> CommitAsync(
        Guid storageKey, string folder, string fileName, CancellationToken cancellationToken = default);

    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null for content stored before the library.</param>
    Task<Stream> OpenAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);

    /// <summary>Removes content, staged or permanent. Does nothing if there is none.</summary>
    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null when the content was never committed, or
    /// was stored before the library.</param>
    Task DeleteAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Frees the space of permanent content for good. Unlike <see cref="DeleteAsync"/> it remembers having done so:
    /// asking again never removes a file that has since taken the same place in the library.
    /// </summary>
    /// <param name="path">As returned by <see cref="CommitAsync"/>. Null for content stored before the library.</param>
    Task EraseAsync(Guid storageKey, string? path, CancellationToken cancellationToken = default);
}

/// <summary>What was actually written.</summary>
public sealed record StagedContent(long Length, byte[] Sha256);
