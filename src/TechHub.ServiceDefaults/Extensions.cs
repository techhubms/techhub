using System.Diagnostics;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using TechHub.Core.Security;

namespace TechHub.ServiceDefaults;

/// <summary>
/// Extension methods for configuring common .NET Aspire service defaults.
/// </summary>
public static class ServiceDefaultsExtensions
{
    private static readonly string[] _liveHealthCheckTags = ["live"];

    private static readonly HashSet<string> _memoryRuntimeMetrics = new(StringComparer.Ordinal)
    {
        "dotnet.gc.last_collection.heap.size",
        "dotnet.gc.last_collection.heap.fragmentation.size",
        "dotnet.gc.last_collection.memory.committed_size",
        "dotnet.gc.heap.total_allocated",
        "dotnet.gc.pause.time",
        "dotnet.gc.collections",
        "dotnet.process.memory.working_set"
    };
    /// <summary>
    /// Adds service defaults for Aspire orchestration including:
    /// - OpenTelemetry (logging, metrics, tracing)
    /// - Service discovery
    /// - HTTP client resilience
    /// - Health checks
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="additionalTraceFilter">
    /// Optional extra predicate applied to the OpenTelemetry trace filter.
    /// Return <c>false</c> to suppress a trace. Use this to add service-specific
    /// suppression rules (e.g. Blazor disconnect, bot crawlers) without coupling
    /// ServiceDefaults to those concerns.
    /// </param>
    /// <param name="additionalResponseEnricher">
    /// Optional callback invoked by <c>EnrichWithHttpResponse</c> after the response is written.
    /// Use this to enrich or suppress activities based on response properties
    /// (e.g. clear <c>ActivityTraceFlags.Recorded</c> for 4xx responses).
    /// </param>
    /// <param name="additionalActivityProcessor">
    /// Optional <see cref="BaseProcessor{Activity}"/> added to the tracing pipeline.
    /// Use this to suppress or enrich activities that bypass the HTTP filter (e.g. SignalR
    /// hub method invocations that have no <see cref="HttpContext"/>).
    /// </param>
    public static IHostApplicationBuilder AddServiceDefaults(
        this IHostApplicationBuilder builder,
        Func<HttpContext, bool>? additionalTraceFilter = null,
        Action<Activity, HttpResponse>? additionalResponseEnricher = null,
        BaseProcessor<Activity>? additionalActivityProcessor = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureOpenTelemetry(additionalTraceFilter, additionalResponseEnricher, additionalActivityProcessor);

        builder.AddDefaultHealthChecks();

        builder.Services.AddMemoryDiagnostics();
        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Turn on service discovery by default
            http.AddServiceDiscovery();

            // NOTE: Do NOT add AddStandardResilienceHandler() here.
            // Each typed HttpClient configures its own resilience with custom timeouts.
            // A global handler would add a second resilience pipeline with default 30s AttemptTimeout,
            // overriding the per-client configuration.
        });

        return builder;
    }

    /// <summary>
    /// Configures OpenTelemetry for logging, metrics, and tracing with OTLP export.
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="additionalTraceFilter">
    /// Optional extra predicate applied on top of the built-in health-probe and
    /// scanner-probe filters. Return <c>false</c> to suppress a trace.
    /// </param>
    /// <param name="additionalResponseEnricher">
    /// Optional callback invoked by <c>EnrichWithHttpResponse</c> after the response is written.
    /// Use this to enrich or suppress activities based on response properties.
    /// </param>
    /// <param name="additionalActivityProcessor">
    /// Optional <see cref="BaseProcessor{Activity}"/> added to the tracing pipeline.
    /// Use this to suppress or enrich activities that bypass the HTTP filter (e.g. SignalR
    /// hub method invocations that have no <see cref="HttpContext"/>).
    /// </param>
    public static IHostApplicationBuilder ConfigureOpenTelemetry(
        this IHostApplicationBuilder builder,
        Func<HttpContext, bool>? additionalTraceFilter = null,
        Action<Activity, HttpResponse>? additionalResponseEnricher = null,
        BaseProcessor<Activity>? additionalActivityProcessor = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()
                       .AddHttpClientInstrumentation()
                       .AddRuntimeInstrumentation()
                       .AddMeter(MemoryDiagnosticsService.MeterName);

                // Runtime instrumentation emits GC, thread pool, JIT and assembly metrics that once generated
                // ~8 GB/month in AppMetrics and AppPerformanceCounters. Keep only what explains memory usage:
                // live heap per generation, fragmentation, committed memory, allocation volume, GC pauses and
                // collection counts, and the working set. Everything else from the runtime meters is dropped.
                metrics.AddView(instrument =>
                    instrument.Meter.Name is "System.Runtime" or "OpenTelemetry.Instrumentation.Runtime"
                    && !_memoryRuntimeMetrics.Contains(instrument.Name)
                        ? MetricStreamConfiguration.Drop
                        : null);

                // Drop high-volume metrics with no operational value for this app.
                // Only metrics generating >5k rows/day are targeted; everything else is left as-is
                // to avoid over-engineering the blocklist.

                // Tracks connection pool state (active/idle) per backend IP. Azure services rotate
                // IPs constantly, creating a new row per IP (~10x fan-out). http.client.active_requests
                // covers any connection pressure scenario worth alerting on.
                metrics.AddView("http.client.open_connections", MetricStreamConfiguration.Drop);

                // Fires for every Blazor component on every SSR page render (~20 components/request).
                // Pure render profiling data; no production health or alerting value.
                metrics.AddView("aspnetcore.components.update_parameters.duration", MetricStreamConfiguration.Drop);

                // High-volume framework diagnostics that duplicate request/dependency traces or
                // describe internal rendering and memory-pool activity, rather than service health.
                metrics.AddView("aspnetcore.routing.match_attempts", MetricStreamConfiguration.Drop);
                metrics.AddView("aspnetcore.components.navigate", MetricStreamConfiguration.Drop);
                metrics.AddView("aspnetcore.components.render_diff.duration", MetricStreamConfiguration.Drop);
                metrics.AddView("aspnetcore.components.render_diff.size", MetricStreamConfiguration.Drop);
                metrics.AddView("aspnetcore.authentication.authenticate.duration", MetricStreamConfiguration.Drop);
                metrics.AddView("dns.lookup.duration", MetricStreamConfiguration.Drop);
                metrics.AddView("http.client.connection.duration", MetricStreamConfiguration.Drop);
                metrics.AddView("http.client.request.time_in_queue", MetricStreamConfiguration.Drop);
                metrics.AddView("aspnetcore.memory_pool.*", MetricStreamConfiguration.Drop);
                metrics.AddView("kestrel.connection.duration", MetricStreamConfiguration.Drop);

                // The content pipeline fetches RSS feeds and articles from hundreds of distinct
                // external blog/vendor hosts (see RssFeedClient/ArticleFetchClient). Without this
                // view, http.client.* metrics are tagged with server.address/server.port, creating
                // one time series per external host — the dominant contributor to AppMetrics volume.
                // Dropping those tags collapses the series to one per method/status combination
                // while still keeping outbound latency and error-rate visibility.
                var httpClientTagKeys = new[] { "http.request.method", "http.response.status_code", "error.type" };
                metrics.AddView("http.client.request.duration", new MetricStreamConfiguration { TagKeys = httpClientTagKeys });
                metrics.AddView("http.client.active_requests", new MetricStreamConfiguration { TagKeys = httpClientTagKeys });
            })
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation(options =>
                       {
                           // Filter requests that have no diagnostic value and would inflate
                           // App Insights data volume:
                           //   - /health and /alive: App Service health-check pings against
                           //     healthCheckPath, fired periodically × 2 sites.
                           //   - Scanner/attacker probe paths (via ProbeDetector): have no
                           //     diagnostic value and are rejected by middleware anyway.
                           //   - File-extension requests for unknown paths: not served by this
                           //     site (e.g. /devops/js/name.js). Suppressed via the whitelist
                           //     so no span is ever created, not just filtered after the fact.
                           //   - additionalTraceFilter: caller-supplied predicate for
                           //     service-specific suppression (e.g. Web passes Blazor disconnect
                           //     and bot-crawler filters; Api passes nothing here).
                           options.Filter = httpContext =>
                               !IsHealthProbeRequest(httpContext.Request.Path) &&
                               !ProbeDetector.IsProbeRequest(httpContext.Request.Path.Value) &&
                               ProbeDetector.IsKnownStaticAssetOrExtensionless(httpContext.Request.Path.Value) &&
                               (additionalTraceFilter == null || additionalTraceFilter(httpContext));

                           // Fix client.address to reflect the real client IP after the
                           // ForwardedHeaders middleware has updated RemoteIpAddress from
                           // X-Forwarded-For. The OTel SDK captures client.address at activity
                           // start — before ForwardedHeaders runs — so without this override
                           // all requests appear to originate from the App Service front-end/
                           // reverse-proxy IP instead of the real client.
                           options.EnrichWithHttpResponse = (activity, httpResponse) =>
                           {
                               var ip = httpResponse.HttpContext.Connection.RemoteIpAddress;
                               if (ip != null)
                               {
                                   activity.SetTag("client.address", ip.MapToIPv4().ToString());
                               }

                               additionalResponseEnricher?.Invoke(activity, httpResponse);
                           };
                       })
                       .AddHttpClientInstrumentation();

                if (additionalActivityProcessor != null)
                {
                    tracing.AddProcessor(additionalActivityProcessor);
                }
            });

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    /// <summary>The runtime metrics that are kept; all other runtime metrics are dropped.</summary>
    internal static IReadOnlyCollection<string> MemoryRuntimeMetrics => _memoryRuntimeMetrics;

    internal static bool IsHealthProbeRequest(PathString path)
    {
        return path.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/alive", StringComparison.OrdinalIgnoreCase);
    }

    private static IHostApplicationBuilder AddOpenTelemetryExporters(this IHostApplicationBuilder builder)
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        {
            builder.Services.AddOpenTelemetry().UseAzureMonitor();
        }

        return builder;
    }

    /// <summary>
    /// Adds default health checks for liveness and readiness probes.
    /// </summary>
    public static IHostApplicationBuilder AddDefaultHealthChecks(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHealthChecks()
            // Liveness check: verifies the app runtime is responsive and not resource-starved.
            // Intentionally does NOT check external dependencies (DB, APIs) — a DB outage
            // should not trigger container restarts (restart storm).
            .AddCheck("self", () =>
            {
                // Check GC isn't in a catastrophic state (e.g., out of memory pressure)
                var gcInfo = GC.GetGCMemoryInfo();
                var memoryUsagePercent = gcInfo.HighMemoryLoadThresholdBytes > 0
                    ? (double)gcInfo.MemoryLoadBytes / gcInfo.HighMemoryLoadThresholdBytes * 100
                    : 0;

                if (memoryUsagePercent > 95)
                {
                    return HealthCheckResult.Unhealthy(
                        $"Memory pressure critical: {memoryUsagePercent:F0}% of threshold");
                }

                return HealthCheckResult.Healthy();
            }, _liveHealthCheckTags);

        return builder;
    }

    /// <summary>
    /// Maps health check endpoints to the application.
    /// </summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Adding health checks endpoints to applications in non-development environments has security implications.
        // See https://aka.ms/dotnet/aspire/healthchecks for details before enabling in production.

        // App Service polls these periodically per site. DisableHttpMetricsAttribute
        // (.NET 9+) suppresses http.server.request.duration/active_requests and
        // aspnetcore.routing.match_attempts for these endpoints — probe traffic was
        // responsible for the majority of those metrics' AppMetrics ingestion volume.

        // All health checks must pass for app to be considered ready to accept traffic
        app.MapHealthChecks("/health")
           .WithMetadata(new DisableHttpMetricsAttribute());

        // Only health checks tagged with the "live" tag must pass for app to be considered alive
        app.MapHealthChecks("/alive", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        }).WithMetadata(new DisableHttpMetricsAttribute());

        return app;
    }
}
