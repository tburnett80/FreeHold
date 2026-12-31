namespace FreeHold.Core.Engines;

/// <summary>Decides where a user's file belongs in their library on disk.</summary>
public interface ILibraryPathEngine
{
    /// <summary>Where encrypted content goes: a random name alone, in one of 256 folders.</summary>
    LibraryPlace PlaceEncrypted(long userId, Guid name);

    /// <param name="takenAt">When the photo or video was taken, in the time where it was taken, if known.</param>
    /// <param name="name">The name the client gave the file. It is not trusted.</param>
    /// <param name="folder">A folder of the user's own choice, as <see cref="ReadFolder"/> returned it. Null files
    /// it by when it was taken.</param>
    LibraryPlace Place(long userId, DateTimeOffset? takenAt, string name, string? folder = null);

    /// <summary>
    /// Checks a folder a client chose, relative to the user's own folder. Returns it in the form it is stored in, or
    /// null when it cannot be used: a name in it is refused, or it is too long or too deep. Nothing is rewritten
    /// beyond the Unicode form, so a user never gets another folder than the one they named.
    /// </summary>
    string? ReadFolder(string folder);

    /// <summary>The folder, within its user's own, of a path in the library. Empty for the user's own folder.
    /// </summary>
    string FolderOf(string path);

    /// <summary>The folder of a path as clients are told it: "/" for the user's own folder.</summary>
    string NameOfFolder(string path);

    /// <summary>
    /// The folder of a path when the user chose it, and null when it is the one the server files by date. A chosen
    /// folder that is the date's own cannot be told apart, and comes to the same place.
    /// </summary>
    string? ChosenFolder(string path, DateTimeOffset? takenAt);
}

/// <param name="Folder">Relative to the library, with "/" between its parts.</param>
/// <param name="FileName">A name that Linux, Windows and macOS all accept.</param>
/// <param name="Chosen">The user chose the folder, so it must lead nowhere but where its name says.</param>
public sealed record LibraryPlace(string Folder, string FileName, bool Chosen = false);
