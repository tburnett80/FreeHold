using FreeHold.Core.Accessors;

namespace FreeHold.Core.Engines;

/// <summary>
/// Deletes the old copies that rows note as replaced, then forgets them. A change writes its new copy first, so this
/// is the only place an old one goes, also after a crash.
/// </summary>
public interface IReplacedCopyEngine
{
    Task RemoveAsync(long userId, FileRecord file, CancellationToken cancellationToken = default);

    Task RemoveAsync(long userId, string kind, Guid recordId, CancellationToken cancellationToken = default);

    /// <summary>Every replaced copy of the user's files, contacts and events.</summary>
    Task RemoveAllAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes contact and calendar content that was written before a time and never saved, as when the server stopped.
    /// </summary>
    Task RemoveAbandonedAsync(DateTimeOffset notedBefore, CancellationToken cancellationToken = default);
}
