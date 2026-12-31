namespace FreeHold.Core.Managers;

/// <summary>The folders a user created. A folder with a file in it exists without being stored here.</summary>
public interface IFolderManager
{
    Task<StoredFolders> ListAsync(UserIdentity user, CancellationToken cancellationToken = default);

    /// <summary>Creates a folder, or renames or moves the one with this id.</summary>
    Task<FolderResult> SaveAsync(FolderChange change, CancellationToken cancellationToken = default);

    /// <summary>Removes the stored folder, never a file. False when there is none with this id.</summary>
    Task<bool> DeleteAsync(UserIdentity user, Guid id, CancellationToken cancellationToken = default);
}
