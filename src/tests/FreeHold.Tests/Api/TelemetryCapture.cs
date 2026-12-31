using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace FreeHold.Tests.Api;

/// <summary>Keeps what a server would have sent, and what it would have written to the console.</summary>
internal sealed class TelemetryCapture : ILoggerProvider
{
    public ConcurrentQueue<SentSpan> Spans { get; } = new();

    public ConcurrentQueue<SentLog> Logs { get; } = new();

    public ConcurrentQueue<SentPoint> Points { get; } = new();

    public ConcurrentDictionary<string, string> Resource { get; } = new();

    /// <summary>What a logger that writes everything it is given would have written.</summary>
    public ConcurrentQueue<string> Console { get; } = new();

    public sealed record SentSpan(string Name, string Text, IReadOnlyDictionary<string, string> Tags);

    public sealed record SentLog(string Category, string Body, string Text, IReadOnlyDictionary<string, string> Values);

    public sealed record SentPoint(string Instrument, IReadOnlyDictionary<string, string> Tags);

    public void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ILoggerProvider>(this);
        services.ConfigureOpenTelemetryTracerProvider(
            tracing => tracing.AddProcessor(new SimpleActivityExportProcessor(new Spans_(this))));
        services.ConfigureOpenTelemetryMeterProvider(
            metrics => metrics.AddReader(new BaseExportingMetricReader(new Points_(this))));
        services.ConfigureOpenTelemetryLoggerProvider(
            logging => logging.AddProcessor(new SimpleLogRecordExportProcessor(new Logs_(this))));
    }

    public ILogger CreateLogger(string categoryName) => new Writer(this);

    public void Dispose()
    {
    }

    /// <summary>Everything that was sent or written, as one text.</summary>
    public string Everything() => string.Join(
        '\n',
        Spans.Select(s => s.Text)
            .Concat(Logs.Select(l => l.Text))
            .Concat(Points.Select(p => $"{p.Instrument} {Join(p.Tags)}"))
            .Concat(Resource.Select(r => $"{r.Key}={r.Value}"))
            .Concat(Console));

    private static string Join(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Join(';', values.Select(v => $"{v.Key}={v.Value}"));

    private static Dictionary<string, string> Text(IEnumerable<KeyValuePair<string, object?>> values) =>
        values.ToDictionary(v => v.Key, v => Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? "");

    private sealed class Spans_(TelemetryCapture capture) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var span in batch)
            {
                var tags = Text(span.TagObjects);
                var events = string.Join(';', span.Events.Select(e => e.Name + Join(Text(e.Tags))));
                capture.Spans.Enqueue(new SentSpan(
                    span.DisplayName,
                    $"{span.DisplayName} {span.StatusDescription} {span.TraceStateString} {Join(tags)} {events}",
                    tags));
                foreach (var (key, value) in Text(ParentProvider.GetResource().Attributes!))
                {
                    capture.Resource[key] = value;
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class Logs_(TelemetryCapture capture) : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                // A record is used again, so it is copied now.
                var values = Text(record.Attributes ?? []);
                var scopes = new List<string>();
                record.ForEachScope((scope, list) => list.Add(scope.Scope?.ToString() ?? ""), scopes);
                capture.Logs.Enqueue(new SentLog(
                    record.CategoryName ?? "",
                    record.Body ?? "",
                    $"{record.CategoryName} {record.Body} {record.FormattedMessage} {record.Exception} "
                    + $"{record.TraceState} {Join(values)} {string.Join(';', scopes)}",
                    values));
            }

            return ExportResult.Success;
        }
    }

    private sealed class Points_(TelemetryCapture capture) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                    {
                        tags.Add(tag);
                    }

                    capture.Points.Enqueue(new SentPoint(metric.Name, Text(tags)));
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class Writer(TelemetryCapture capture) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            capture.Console.Enqueue($"{formatter(state, exception)} {exception}");
    }
}
