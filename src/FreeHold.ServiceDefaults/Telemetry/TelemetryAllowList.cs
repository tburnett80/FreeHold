using FreeHold.Core.Telemetry;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Every field that may leave the server. What is not named here is dropped. Add one only if its values are numbers,
/// one of a fixed set, a route template or an id: never a name, an email or network address, a token, a path or
/// anything a user stores. The collector's list in the hub (run/collector.yaml) has to name it too.
/// </summary>
public static class TelemetryAllowList
{
    public static readonly IReadOnlySet<string> SpanAttributes = new HashSet<string>(StringComparer.Ordinal)
    {
        "http.request.method", "http.response.status_code", "http.route", "url.scheme", "network.protocol.version",
        "error.type", FreeHoldSignals.DatabaseTag, FreeHoldSignals.OperationTag, FreeHoldSignals.UserIdTag,
    };

    public static readonly string[] MetricTags =
    [
        "http.request.method", "http.response.status_code", "http.route", "url.scheme", "network.protocol.version",
        "error.type", "aspnetcore.routing.match_status", "aspnetcore.routing.is_fallback",
        "aspnetcore.diagnostics.exception.result", "http.connection.state", "cpu.mode", "dotnet.gc.heap.generation",
        FreeHoldSignals.DatabaseTag, FreeHoldSignals.OperationTag, FreeHoldSignals.OutcomeTag,
        FreeHoldSignals.ReasonTag, FreeHoldSignals.JobTag, FreeHoldSignals.ActionTag,
    ];

    /// <summary>The placeholders a log message may send the value of. A test reads the messages in the code.</summary>
    public static readonly IReadOnlySet<string> LogPlaceholders = new HashSet<string>(StringComparer.Ordinal)
    {
        "FileId", "StorageKey", "RecordId", "Id", "Type", "Reason", "Error", "Version",
    };
}
