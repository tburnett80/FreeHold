using System.Globalization;
using System.Text;

namespace FreeHold.Core.Engines;

/// <summary>
/// Puts files into the folder the user chose, or else one for the year and month they were taken. The folders can be
/// read by any computer, so names follow the strictest rules of the common file systems.
/// </summary>
public sealed class LibraryPathEngine : ILibraryPathEngine
{
    /// <summary>How a client names the top of the library, the user's own folder.</summary>
    public const string Top = "/";

    // Linux allows 255 bytes. The rest is room for the number added to a name that is taken.
    private const int MaxNameBytes = 200;

    // A longer "extension" is more likely part of the name.
    private const int MaxExtensionBytes = 20;

    // The path column holds 1024 characters: this leaves room for the user's id and the file's name.
    private const int MaxFolderLength = 500;
    private const int MaxFolderDepth = 10;

    private const string Undated = "Undated";

    private const string Refused = "<>:\"/\\|?*";

    private static readonly HashSet<string> DeviceNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    public LibraryPlace PlaceEncrypted(long userId, Guid name)
    {
        var text = name.ToString("N", CultureInfo.InvariantCulture);
        return new LibraryPlace(
            string.Create(CultureInfo.InvariantCulture, $"{userId}/{text[..2]}"), $"{text}.age", false);
    }

    public LibraryPlace Place(long userId, DateTimeOffset? takenAt, string name, string? folder = null)
    {
        var chosen = folder is not null;
        folder ??= DateFolder(takenAt);

        var safe = SafeName(name);

        // In a year's folder, the names of the months are left for their folders, and at the top those of the years.
        if ((IsYear(folder) && IsMonth(safe))
            || (folder == Top && (IsYear(safe) || string.Equals(safe, Undated, StringComparison.OrdinalIgnoreCase))))
        {
            safe = "_" + safe;
        }

        var path = folder == Top
            ? userId.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{userId}/{folder}");
        return new LibraryPlace(path, safe, chosen);
    }

    public string? ReadFolder(string folder)
    {
        if (folder == Top)
        {
            return Top;
        }

        // Half a surrogate pair is no text, and cannot be normalized.
        if (folder.Length > 2 * MaxFolderLength || HasLoneSurrogate(folder))
        {
            return null;
        }

        var composed = folder.Normalize(NormalizationForm.FormC);
        var parts = composed.Split('/');
        return composed.Length <= MaxFolderLength && parts.Length <= MaxFolderDepth && parts.All(IsFolderName)
            ? composed
            : null;
    }

    public string FolderOf(string path)
    {
        var first = path.IndexOf('/', StringComparison.Ordinal);
        var last = path.LastIndexOf('/');
        return last > first ? path[(first + 1)..last] : "";
    }

    public string NameOfFolder(string path) => FolderOf(path) is { Length: > 0 } folder ? folder : Top;

    public string? ChosenFolder(string path, DateTimeOffset? takenAt)
    {
        // Content stored before the library is in no user's folder.
        var first = path.IndexOf('/', StringComparison.Ordinal);
        if (first < 0 || !long.TryParse(path.AsSpan(0, first), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        // "undated" in another case is the same folder.
        var folder = NameOfFolder(path);
        return string.Equals(folder, DateFolder(takenAt), StringComparison.OrdinalIgnoreCase) ? null : folder;
    }

    private static string DateFolder(DateTimeOffset? takenAt) =>
        takenAt is { } taken ? taken.ToString("yyyy'/'MM", CultureInfo.InvariantCulture) : Undated;

    private static bool IsFolderName(string name) =>
        name.Length > 0
        && name == name.Trim(' ', '.')
        && !name.Any(IsRefused)
        && !IsDeviceName(name)
        && Encoding.UTF8.GetByteCount(name) <= MaxNameBytes;

    private static bool IsRefused(char c) => char.IsControl(c) || Refused.Contains(c);

    private static bool IsDeviceName(string name) => DeviceNames.Contains(name.Split('.')[0].TrimEnd());

    private static bool IsYear(string folder) => folder.Length == 4 && folder.All(char.IsAsciiDigit);

    private static bool IsMonth(string name) =>
        name.Length == 2 && name.All(char.IsAsciiDigit)
        && int.Parse(name, CultureInfo.InvariantCulture) is >= 1 and <= 12;

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static string SafeName(string name)
    {
        var safe = new string([.. name.Select(c => IsRefused(c) ? '_' : c)]);

        // A leading dot hides a file, and Windows drops trailing dots and spaces.
        safe = safe.Trim(' ', '.');
        if (safe.Length == 0)
        {
            return "file";
        }

        if (IsDeviceName(safe))
        {
            safe = "_" + safe;
        }

        return Shorten(safe);
    }

    private static string Shorten(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) <= MaxNameBytes)
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(extension) > MaxExtensionBytes)
        {
            extension = "";
        }

        var room = MaxNameBytes - Encoding.UTF8.GetByteCount(extension);
        var start = new StringBuilder();
        foreach (var rune in name[..^extension.Length].EnumerateRunes())
        {
            room -= rune.Utf8SequenceLength;
            if (room < 0)
            {
                break;
            }

            start.Append(rune.ToString());
        }

        return start.ToString().TrimEnd(' ', '.') + extension;
    }
}
