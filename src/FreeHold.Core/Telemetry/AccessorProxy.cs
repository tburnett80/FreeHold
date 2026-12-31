using System.Diagnostics;
using System.Reflection;
using FreeHold.Core.Accessors;

namespace FreeHold.Core.Telemetry;

/// <summary>
/// Stands in front of an accessor while telemetry is on, and notes what its calls do. Arguments and results are never
/// looked at, except for the id of the account a caller signs in as.
/// </summary>
public class AccessorProxy : DispatchProxy
{
    private static readonly MethodInfo WrapResultMethod =
        typeof(AccessorProxy).GetMethod(nameof(WrapResultAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private object _target = null!;
    private string _area = "";
    private string? _database;

    /// <summary>Times every call, and notes the error code of one that fails.</summary>
    public static T ForDatabase<T>(T target, string system, string area)
        where T : class => Create<T>(target, area, system);

    /// <summary>Notes calls that fail because of the disk.</summary>
    public static T ForDisk<T>(T target, string area)
        where T : class => Create<T>(target, area, null);

    private static T Create<T>(T target, string area, string? database)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, AccessorProxy>();
        var settings = (AccessorProxy)(object)proxy;
        settings._target = target;
        settings._area = area;
        settings._database = database;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var call = Start(targetMethod.Name);
        object? result;
        try
        {
            result = targetMethod.Invoke(_target, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
        catch (Exception exception)
        {
            End(call, exception);
            throw;
        }

        // The span of a call that is still running must not become the parent of what the caller does next.
        Activity.Current = call.Parent;

        var type = targetMethod.ReturnType;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return WrapResultMethod.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(this, [result, call]);
        }

        if (result is Task task)
        {
            return WrapAsync(task, call);
        }

        End(call, null);
        return result;
    }

    private Call Start(string method)
    {
        var operation = $"{_area}.{(method.EndsWith("Async", StringComparison.Ordinal) ? method[..^5] : method)}";
        var parent = Activity.Current;

        // Only as part of a request or a task: a background check on its own is not worth a trace.
        var activity = _database is null || parent is null
            ? null
            : FreeHoldSignals.Source.StartActivity(operation, ActivityKind.Client);
        activity?.SetTag(FreeHoldSignals.DatabaseTag, _database);
        activity?.SetTag(FreeHoldSignals.OperationTag, operation);
        return new Call(operation, Stopwatch.GetTimestamp(), activity, parent);
    }

    private async Task WrapAsync(Task task, Call call)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            End(call, exception);
            throw;
        }

        End(call, null);
    }

    private async Task<T> WrapResultAsync<T>(Task<T> task, Call call)
    {
        T result;
        try
        {
            result = await task;
        }
        catch (Exception exception)
        {
            End(call, exception);
            throw;
        }

        // Looked up by issuer and subject, so it is the account of the one asking. From here on, the request's trace
        // and log messages can be followed to it.
        if (result is UserRecord user && call.Operation is "users.Find" or "users.GetOrCreate")
        {
            call.Parent?.SetTag(FreeHoldSignals.UserIdTag, user.PublicId);
        }

        End(call, null);
        return result;
    }

    private void End(Call call, Exception? exception)
    {
        if (_database is not null)
        {
            var error = exception switch
            {
                null or OperationCanceledException => null,
                DataStoreException { InnerException: { } inner } => ErrorDetails.Code(inner) ?? inner.GetType().Name,
                _ => exception.GetType().Name,
            };
            FreeHoldSignals.DatabaseCall(_database, call.Operation, Stopwatch.GetElapsedTime(call.Start), error);
            if (call.Activity is { } activity)
            {
                if (error is not null)
                {
                    activity.SetTag(FreeHoldSignals.ErrorTag, error);
                    activity.SetStatus(ActivityStatusCode.Error);
                }

                activity.Stop();
                Activity.Current = call.Parent;
            }
        }
        else if (exception is StorageFullException)
        {
            FreeHoldSignals.DiskFailed(call.Operation, "storage_full");
        }
        else if (exception is IOException or UnauthorizedAccessException)
        {
            FreeHoldSignals.DiskFailed(call.Operation, exception.GetType().Name);
        }
    }

    private sealed record Call(string Operation, long Start, Activity? Activity, Activity? Parent);
}
