# Telemetry and Observability

Tech Hub uses three complementary telemetry systems: Application Insights for production monitoring, Google Analytics for user behavior analytics, and the Aspire Dashboard for local development observability.

## Telemetry Overview

| System | Scope | Environment | What It Captures |
|--------|-------|-------------|------------------|
| Application Insights (server) | API + Web backends | Staging, Production | Requests, dependencies, exceptions, traces, metrics, live metrics |
| Application Insights (browser) | Web frontend (client) | Staging, Production | Page views, browser exceptions, client-side performance |
| Google Analytics 4 | Web frontend (client) | Any non-Development environment where a measurement ID is configured (Production) | User behavior, page views, traffic analytics |
| Aspire Dashboard | API + Web backends | Development | Distributed traces, structured logs, metrics (via OTLP) |

## Application Insights

### Server-Side Telemetry

Both the API and Web services export OpenTelemetry data to Application Insights via the `Azure.Monitor.OpenTelemetry.AspNetCore` package. This is configured in `TechHub.ServiceDefaults` and runs automatically when the `APPLICATIONINSIGHTS_CONNECTION_STRING` environment variable is present.

The shared `AddServiceDefaults()` method configures:

- **Logging**: Structured logs with formatted messages and scopes
- **Metrics**: ASP.NET Core request metrics, HTTP client metrics, a small allowlist of .NET runtime memory metrics and the memory probes (see [Memory Diagnostics](#memory-diagnostics)). All other runtime metrics are dropped to keep ingestion volume low
- **Tracing**: ASP.NET Core request traces (health probe endpoints excluded), HTTP client dependency traces

High-volume routing matches, Blazor navigation and render-diff, authentication timing, DNS lookups, outgoing connection duration and queue time, ASP.NET memory-pool and Kestrel connection-duration metrics are dropped. Request duration, HTTP dependencies, rate limits, connection counts, memory diagnostics and MCP metrics remain available. Trace filtering and metric filtering are independent.

When `APPLICATIONINSIGHTS_CONNECTION_STRING` is set, `UseAzureMonitor()` exports all three signals to Application Insights. When `OTEL_EXPORTER_OTLP_ENDPOINT` is set (local dev), `UseOtlpExporter()` sends the same signals to the Aspire Dashboard. Both exporters can run simultaneously.

### Cloud Role Names

Each service identifies itself in Application Insights via `OTEL_SERVICE_NAME`, which maps to the cloud role name shown in Application Map, Live Metrics, and transaction search:

| Service | Cloud Role Name | Set By |
|---------|----------------|--------|
| API | `techhub-api` | `OTEL_SERVICE_NAME` in Bicep and docker-compose |
| Web | `techhub-web` | `OTEL_SERVICE_NAME` in Bicep and docker-compose |

In local development with Aspire, the resource names `api` and `web` from the AppHost serve as service names automatically.

### Client-Side Telemetry (Browser SDK)

The Application Insights JavaScript SDK loads in the Web frontend in every environment except Development. It captures browser-side page views, client exceptions, and performance timings. The SDK is injected conditionally in `App.razor` when both conditions are met:

1. `ASPNETCORE_ENVIRONMENT` is not `Development`
2. `APPLICATIONINSIGHTS_CONNECTION_STRING` is non-empty

Blazor enhanced navigation page views are tracked manually via `Blazor.addEventListener('enhancedload', ...)` since the SDK's automatic route tracking does not work with Blazor's client-side navigation.

The browser SDK excludes Chrome's deprecated `unload` event. This avoids its permissions-policy warning and keeps unload handlers from preventing back/forward cache eligibility, while supported page lifecycle events remain available for telemetry flushing.

### Environment Behavior

| Environment | Server Telemetry | Browser SDK |
|-------------|-----------------|-------------|
| Development | No (no connection string) | No |
| Staging | Yes | Yes |
| Production | Yes | Yes |

### Application Map

With both services reporting via `OTEL_SERVICE_NAME`, the Application Map shows:

- **techhub-web** - Blazor frontend, depends on techhub-api
- **techhub-api** - REST API, depends on PostgreSQL

The Web-to-API dependency is automatically captured through HTTP client tracing with distributed trace context propagation.

## Availability Tests

Application Insights availability tests actively probe the web frontend from West Europe every 15 minutes and alert when an outage is detected. Probing from a single region at a reduced frequency keeps Azure Monitor availability test costs down. 15 minutes (900 seconds) is the least frequent interval the standard test accepts.

### What Is Tested

Each hostname in the `primaryHosts` Bicep parameter (e.g. `tech.hub.ms`, `tech.xebia.ms`) gets its own standard availability test that sends an HTTP GET to `https://<host>/` and validates:

- HTTP 200 response
- SSL certificate validity (alerts when fewer than 7 days remain)

### Probe Locations

| Location ID | Region |
|-------------|--------|
| `emea-nl-ams-azr` | West Europe (Amsterdam) |

### Alert Behavior

A metric alert (severity 1) is created alongside each test. It fires when the West Europe probe location fails within a 5-minute window, evaluated every minute.

Alerts notify the shared operational action group (`ag-techhub-ops`), which emails the address configured via the `alertEmailAddress` parameter.

### When No Tests Are Created

Tests are only created when `primaryHosts` is non-empty in the Bicep deployment. If no custom hostnames are provided, no availability tests or alerts are created.

## App Service Plan Memory Alert

The API and Web sites share one App Service Plan. When its memory runs out both sites freeze for several minutes and then restart, which shows up as a burst of HTTP 5xx (and the **Failed HTTP requests** alert). The **App Service Plan memory** alert (`alert-prod-appservice-memory` in `infra/modules/alerts.bicep`, severity 2) fires when the plan's `MemoryPercentage` averages above 85% over 15 minutes, so a saturated plan is reported before it causes errors. Like the other alerts it notifies `ag-techhub-ops`.

## AI Completion Alert

The AI completion alert counts Standard-tier 429s, exhausted Flex requests without fallback, and AI HTTP 5xx responses. It fires when more than 10 occur in 15 minutes. Flex 429s followed by a successful retry or fallback do not count: those are expected when Flex capacity is unavailable. The old account-wide client-error metric alert is disabled to avoid duplicate, non-actionable alerts.

## Memory Diagnostics

Both sites report what their memory is made of, so a spike in the plan's memory can be traced to an app and a cause. Both run with workstation GC (`ServerGarbageCollector` is `false` in the project files) next to the heap hard limit and `DOTNET_GCConserveMemory`, because server GC keeps a heap per core and the two sites share a 2 vCPU plan.

| Metric | Meaning |
|--------|---------|
| `dotnet.gc.last_collection.heap.size` | Live managed heap after the last GC, per generation (`gen0`, `gen1`, `gen2`, `loh`, `poh`) |
| `dotnet.gc.last_collection.heap.fragmentation.size` | Unusable space in each generation |
| `dotnet.gc.last_collection.memory.committed_size` | Memory the GC has committed from the OS |
| `dotnet.gc.heap.total_allocated` | Total bytes allocated, whose growth shows the allocation rate (compare with request counts per route) |
| `dotnet.gc.pause.time`, `dotnet.gc.collections` | Time spent paused in GC and number of collections per generation |
| `dotnet.process.memory.working_set` | Process working set |
| `techhub.cache.entries` | Entries in the in-memory cache (API and Web) |
| `techhub.circuits.open`, `techhub.circuits.connected` | Blazor circuits on the server and how many have a client attached (Web). The difference is the retained disconnected circuits |

Only these runtime metrics are exported. The runtime meters emit many more series, which once generated about 8 GB a month, so everything else is dropped in `ConfigureOpenTelemetry`.

When `DOTNET_GCHeapHardLimit` is set (production), `MemoryDiagnosticsService` also logs one warning, at most every 5 minutes, once the live heap after the last full (gen2) GC reaches 80% of that limit. Live means the generation sizes without their free space, and a given GC is only reported once, so an unchanged snapshot is never repeated. The warning contains the live size per generation, committed memory, fragmentation, pinned objects, GC counts, threads and queued work items, plus every probe value (circuits, cache entries). Find it in the `traces` table by searching for `Live managed heap after full GC`. The probes are registered with `AddMemoryDiagnosticsProbe`, so adding another number only needs one registration.

These metrics show whether the managed heap, large objects or something outside the heap (the process working set minus the heap) is growing, and what the app held at that moment. They cannot name the objects. For that, take a memory dump or `dotnet-gcdump` while the problem is happening, which requires a deliberate, temporary SCM access rule (see [network-architecture.md](network-architecture.md#app-service-publishing-and-diagnostics)).

## Container Crash Diagnostics

The production API and Web send App Service platform and container stdout/stderr logs to the Log Analytics workspace, in `AppServicePlatformLogs` and `AppServiceConsoleLogs` respectively. Query `ResultDescription` in the console table around a crash to find runtime output that may not reach Application Insights. Console logging duplicates some application logs and may include sensitive data; workspace access, retention and ingestion costs apply. It does not guarantee a managed stack trace or dump for a native crash.

The `alert-prod-appservice-crash` log alert checks both sites every five minutes and notifies the operations action group on exit code 137 or 139 in a 15-minute window. It does not exclude deployment-related exits; correlate alerts with deployments and other logs. An exit code alone does not establish the root cause.

The Web container uses the stable .NET 11.0.0 runtime image, pinned to a patch version; Dependabot checks for image updates. Pinning the current stable runtime does not by itself diagnose or fix the crashes. The API continues to use the servicing `11.0` tag.

## Not-Found Failure Tracking

All pages that render "not found" content inline (content-item pages, custom pages, and layout-level invalid-section errors) mark their OpenTelemetry span as failed with:

```csharp
Activity.Current?.SetStatus(ActivityStatusCode.Error, "Content not found");
```

This makes the span appear on the **Failures** blade in Application Insights, enabling monitoring of how often users hit non-existent URLs. The description is always `"Content not found"` regardless of the URL, so the failure can be grouped and trended by operation name.

> **Note**: Single-segment URLs handled entirely by `UrlNormalizationMiddleware` (returning HTTP 404 directly) are automatically tracked as failures by ASP.NET Core request tracing — no extra code needed. The `Activity.SetStatus` calls above cover the in-page cases where the Blazor component renders inline not-found content (the `NotFoundContent` component also sets `HttpContext.Response.StatusCode = 404` during SSR prerendering, so the HTTP response carries a real 404 for crawlers even in those cases).

Scanner/probe requests and bot crawlers are **excluded entirely** from tracing by the `options.Filter` predicate in `ConfigureOpenTelemetry` (see `Extensions.cs`). Probe paths are filtered via `ProbeDetector.IsProbeRequest()` and bot user agents via `WebTelemetryFilters.IsBotRequest()` — no Activity span is ever started for these requests, so they cannot appear on the Failures blade at all.

## Keeping Log Volume Low

Log Analytics charges per GB after the first 5 GB a month, and most page views come from crawlers. Besides the filters above, three kinds of records are left out:

| Left out | Why | Where |
|---|---|---|
| API calls made for a page view that Web does not record | The Azure Monitor sampler in the API ignores the caller's decision, so the calls for every crawler page view were still logged. The API now follows the `traceparent` header. Responses with status 500 or higher are not dropped by this rule | `ApiTelemetryFilters.SuppressIfCallerNotRecorded` |
| Successful `Route ... -> ...` dependencies of page requests | Blazor emits one per page view. It repeats the recorded request and only measures the route lookup. Navigation inside an open circuit is kept, because it has no page request | `BlazorNoiseSuppressor` |
| The `_APPRESOURCEPREVIEW_` metric | An always-zero record sent with every export batch | `OTEL_DOTNET_AZURE_MONITOR_ENABLE_RESOURCE_METRICS` |

Under heavy load the Azure Monitor sampler can also leave out requests, before the response status is known. If it leaves out a Web request, the API calls of that request are left out too.

Request metrics (`http.server.request.duration`) are not filtered, so total traffic including crawlers stays visible there.

## Suppressing Structural-Noise 4xx

Even after probe and bot suppression, some requests that reach the full Blazor pipeline produce 404 or 405 responses that are structural noise — not real errors:

| Status | Source | Why it's noise |
|--------|--------|----------------|
| 404 | Unknown paths (`/bla`) re-executed through `UseStatusCodePagesWithReExecute` | Bots and stale links following dead URLs; the server handled it correctly |
| 405 | `HttpMethodFilterMiddleware` blocking OPTIONS/PUT/PATCH/etc | Scanner probes testing for REST APIs on the web host |

Azure Monitor counts any span with an HTTP status of 400–499 as a `requests/failed` data point (`success == false`), which inflates the failed-request metric for traffic that is completely expected. The **Failed HTTP requests** alert (`infra/modules/alerts.bicep`) therefore does not use `success`: it counts only `resultCode >= 500` (more than 10 in 15 minutes), so any 4xx, 499 or aborted-circuit (`0`) result can never fire it. The one 5xx it ignores is the deliberate **503** the Web app answers when too many author pages render at once (see [url-routing.md](url-routing.md#rate-limiting)): those request traces carry the property `techhub.load_shed = author-render` and are excluded, so a crawl that is being shed does not page anyone.

The Web service registers `WebTelemetryFilters.SuppressIfClientError` as the `additionalResponseEnricher` callback in `AddServiceDefaults`. This callback runs inside `EnrichWithHttpResponse` — **after the response is written but before `Activity.Stop()` fires** — which is the only window where the status code is known and the export flag can still be cleared:

```csharp
// Clears ActivityTraceFlags.Recorded for 404 and 405 only.
// The Azure Monitor BatchExportProcessor checks this flag in OnEnd();
// if it is not set, the activity is never added to the export queue.
if (response.StatusCode is 404 or 405)
{
    activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
}
```

Only 404 and 405 are suppressed. Codes with real diagnostic value are retained:

| Code | Retained | Reason |
|------|----------|--------|
| 429 | ✅ | Rate-limit surges indicate scraping or DDoS attack traffic |
| 401 / 403 | ✅ | Auth failures can reveal misconfigurations or bugs |
| 400 | ✅ | Bad request inputs warrant investigation |
| 5xx | ✅ | Server errors always trigger alerts |

## Google Analytics

GA4 is active in Production only. The measurement ID is supplied through the `GoogleAnalytics__MeasurementId` environment variable, set by the Bicep deployment (`infra/modules/web.bicep`), and is left empty for PR previews so preview traffic never reaches GA reports. See [google-analytics.md](google-analytics.md) for the configuration details.

## File Logging

In addition to the telemetry exporters, both the API and Web services write log lines to a local file during development. `FileLoggerProvider` (in `TechHub.Core.Logging`) is added in each service's `Program.cs` unless file logging is skipped.

| Setting | Purpose |
|---------|---------|
| `AppSettings:SkipFileLogging` | When `true`, no file provider is registered. Set to `true` in each service's `appsettings.Production.json` because production containers log to stdout and stderr, which Azure collects |
| `TECHHUB_TMP` (environment variable) | Directory for log output. Falls back to the system temp directory when unset (the dev container sets it to the workspace `.tmp/` folder, docker-compose to `/tmp/techhub`) |
| `Logging:File:LogLevel` | Per-category minimum levels for the file provider, independent of the console `Logging:LogLevel` section. `Default` sets the fallback level (Information when absent), and the longest matching category prefix wins |

Log files are named `{api|web}-{environment}.log` and live in a `logs` folder under the output directory, for example `logs/web-development.log`. Entries use the Europe/Brussels timezone, and exception output is compacted to the exception chain plus stack frames from TechHub code.

Writes go through a bounded background queue (10,000 entries). When the queue is full, a log call waits up to 100 ms for space before dropping the entry, so a saturated logger can briefly block a request thread. Separately, the background writer retries for up to about 100 ms when another process (such as a parallel test run) holds the file lock. Write failures are swallowed, so logging cannot take the application down.

## Local Development (Aspire Dashboard)

During local development, the Aspire Dashboard at `http://localhost:18888` provides the same observability signals without requiring Azure resources.

The Aspire AppHost automatically configures `OTEL_EXPORTER_OTLP_ENDPOINT` for both services, which enables the OTLP exporter in `ServiceDefaults`. The dashboard shows:

- **Traces**: Distributed traces across API and Web with full request/dependency correlation
- **Structured Logs**: All log output with severity, scopes, and structured properties
- **Metrics**: Request rates, response times, and HTTP client metrics

When running via docker-compose (`Run -Docker`), the same setup applies - an Aspire Dashboard container receives OTLP data from both services.

## MCP Server Telemetry

The MCP server at `/mcp` emits two kinds of signals, both exported through the regular OpenTelemetry pipeline:

- **MCP SDK signals** (`Experimental.ModelContextProtocol`): spans and metrics per protocol call, with attributes such as `mcp.method.name` and `gen_ai.tool.name`.
- **Tech Hub signals** (`TechHub.Mcp`): the `techhub.mcp.content.requests` counter and `techhub.mcp.content.duration` histogram, tagged with `techhub.section` and `techhub.result` (`cache_hit`, `cache_miss`, `cache_bypass` for requests with `query`, `tags`, `days`, `since` or `contentType`, which skip the cache, or `error`), plus a `McpContent.GetLatest` span per latest-content tool call. These show cache effectiveness per section.

## Configuration Reference

### Environment Variables

| Variable | Purpose | Where Set |
|----------|---------|-----------|
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Enables Azure Monitor exporter | Bicep (staging/prod), not set locally |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Enables OTLP exporter for Aspire Dashboard | Aspire AppHost (auto), docker-compose |
| `OTEL_SERVICE_NAME` | Cloud role name in Application Insights / service name in Aspire | Bicep, docker-compose, Aspire AppHost (auto) |
| `OTEL_DOTNET_AZURE_MONITOR_ENABLE_RESOURCE_METRICS` | Set to `false` to leave out the `_APPRESOURCEPREVIEW_` metric | Bicep |

### Infrastructure

| File | What It Does |
|------|-------------|
| [infra/modules/monitoring.bicep](../infra/modules/monitoring.bicep) | Creates Application Insights + Log Analytics Workspace + availability tests |
| [infra/modules/api.bicep](../infra/modules/api.bicep) | Passes connection string and service name to API container |
| [infra/modules/web.bicep](../infra/modules/web.bicep) | Passes connection string, service name and the Google Analytics measurement ID to Web container |

## Implementation Reference

- [Extensions.cs](../src/TechHub.ServiceDefaults/Extensions.cs) - OpenTelemetry configuration and exporter setup
- [MemoryDiagnostics.cs](../src/TechHub.ServiceDefaults/MemoryDiagnostics.cs) - Memory probes, metrics and the high-heap snapshot warning
- [CircuitCountHandler.cs](../src/TechHub.Web/Services/CircuitCountHandler.cs) - Open and connected Blazor circuit counts
- [Extensions.cs](../src/TechHub.ServiceDefaults/Extensions.cs) (`ConfigureOpenTelemetry`) - Inline `options.Filter` excludes health probes and scanner probes via `ProbeDetector.IsProbeRequest()` before any span is created
- [WebTelemetryFilters.cs](../src/TechHub.Web/Telemetry/WebTelemetryFilters.cs) - Web-specific trace filters: suppresses `/_blazor/disconnect` 499s, bot requests, and clears `ActivityTraceFlags.Recorded` for 404/405 responses via `SuppressIfClientError`
- [BlazorNoiseSuppressor.cs](../src/TechHub.Web/Telemetry/BlazorNoiseSuppressor.cs) - Drops failed hub calls and the component route activities of page requests
- [ApiTelemetryFilters.cs](../src/TechHub.Api/Telemetry/ApiTelemetryFilters.cs) - Drops API calls for page views that Web does not record
- [McpTelemetry.cs](../src/TechHub.Web/MCP/McpTelemetry.cs) - MCP content metrics and activity source
- [App.razor](../src/TechHub.Web/Components/App.razor) - Browser SDK and GA4 script injection
- [AppHost.cs](../src/TechHub.AppHost/AppHost.cs) - Aspire service orchestration
- [docker-compose.yml](../docker-compose.yml) - Docker environment variables for OTLP and service names
- [monitoring.bicep](../infra/modules/monitoring.bicep) - Application Insights Azure resource
