namespace FreeHold.Core.Managers;

/// <summary>Brings the database's tables to what this version of the server needs.</summary>
public interface IDatabaseUpdateManager
{
    /// <summary>Applies the updates the database has not had, before the server uses it.</summary>
    /// <exception cref="InvalidOperationException">
    /// The server must not run on this database: it is from a newer or a much earlier version, or an update failed.
    /// </exception>
    Task UpdateAsync(CancellationToken cancellationToken = default);
}
