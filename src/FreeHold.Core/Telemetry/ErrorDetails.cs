using System.Data.Common;
using System.Globalization;
using System.Text;

namespace FreeHold.Core.Telemetry;

/// <summary>
/// Describes an error without its message. A message from a database driver can quote what is stored, and one from the
/// file system can hold a user's file and folder names.
/// </summary>
public static class ErrorDetails
{
    /// <summary>The kinds of error, their codes and where they happened.</summary>
    public static string Describe(Exception exception)
    {
        var text = new StringBuilder();
        Append(text, exception, depth: 0);
        return text.ToString();
    }

    /// <summary>The number or code the database or the system gave the error, or null.</summary>
    public static string? Code(Exception exception) => exception switch
    {
        DbException { SqlState: { Length: > 0 } state } => state,

        // Core has no reference to the drivers. SQLite names its code in a property, SQL Server in the data.
        DbException error => error.GetType().GetProperty("SqliteErrorCode")?.GetValue(error)?.ToString()
            ?? error.Data["HelpLink.EvtID"] as string,
        IOException error => string.Create(CultureInfo.InvariantCulture, $"0x{error.HResult:X8}"),
        _ => null,
    };

    private static void Append(StringBuilder text, Exception exception, int depth)
    {
        text.Append(exception.GetType().FullName);
        if (Code(exception) is { } code)
        {
            text.Append(" (code ").Append(code).Append(')');
        }

        if (exception.StackTrace is { } stack)
        {
            text.AppendLine().Append(stack);
        }

        if (exception.InnerException is { } inner && depth < 5)
        {
            text.AppendLine().Append("Caused by: ");
            Append(text, inner, depth + 1);
        }
    }
}
