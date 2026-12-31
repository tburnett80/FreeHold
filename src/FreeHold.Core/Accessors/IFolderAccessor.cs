namespace FreeHold.Core.Accessors;

/// <summary>
/// Keeps the folders users created, which may hold no file. Every call is limited to one user.
/// </summary>
public interface IFolderAccessor
{
    Task<IReadOnlyList<FolderEntry>> ListAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>Adds the folder, or replaces the one with its id.</summary>
    /// <exception cref="StorageFullException">There is no room for it.</exception>
    Task SaveAsync(long userId, FolderEntry folder, CancellationToken cancellationToken = default);

    /// <summary>False when there is none with this id.</summary>
    Task<bool> DeleteAsync(long userId, Guid id, CancellationToken cancellationToken = default);

    Task DeleteAllAsync(long userId, CancellationToken cancellationToken = default);
}

/// <param name="Path">Relative to the user's own folder. Null when the account is encrypted.</param>
/// <param name="Key">The age recipient the details are encrypted to.</param>
/// <param name="Info">An age file of the folder's details. The server cannot read it.</param>
public sealed record FolderEntry(Guid Id, string? Path = null, string? Key = null, byte[]? Info = null);
