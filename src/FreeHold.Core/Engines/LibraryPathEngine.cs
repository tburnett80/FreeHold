using System.Globalization;
using System.Text;

namespace FreeHold.Core.Engines;

/// <summary>
/// Puts files into a folder for the year and month they were taken. The folders can be read by any computer, so names
/// follow the strictest rules of the common file systems.
/// </summary>
public sealed class LibraryPathEngine : ILibraryPathEngine
{
    // Linux allows 255 bytes. The rest is room for the number added to a name that is taken.
    private const int MaxNameBytes = 200;

    // A longer "extension" is more likely part of the name.
    private const int MaxExtensionBytes = 20;

    private const string Refused = "<>:\"/\\|?*";

    private static readonly HashSet<string> DeviceNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    public LibraryPlace Place(long userId, DateTimeOffset? takenAt, string name)
    {
        var month = takenAt is { } taken ? taken.ToString("yyyy'/'MM", CultureInfo.InvariantCulture) : "Undated";
        return new LibraryPlace(string.Create(CultureInfo.InvariantCulture, $"{userId}/{month}"), SafeName(name));
    }

    private static string SafeName(string name)
    {
        var safe = new string([.. name.Select(c => char.IsControl(c) || Refused.Contains(c) ? '_' : c)]);

        // A leading dot hides a file, and Windows drops trailing dots and spaces.
        safe = safe.Trim(' ', '.');
        if (safe.Length == 0)
        {
            return "file";
        }

        if (DeviceNames.Contains(safe.Split('.')[0].TrimEnd()))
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
