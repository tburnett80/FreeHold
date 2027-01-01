namespace FreeHold.Core.Accessors;

/// <summary>Knows which number the database's tables have, and brings them to a later one.</summary>
public interface IDatabaseUpdateAccessor
{
    /// <summary>The number recorded in the database, or null where none is.</summary>
    Task<int?> FindVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// False when the tables lack something that those of number 1 have, as in a database made by an earlier version.
    /// </summary>
    Task<bool> HasFirstTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies an update and records its number, all or nothing. One that is already recorded is left alone, and of
    /// two callers only one applies it.
    /// </summary>
    /// <param name="keepCopy">Copy the database first, where it is a file of the server's own.</param>
    /// <exception cref="DatabaseAccessDeniedException">The account may not change the tables.</exception>
    Task ApplyAsync(DatabaseUpdate update, bool keepCopy, CancellationToken cancellationToken = default);
}
