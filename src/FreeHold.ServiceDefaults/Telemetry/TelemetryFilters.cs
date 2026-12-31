using System.Diagnostics;
using FreeHold.Core.Telemetry;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Microsoft.Extensions.Hosting;

/// <summary>Removes from a span whatever is not on the allow-list, before it is sent.</summary>
internal sealed class SpanFilter : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        foreach (var (key, _) in data.TagObjects.ToArray())
        {
            if (!TelemetryAllowList.SpanAttributes.Contains(key))
            {
                data.SetTag(key, null);
            }
        }

        // Both are free text, and the first one a client sends.
        data.TraceStateString = null;
        if (data.StatusDescription is not null)
        {
            data.SetStatus(data.Status);
        }
    }
}

/// <summary>
/// Sends a log message as it is written in the code, with only the values on the allow-list, and with the id of the
/// user whose request or work it came from.
/// </summary>
internal sealed class LogFilter : BaseProcessor<LogRecord>
{
    private const string Template = "{OriginalFormat}";

    public override void OnEnd(LogRecord data)
    {
        var values = data.Attributes ?? [];
        var kept = values.Where(value => TelemetryAllowList.LogPlaceholders.Contains(value.Key)).ToList();
        var user = UserId(Activity.Current);
        if (user is not null)
        {
            kept.Add(new(FreeHoldSignals.UserIdTag, user));
        }

        data.Body = values.FirstOrDefault(value => value.Key == Template).Value as string ?? data.CategoryName;
        data.FormattedMessage = null;
        data.Exception = null;
        data.TraceState = null;
        data.Attributes = kept;
    }

    private static string? UserId(Activity? activity)
    {
        for (; activity is not null; activity = activity.Parent)
        {
            if (activity.GetTagItem(FreeHoldSignals.UserIdTag) is { } id)
            {
                return id.ToString();
            }
        }

        return null;
    }
}
