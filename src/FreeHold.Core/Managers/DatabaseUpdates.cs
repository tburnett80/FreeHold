using FreeHold.Core.Accessors;

namespace FreeHold.Core.Managers;

/// <summary>The updates this version of the server carries, for the database it is set up for.</summary>
public sealed record DatabaseUpdates
{
    /// <param name="all">Numbered from 2 without gaps, in order. Number 1 is the first tables, which need none.</param>
    public DatabaseUpdates(IReadOnlyList<DatabaseUpdate> all)
    {
        if (all.Select((update, index) => update.Number != index + 2).Any(wrong => wrong))
        {
            throw new InvalidOperationException("Database updates must be numbered from 2 without gaps.");
        }

        All = all;
    }

    public IReadOnlyList<DatabaseUpdate> All { get; }

    /// <summary>The number of the tables this version needs.</summary>
    public int Latest => All.Count + 1;
}
