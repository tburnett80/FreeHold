namespace FreeHold.Core.Accessors;

/// <summary>Stores file content under server-generated keys.</summary>
public interface IFileContentAccessor
{
    /// <summary>
    /// Writes content where it cannot be read yet, and stops once it exceeds the expected length.
    /// </summary>
    /// <exception cref="StorageFullException">There is no room for the content.</exception>
    Task<StagedContent> StageAsync(
        Guid storageKey, Stream content, long expectedLength, CancellationToken cancellationToken = default);

    /// <summary>Makes staged content permanent.</summary>
    Task CommitAsync(Guid storageKey, CancellationToken cancellationToken = default);

    Task<Stream> OpenAsync(Guid storageKey, CancellationToken cancellationToken = default);

    /// <summary>Removes content, staged or permanent. Does nothing if there is none.</summary>
    Task DeleteAsync(Guid storageKey, CancellationToken cancellationToken = default);
}

/// <summary>What was actually written.</summary>
public sealed record StagedContent(long Length, byte[] Sha256);
