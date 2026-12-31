using FreeHold.Core.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

// Adds common Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/aspire/service-defaults
public static class Extensions
{
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";

    /// <summary>The setting that turns telemetry on. It is off by default.</summary>
    public const string TelemetryEnabledSetting = "Telemetry:Enabled";

    private static readonly string[] EndpointSettings =
    [
        "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
    ];

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddSafeLogging();
        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Turn on resilience by default
            http.AddStandardResilienceHandler();

            // Turn on service discovery by default
            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>
    /// Sends traces, metrics and log messages to the server owner's collector, only when Telemetry:Enabled is true.
    /// While it is not, nothing of OpenTelemetry is set up.
    /// </summary>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (!builder.Configuration.GetValue<bool>(TelemetryEnabledSetting))
        {
            return builder;
        }

        if (EndpointSettings.All(setting => string.IsNullOrWhiteSpace(builder.Configuration[setting])))
        {
            throw new InvalidOperationException(
                "Telemetry is turned on, but there is nowhere to send it. Set OTEL_EXPORTER_OTLP_ENDPOINT to your "
                + "collector's address, or Telemetry__Enabled=false.");
        }

        // FreeHold's own messages, and errors nothing else dealt with.
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>((category, level) =>
            category?.StartsWith("FreeHold.", StringComparison.Ordinal) == true
                ? level >= LogLevel.Information
                : level >= LogLevel.Error);
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = false;
            logging.IncludeScopes = false;
            logging.ParseStateValues = true;
            logging.AddProcessor(new LogFilter());
        });

        var telemetry = builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddMeter(FreeHoldSignals.Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddView(_ => new MetricStreamConfiguration { TagKeys = TelemetryAllowList.MetricTags })
                // Samples kept beside a metric would carry the tags that were dropped from it.
                .SetExemplarFilter(ExemplarFilterType.AlwaysOff))
            .WithTracing(tracing => tracing
                .AddSource(FreeHoldSignals.Name)
                .AddAspNetCoreInstrumentation(options =>
                    // Exclude health check requests from tracing
                    options.Filter = context =>
                        !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                        && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath))
                // The calls to the sign-in provider.
                .AddHttpClientInstrumentation()
                .AddProcessor(new SpanFilter()));

        if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_SERVICE_NAME"]))
        {
            telemetry.ConfigureResource(resource => resource.AddService("freehold"));
        }

        telemetry.UseOtlpExporter();
        return builder;
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Available in every environment so Docker and the admin can check the server.
        // The response is only a status word; do not add details here without requiring sign-in.
        app.MapHealthChecks(HealthEndpointPath).AllowAnonymous();

        if (app.Environment.IsDevelopment())
        {
            // Only health checks tagged with the "live" tag must pass for app to be considered alive
            app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
            {
                Predicate = r => r.Tags.Contains("live")
            }).AllowAnonymous();
        }

        return app;
    }
}
