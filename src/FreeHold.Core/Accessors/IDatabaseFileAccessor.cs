namespace FreeHold.Core.Accessors;

/// <summary>A database that is a file of the server's own, which the server therefore creates.</summary>
public interface IDatabaseFileAccessor
{
    /// <summary>
    /// Creates the database when its file is missing, and returns whether it did. An existing file is never opened or
    /// changed. Calls run one at a time, so only one of them creates it.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The database's path is not a full one, or files of an earlier database are still there.
    /// </exception>
    Task<bool> CreateIfMissingAsync(CancellationToken cancellationToken = default);
}
