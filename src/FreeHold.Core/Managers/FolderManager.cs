using FreeHold.Core.Accessors;
using FreeHold.Core.Engines;

namespace FreeHold.Core.Managers;

public sealed class FolderManager(
    IUserAccessor users, IFolderAccessor folders, ILibraryPathEngine paths, IAgeEngine age) : IFolderManager
{
    private const int MaxFolders = 10_000;

    public async Task<StoredFolders> ListAsync(UserIdentity user, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        return new StoredFolders(account is null ? [] : await folders.ListAsync(account.Id, cancellationToken));
    }

    public async Task<FolderResult> SaveAsync(FolderChange change, CancellationToken cancellationToken = default)
    {
        var account = await users.GetOrCreateAsync(change.User.Issuer, change.User.Subject, cancellationToken);
        if (account.Encryption
            is EncryptionState.Converting or EncryptionState.Replacing or EncryptionState.Cancelling)
        {
            return new FolderResult(FolderOutcome.EncryptionInProgress);
        }

        if (change.Key != account.PublicKey)
        {
            return change.Key is null
                ? new FolderResult(FolderOutcome.EncryptionRequired)
                : new FolderResult(FolderOutcome.WrongKey, account.PublicKey);
        }

        string? path = null;
        if (change.Key is null)
        {
            path = change.Path is null ? null : paths.ReadFolder(change.Path);
            if (path is null or LibraryPathEngine.Top)
            {
                return new FolderResult(FolderOutcome.InvalidFolder);
            }
        }
        else
        {
            if (change.Path is not null)
            {
                return new FolderResult(FolderOutcome.DetailsNotAllowed);
            }

            if (change.Info is null || !await IsAgeFileAsync(change.Info, cancellationToken))
            {
                return new FolderResult(FolderOutcome.NotEncrypted);
            }
        }

        var existing = await folders.ListAsync(account.Id, cancellationToken);
        if (existing.Count >= MaxFolders && existing.All(folder => folder.Id != change.Id))
        {
            return new FolderResult(FolderOutcome.TooMany);
        }

        try
        {
            await folders.SaveAsync(
                account.Id,
                new FolderEntry(change.Id, path, change.Key, change.Key is null ? null : change.Info),
                cancellationToken);
        }
        catch (StorageFullException)
        {
            return new FolderResult(FolderOutcome.ServerStorageFull);
        }

        return new FolderResult(FolderOutcome.Stored);
    }

    public async Task<bool> DeleteAsync(UserIdentity user, Guid id, CancellationToken cancellationToken = default)
    {
        var account = await users.FindAsync(user.Issuer, user.Subject, cancellationToken);
        return account is not null && await folders.DeleteAsync(account.Id, id, cancellationToken);
    }

    private async Task<bool> IsAgeFileAsync(byte[] file, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(file, writable: false);
        return await age.ReadHeaderAsync(stream, cancellationToken) is not null;
    }
}
