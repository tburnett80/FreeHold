using System.Globalization;
using System.Reflection;
using FreeHold.Core.Accessors;
using FreeHold.Core.Managers;

namespace FreeHold.Api.Setup;

/// <summary>Reads the update scripts built into the server. See Updates/README.md.</summary>
public static class DatabaseUpdateScripts
{
    public static DatabaseUpdates Read(DatabaseProvider provider) =>
        Read(typeof(DatabaseUpdateScripts).Assembly, $"updates/{provider}/");

    /// <summary>The scripts among an assembly's resources whose names start with the folder given.</summary>
    public static DatabaseUpdates Read(Assembly assembly, string folder) => new(
    [
        .. assembly.GetManifestResourceNames()
            .Where(resource => resource.StartsWith(folder, StringComparison.Ordinal))
            .Select(resource => Read(assembly, resource, resource[folder.Length..^".sql".Length]))
            .OrderBy(update => update.Number),
    ]);

    // A name is the number, a hyphen and a few words, such as 002-add-albums.
    private static DatabaseUpdate Read(Assembly assembly, string resource, string name)
    {
        using var script = new StreamReader(assembly.GetManifestResourceStream(resource)!);
        var number = int.Parse(name.Split('-')[0], CultureInfo.InvariantCulture);
        return DatabaseUpdate.Parse(number, name, script.ReadToEnd());
    }
}
