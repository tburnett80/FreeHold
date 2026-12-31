using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FreeHold.Core.Telemetry;

/// <summary>
/// FreeHold's own traces and metrics. They cost next to nothing while nobody listens, which is so unless telemetry is
/// turned on. Nothing here may carry what a user stores, a name, an email address or a token. A user's id goes on
/// traces and logs, never on a metric, where each user would multiply the series.
/// </summary>
public static class FreeHoldSignals
{
    /// <summary>The name of both the meter and the source of traces.</summary>
    public const string Name = "FreeHold";

    public const string UserIdTag = "freehold.user.id";
    public const string OutcomeTag = "freehold.outcome";
    public const string ReasonTag = "freehold.reason";
    public const string JobTag = "freehold.job";
    public const string ActionTag = "freehold.action";
    public const string ErrorTag = "error.type";
    public const string DatabaseTag = "db.system.name";
    public const string OperationTag = "db.operation.name";

    public static readonly ActivitySource Source = new(Name);

    private static readonly Meter Meter = new(Name);

    private static readonly Counter<long> Uploads = Meter.CreateCounter<long>("freehold.uploads");
    private static readonly Counter<long> UploadBytes = Meter.CreateCounter<long>("freehold.upload.bytes", "By");
    private static readonly Histogram<double> UploadDuration =
        Meter.CreateHistogram<double>("freehold.upload.duration", "s");
    private static readonly Counter<long> SignInFailures = Meter.CreateCounter<long>("freehold.signin.failures");
    private static readonly Counter<long> Refusals = Meter.CreateCounter<long>("freehold.access.refusals");
    private static readonly Counter<long> EncryptionPasses = Meter.CreateCounter<long>("freehold.encryption.passes");
    private static readonly Counter<long> EncryptionDone = Meter.CreateCounter<long>("freehold.encryption.items");
    private static readonly Counter<long> EncryptionFailed =
        Meter.CreateCounter<long>("freehold.encryption.failures");
    private static readonly Histogram<double> DatabaseDuration =
        Meter.CreateHistogram<double>("freehold.db.duration", "s");
    private static readonly Counter<long> DiskFailures = Meter.CreateCounter<long>("freehold.disk.failures");
    private static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>("freehold.job.duration", "s");
    private static readonly Counter<long> JobFailures = Meter.CreateCounter<long>("freehold.job.failures");

    private static readonly ConcurrentDictionary<string, long> LastSuccess = new();
    private static long? _accountsWaiting;
    private static long? _diskFreeBytes;
    private static int? _databaseReachable;

    static FreeHoldSignals()
    {
        Meter.CreateObservableGauge("freehold.encryption.accounts_waiting", () => Known(_accountsWaiting));
        Meter.CreateObservableGauge("freehold.disk.free", () => Known(_diskFreeBytes), "By");
        Meter.CreateObservableGauge("freehold.db.reachable", () => Known(_databaseReachable));
        Meter.CreateObservableGauge(
            "freehold.job.since_success",
            () => LastSuccess.Select(job => new Measurement<double>(
                Stopwatch.GetElapsedTime(job.Value).TotalSeconds,
                new KeyValuePair<string, object?>(JobTag, job.Key))),
            "s");
    }

    /// <summary>One call that carried a file, or a piece of one.</summary>
    public static void Upload(string outcome, long bytes, TimeSpan duration)
    {
        var tag = new KeyValuePair<string, object?>(OutcomeTag, outcome);
        Uploads.Add(1, tag);
        UploadDuration.Record(duration.TotalSeconds, tag);
        if (bytes > 0)
        {
            UploadBytes.Add(bytes, tag);
        }
    }

    public static void SignInFailed(string reason) =>
        SignInFailures.Add(1, new KeyValuePair<string, object?>(ReasonTag, reason));

    public static void AccessRefused(string reason) =>
        Refusals.Add(1, new KeyValuePair<string, object?>(ReasonTag, reason));

    public static void EncryptionPass(int accountsWaiting)
    {
        _accountsWaiting = accountsWaiting;
        EncryptionPasses.Add(1);
    }

    public static void EncryptionItemsDone(int items)
    {
        if (items > 0)
        {
            EncryptionDone.Add(items);
        }
    }

    public static void EncryptionItemFailed(string reason) =>
        EncryptionFailed.Add(1, new KeyValuePair<string, object?>(ReasonTag, reason));

    public static void DatabaseCall(string system, string operation, TimeSpan duration, string? error)
    {
        var tags = new TagList { { DatabaseTag, system }, { OperationTag, operation } };
        if (error is not null)
        {
            tags.Add(ErrorTag, error);
        }

        DatabaseDuration.Record(duration.TotalSeconds, tags);
    }

    public static void DiskFailed(string action, string error) => DiskFailures.Add(
        1,
        new KeyValuePair<string, object?>(ActionTag, action),
        new KeyValuePair<string, object?>(ErrorTag, error));

    public static void DiskFree(long bytes) => _diskFreeBytes = bytes;

    public static void DatabaseReachable(bool reachable) => _databaseReachable = reachable ? 1 : 0;

    /// <summary>Runs one pass of background work and notes how long it took and whether it worked.</summary>
    public static async Task RunJobAsync(string job, Func<Task> work)
    {
        var tag = new KeyValuePair<string, object?>(JobTag, job);
        var start = Stopwatch.GetTimestamp();
        try
        {
            await work();
            LastSuccess[job] = Stopwatch.GetTimestamp();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            JobFailures.Add(1, tag);
            throw;
        }
        finally
        {
            JobDuration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tag);
        }
    }

    private static IEnumerable<Measurement<T>> Known<T>(T? value)
        where T : struct => value is { } known ? [new Measurement<T>(known)] : [];
}
