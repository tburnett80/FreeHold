namespace FreeHold.Core.Engines;

/// <summary>Decides where a user's file belongs in their library on disk.</summary>
public interface ILibraryPathEngine
{
    /// <param name="takenAt">When the photo or video was taken, in the time where it was taken, if known.</param>
    /// <param name="name">The name the client gave the file. It is not trusted.</param>
    LibraryPlace Place(long userId, DateTimeOffset? takenAt, string name);
}

/// <param name="Folder">Relative to the library, with "/" between its parts.</param>
/// <param name="FileName">A name that Linux, Windows and macOS all accept.</param>
public sealed record LibraryPlace(string Folder, string FileName);
