using System.Runtime.InteropServices;

namespace FreeHold.Core.Accessors.Disk;

/// <summary>A second name for the same data, which .NET has no call for.</summary>
internal static class HardLinks
{
    /// <summary>False when the system or the file system has none, and the data has to be copied instead.</summary>
    public static bool TryCreate(string existing, string name) =>
        !OperatingSystem.IsWindows() && Link(existing, name) == 0;

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
