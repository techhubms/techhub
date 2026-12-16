using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Polly;
using TechHub.Core.Logging;
using TechHub.Core.Models;
using TechHub.ServiceDefaults;
using TechHub.Web.Components;
using TechHub.Web.Endpoints;
using TechHub.Web.MCP;
using TechHub.Web.Middleware;
using TechHub.Web.RateLimiting;
using TechHub.Web.Services;
using TechHub.Web.Telemetry;

var builder = WebApplication.CreateBuilder(args);

// Add Aspire service defaults (OpenTelemetry, service discovery, resilience, health checks).
// WebTelemetryFilters suppresses Blazor disconnect noise and bot-crawler 404s from traces.
// SuppressIfClientError clears ActivityTraceFlags.Recorded for 4xx responses so they are
// not exported to App Insights and do not inflate the requests/failed metric.
// additionalActivityProcessor: suppresses failed ComponentHub/UpdateRootComponents activities
// (Blazor Server push to disconnected circuits, success=false resultCode=0 in App Insights).
// CA2000 suppressed: TracerProviderBuilder.AddProcessor takes ownership and disposes the processor.
#pragma warning disable CA2000 // Dispose objects before losing scope
builder.AddServiceDefaults(
    additionalTraceFilter: WebTelemetryFilters.ShouldTrace,
    additionalResponseEnricher: WebTelemetryFilters.SuppressIfClientError,
    additionalActivityProcessor: new BlazorHubNoiseSuppressor());
#pragma warning restore CA2000 // Dispose objects before losing scope

// MCP telemetry: the SDK's own spans/metrics (method, tool name, duration) plus our content-level metrics.
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(McpTelemetry.Name, "Experimental.ModelContextProtocol"))
    .WithMetrics(metrics => metrics.AddMeter(McpTelemetry.Name, "Experimental.ModelContextProtocol"));

// Log environment during startup for verification
using (var loggerFactory = LoggerFactory.Create(b => b.AddConsole()))
{
    var logger = loggerFactory.CreateLogger("Startup");
    logger.LogInformation("🚀 TechHub.Web starting in {Environment} environment", builder.Environment.EnvironmentName);
}

// Configure file logging
// Skipped in production (AppSettings:SkipFileLogging = true) — containers log to stdout/stderr.
var skipFileLogging = builder.Configuration.GetValue<bool>("AppSettings:SkipFileLogging");
if (!skipFileLogging)
{
    // Use TECHHUB_TMP if set (devcontainer), otherwise the system temp directory
    var tmpDir = Environment.GetEnvironmentVariable("TECHHUB_TMP") ?? Path.GetTempPath();
    var logPath = Path.Combine(tmpDir, "logs", $"web-{builder.Environment.EnvironmentName.ToLowerInvariant()}.log");

    // Parse log levels from configuration
    var logLevels = new Dictionary<string, LogLevel>();
    var logLevelSection = builder.Configuration.GetSection("Logging:File:LogLevel");
    foreach (var child in logLevelSection.GetChildren())
    {
        if (Enum.TryParse<LogLevel>(child.Value, ignoreCase: true, out var level))
        {
            logLevels[child.Key] = level;
        }
    }

    // FileLoggerProvider is registered with DI and disposed by framework
#pragma warning disable CA2000
    builder.Logging.AddProvider(new FileLoggerProvider(logPath, logLevels));
#pragma warning restore CA2000
}

// Configure routing to be case-insensitive for better UX
builder.Services.Configure<RouteOptions>(options =>
{
    options.LowercaseUrls = true;
    options.LowercaseQueryStrings = false; // Keep query strings as-is
});

builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
    options.Preload = true;
});

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// ─── Admin Authentication (Azure AD / Microsoft Entra ID) ────────────────────
// Uses Microsoft.Identity.Web (OIDC + cookie session). No password stored in config.
// Required appsettings / environment variables:
//   AzureAd:TenantId     — Directory (tenant) ID from the Entra app registration
//   AzureAd:ClientId     — Application (client) ID from the Entra app registration
//   AzureAd:ClientSecret — Client secret (set as a deployment secret, never in source)
// The admin area is accessible to any user assigned to the enterprise application.
// To restrict to specific users/groups, configure assignment required + add group claims
// to the app registration in Entra ID.
var azureAdClientId = builder.Configuration["AzureAd:ClientId"];
var isAzureAdConfigured = !string.IsNullOrEmpty(azureAdClientId);

if (isAzureAdConfigured)
{
    // Acquire a proper access token (not an id_token) for calling the API.
    // Requires an "Expose an API" scope on the Entra app registration
    // (e.g. api://<client-id>/Admin.Access) configured in AzureAd:Scopes.
    var apiScopes = builder.Configuration.GetValue<string>("AzureAd:Scopes")?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        ?? [];

    builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"))
        .EnableTokenAcquisitionToCallDownstreamApi(apiScopes)
        .AddInMemoryTokenCaches();

    // Always show account picker so users can switch accounts.
    // PostConfigure ensures Microsoft.Identity.Web's event handlers are already registered;
    // we chain ours before calling the existing handler to preserve token redemption.
    builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
    {
        var previousHandler = options.Events.OnRedirectToIdentityProvider;
        options.Events.OnRedirectToIdentityProvider = async context =>
        {
            context.ProtocolMessage.Prompt = "select_account";
            await previousHandler(context);
        };
    });
}
else
{
    // When Azure AD is not configured (local dev without Entra), register cookie
    // auth so the auth middleware doesn't throw. Admin pages simply won't work.
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options => options.LoginPath = "/admin/login");
}

builder.Services.AddAuthorization();

// AddMicrosoftIdentityUI registers the /MicrosoftIdentity/Account/* controller
// which requires the OpenIdConnect scheme — only register when Azure AD is configured.
var mvcBuilder = builder.Services.AddControllersWithViews();
if (isAzureAdConfigured)
{
    mvcBuilder.AddMicrosoftIdentityUI();
}

// Section cache for immediate (flicker-free) navigation rendering
builder.Services.AddSingleton<SectionCache>();

// Background service to periodically refresh the SectionCache from the API
builder.Services.AddHostedService<SectionCacheRefreshService>();

// Readiness health check: reports whether SectionCache has been populated from the API.
// Included in /health (not tagged "live") — on this single-instance Basic plan, App Service
// never removes the instance from rotation for a failing /health; it only replaces the
// instance after a full continuous hour of failures (see docs/health-checks.md), so this
// mainly surfaces a monitoring signal rather than gating traffic.
builder.Services.AddHealthChecks()
    .AddCheck<SectionCacheHealthCheck>("section-cache")
    .AddCheck<ApiHealthCheck>("api-connectivity");

// Hero banner cache for immediate rendering without per-request API calls
builder.Services.AddSingleton<HeroBannerCache>();
builder.Services.AddSingleton<AuthorCache>();

// Background service to periodically refresh the HeroBannerCache from the API
builder.Services.AddHostedService<HeroBannerCacheRefreshService>();

// Feature toggles: cached copy of who can use which feature, refreshed from the API, and the per-visitor check on top of it
builder.Services.AddSingleton<FeatureToggleCache>();
builder.Services.AddHostedService<FeatureToggleCacheRefreshService>();
builder.Services.AddScoped<IFeatureGate, FeatureGate>();

// HTTP context accessor for reading cookies during SSR (e.g. sidebar collapsed state)
builder.Services.AddHttpContextAccessor();

// In-memory cache for MCP tool responses
builder.Services.AddMemoryCache();
builder.Services.AddOptions<McpOptions>()
    .BindConfiguration(McpOptions.ConfigurationKey)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddScoped<LatestContentProvider>();
builder.Services.AddScoped<RoundupContentProvider>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ContentToolCatalog>();

// Favicon service for base64-encoded favicon (eliminates HTTP requests)
builder.Services.AddSingleton<FaviconService>();

// Error handling service for centralized exception management
builder.Services.AddScoped<ErrorService>();

// Circuit-scoped cache for content grid (Load More) state (survives enhanced navigations for back-button support)
builder.Services.AddScoped<ContentGridStateCache>();

// Homepage stats (recent count, total count) shared between Home.razor and SubNav.razor
builder.Services.AddScoped<HomepageStatsState>();

// Domain-based branding (tech.xebia.ms vs tech.hub.ms)
builder.Services.AddScoped<BrandingService>();

// Configure SignalR for Blazor Server with increased timeouts for reliability
builder.Services.AddSignalR(options =>
{
    // Increase timeouts to prevent premature disconnections during initialization,
    // when switching between apps on mobile/tablet, or when browser throttles
    // background tabs (timers/network processing delayed in unfocused tabs).
    //
    // Relationship: each side's timeout must be > 2× the other side's keep-alive.
    //   Server KeepAliveInterval (15s) × 2 < Client serverTimeout (120s) ✓
    //   Client keepAliveInterval (15s) × 2 < Server ClientTimeout (120s) ✓
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(120);
    options.HandshakeTimeout = TimeSpan.FromSeconds(30);
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    // The browser sends prerendered component state back with its initial circuit handshake.
    // Large content pages can exceed 256KB, so allow up to 1MB while keeping the payload bounded.
    options.MaximumReceiveMessageSize = 1024 * 1024; // 1MB
});

// Circuit counts, exported as metrics and included in memory snapshot logs (see MemoryDiagnosticsService).
builder.Services.AddSingleton<CircuitCountHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(
    sp => sp.GetRequiredService<CircuitCountHandler>());
builder.Services.AddMemoryDiagnosticsProbe("circuits.open", sp =>
{
    var handler = sp.GetRequiredService<CircuitCountHandler>();
    return () => handler.Open;
});
builder.Services.AddMemoryDiagnosticsProbe("circuits.connected", sp =>
{
    var handler = sp.GetRequiredService<CircuitCountHandler>();
    return () => handler.Connected;
});

// Disconnected circuits (dropped connections: mobile app switches, bots, abandoned tabs) hold their
// component tree in memory until they expire. Keep that window short and the count bounded: this is a
// read-mostly site, and a client whose circuit is gone gets the "Reload page" / "Resume" prompt.
// Evicted circuits also persist their state in memory for resume, so cap that store as well.
builder.Services.AddOptions<Microsoft.AspNetCore.Components.Server.CircuitOptions>()
    .Configure(options =>
    {
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(1);
        options.DisconnectedCircuitMaxRetained = 50;
        options.PersistedCircuitInMemoryRetentionPeriod = TimeSpan.FromMinutes(15);
        options.PersistedCircuitInMemoryMaxRetained = 100;
        // Surface detailed errors in Development so unhandled circuit exceptions are visible
        if (builder.Environment.IsDevelopment())
        {
            options.DetailedErrors = true;
        }
    });

// Configure HTTP client for API with service discovery
// When running via Aspire, "https+http://api" resolves via service discovery
// When running standalone, falls back to ApiBaseUrl config (e.g., https://localhost:5001)
var apiBaseUrl = builder.Configuration["services:api:https:0"]
    ?? builder.Configuration["services:api:http:0"]
    ?? builder.Configuration["ApiBaseUrl"]
    ?? "https://localhost:5001";

// Log the resolved API base URL for debugging
builder.Logging.AddSimpleConsole();
#pragma warning disable CA2000 // Intentional: Single-use logger for startup diagnostics, disposed with app lifetime
var startupLogger = LoggerFactory.Create(b => b.AddConsole()).CreateLogger("Startup");
#pragma warning restore CA2000
startupLogger.LogInformation("🔗 Connecting to API at: {ApiBaseUrl}", apiBaseUrl);

// Register delegating handler for forwarding auth tokens to admin API endpoints
builder.Services.AddTransient<AdminTokenDelegatingHandler>();

builder.Services.AddHttpClient<TechHubApiClient>((sp, client) =>
{
    client.BaseAddress = new Uri(apiBaseUrl);
    // Generous timeout: some admin operations (URL processing) involve AI calls that take 30-60s.
    client.Timeout = TimeSpan.FromMinutes(3);
})
.AddHttpMessageHandler<AdminTokenDelegatingHandler>()
.ConfigurePrimaryHttpMessageHandler(sp =>
{
    var handler = new SocketsHttpHandler();

    // Only bypass SSL validation in Development (Docker uses self-signed certs)
    var env = sp.GetRequiredService<IHostEnvironment>();
    if (env.IsDevelopment())
    {
#pragma warning disable CA5359 // Required for Docker inter-container HTTPS communication in development
        handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true
        };
#pragma warning restore CA5359
    }

    return handler;
})
.AddResilienceHandler("web-api-retry", (pipeline, context) =>
{
    var logger = context.ServiceProvider
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("TechHub.Web.Resilience");

    // 3 fast retries for transient failures (dropped connections, brief API restarts).
    // Exponential backoff: 50 → 100 → 200ms with jitter (~350ms worst case total).
    // Retries are restricted to idempotent methods (GET, HEAD) to avoid replaying
    // non-idempotent admin operations (POST, DELETE) that could cause duplicate side effects.
    // OnRetry logs at Debug so intermediate attempts stay out of Warning/Error channels.
    // The final failure (after all retries) is logged at Error by TechHubApiClient.catch — exactly once.
    pipeline.AddRetry(new Microsoft.Extensions.Http.Resilience.HttpRetryStrategyOptions
    {
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromMilliseconds(50),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        ShouldHandle = args =>
        {
            // Only retry idempotent HTTP methods to prevent duplicate side-effects on
            // admin POST/DELETE endpoints (processing triggers, cache invalidation, etc.).
            var method = args.Outcome.Result?.RequestMessage?.Method;
            var isIdempotent = method == HttpMethod.Get || method == HttpMethod.Head;
            return new ValueTask<bool>(isIdempotent && HttpClientResiliencePredicates.IsTransient(args.Outcome));
        },
        OnRetry = args =>
        {
            logger.LogDebug(
                args.Outcome.Exception,
                "Web→API transient failure (attempt {Attempt}/3), retrying in {Delay}ms",
                args.AttemptNumber + 1,
                args.RetryDelay.TotalMilliseconds);
            return ValueTask.CompletedTask;
        },
    });
});
// Register interface for dependency injection (scoped to match HttpClient lifetime)
builder.Services.AddScoped<ITechHubApiClient>(sp => sp.GetRequiredService<TechHubApiClient>());

// Readiness health check: verifies Web can reach the API over the network (see ApiHealthCheck).
// Uses its own short-timeout HttpClient — the health check must fail fast, not wait
// out TechHubApiClient's generous 3-minute timeout for slow admin operations.
builder.Services.AddHttpClient<ApiHealthCheck>(client =>
{
    client.BaseAddress = new Uri(apiBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
})
.ConfigurePrimaryHttpMessageHandler(sp =>
{
    var handler = new SocketsHttpHandler();
    var env = sp.GetRequiredService<IHostEnvironment>();
    if (env.IsDevelopment())
    {
#pragma warning disable CA5359 // Required for Docker inter-container HTTPS communication in development
        handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true
        };
#pragma warning restore CA5359
    }

    return handler;
});

// Rate limiting: protect the public Web surface against excessive requests and bot scraping
// Loopback exemptions are scoped to Development so that a spoofed X-Forwarded-For: 127.0.0.1
// cannot bypass rate limiting in production (UseForwardedHeaders runs before UseRateLimiter).
var isLoopbackExempt = builder.Environment.IsDevelopment();
const string AuthorPagesPolicy = "web-authors";
builder.Services.AddOptions<RateLimitingOptions>()
    .BindConfiguration(RateLimitingOptions.ConfigurationKey);
builder.Services.AddRateLimiter(options =>
{
    // Per-IP fixed-window policy. Loopback exemption is restricted to Development: UseForwardedHeaders
    // rewrites RemoteIpAddress before UseRateLimiter runs, so a spoofed X-Forwarded-For: 127.0.0.1
    // could otherwise bypass rate limiting in production.
    static string? GetExemptionKey(HttpContext context, bool isLoopbackExempt)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (isLoopbackExempt && ip != null && IPAddress.IsLoopback(ip))
        {
            return "loopback";
        }

        // The E2E suite runs from a single runner IP; its secret token (never the IP) is what exempts it.
        var bypassToken = context.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue.E2EBypassToken;
        return E2ERateLimitBypass.Matches(context, bypassToken) ? "e2e-bypass" : null;
    }

    void AddPerIpPolicy(string policyName, int permitLimit, int queueLimit)
    {
        options.AddPolicy(policyName, context =>
        {
            if (GetExemptionKey(context, isLoopbackExempt) is { } exemptionKey)
            {
                return RateLimitPartition.GetNoLimiter(exemptionKey);
            }

            var ip = context.Connection.RemoteIpAddress;
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: ip?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitLimit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = queueLimit
                });
        });
    }

    // A distributed crawl asks for author pages from many IPs, so the per-IP limit does not stop the renders from
    // adding up in memory (each page is a large HTML response). This limiter caps how many author pages render at
    // the same time across all clients and sheds the rest with 503. It runs before the per-IP policy.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var policyName = context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (policyName != AuthorPagesPolicy || GetExemptionKey(context, isLoopbackExempt) is not null)
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        var limits = context.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue;
        return RateLimitPartition.GetConcurrencyLimiter(
            partitionKey: "author-pages",
            factory: _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = Math.Max(1, limits.AuthorPageConcurrency),
                QueueLimit = Math.Max(0, limits.AuthorPageQueue),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            });
    });

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.OnRejected = async (context, token) =>
    {
        var response = context.HttpContext.Response;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await response.WriteAsync("Rate limit exceeded. Please retry later.", token);
            return;
        }

        // Only the concurrency limiter rejects without a retry hint: the server is busy, the client is not at fault.
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        response.Headers.RetryAfter = "10";
        await response.WriteAsync("The server is busy. Please retry later.", token);
    };

    // General page requests: 90/min per IP (covers Blazor Server HTML, enhanced navigation and the SignalR
    // negotiate/WebSocket requests of every circuit, so one page load costs several permits).
    AddPerIpPolicy("web-general", permitLimit: 90, queueLimit: 5);

    // Author detail pages render a large author sidebar; bound repeated crawls without
    // consuming the quota needed for the visitor's SignalR connection.
    AddPerIpPolicy(AuthorPagesPolicy, permitLimit: 20, queueLimit: 0);

    // RSS feed endpoints: stricter limit — bot-targeted content syndication.
    AddPerIpPolicy("web-rss", permitLimit: 20, queueLimit: 0);

    // MCP endpoint: 60/min per IP. A client session needs a handful of requests (initialize,
    // tools/list, tools/call), so this leaves room for normal use while stopping scrapers.
    AddPerIpPolicy("web-mcp", permitLimit: 60, queueLimit: 0);

    // Note: Blazor Server SignalR circuits (/_blazor) cannot be rate-limited via endpoint
    // metadata because they go through the Blazor hub middleware, not endpoint routing.
    // SignalR concurrency is instead bounded by the SignalR MaximumParallelInvocationsPerClient
    // setting and the App Service Plan's single-instance capacity (no autoscale on Basic B1).
});

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "techhub",
            Title = "Tech Hub",
            Version = typeof(LatestContentProvider).Assembly.GetName().Version?.ToString() ?? "1.0.0",
        };
        options.ServerInstructions =
            "Tech Hub curates Microsoft-focused developer content. Use get_latest_content to browse the newest news, blogs, " +
            "videos, community posts and roundups across all sections (each item once), or a get_latest_<section>_content tool " +
            "for a single section. Narrow results with days or since, contentType, tags and query instead of paging through everything; " +
            "contentType=roundups returns the weekly summaries; items only carry an excerpt, so always link users to an item's Tech Hub url " +
            "(it shows the summary and a button to the original article) and use get_roundup_content with a roundup's url to read its full text.";
    })
    .WithHttpTransport(transport =>
    {
        // Stateless: no sessions or server-to-client streams, so the server scales out without affinity.
        // It also leaves GET /mcp free for the McpInfo landing page.
        transport.Stateless = true;

        // Tools follow the configured sections, so they are resolved per request instead of via assembly scanning.
        transport.ConfigureSessionOptions = (httpContext, mcpOptions, _) =>
        {
            var catalog = httpContext.RequestServices.GetRequiredService<ContentToolCatalog>();
            mcpOptions.ToolCollection = [.. catalog.GetTools()];
            return Task.CompletedTask;
        };
    });

var app = builder.Build();

// Pre-load sections into cache at startup for flicker-free navigation
using (var scope = app.Services.CreateScope())
{
    var apiClient = scope.ServiceProvider.GetRequiredService<TechHubApiClient>();
    var sectionCache = scope.ServiceProvider.GetRequiredService<SectionCache>();
    var heroBannerCache = scope.ServiceProvider.GetRequiredService<HeroBannerCache>();

    try
    {
        var sections = await apiClient.GetAllSectionsAsync();
        sectionCache.Initialize(sections?.ToList() ?? []);
    }
    catch (HttpRequestException ex)
    {
        // Non-fatal: SectionCacheRefreshService will populate the cache once the API is ready
        var startupLog = scope.ServiceProvider.GetRequiredService<ILogger<SectionCache>>();
        startupLog.LogWarning(ex, "Failed to pre-load SectionCache at startup, will retry on next background refresh");
        sectionCache.Initialize([]);
    }
    catch (TaskCanceledException ex)
    {
        var startupLog = scope.ServiceProvider.GetRequiredService<ILogger<SectionCache>>();
        startupLog.LogWarning(ex, "Failed to pre-load SectionCache at startup (timeout), will retry on next background refresh");
        sectionCache.Initialize([]);
    }

    try
    {
        var heroBannerData = await apiClient.GetHeroBannerDataAsync();
        heroBannerCache.Initialize(heroBannerData);
    }
    catch (HttpRequestException ex)
    {
        // Non-fatal: banner won't show until the background service refreshes the cache
        var startupLog = scope.ServiceProvider.GetRequiredService<ILogger<HeroBannerCache>>();
        startupLog.LogWarning(ex, "Failed to pre-load HeroBannerCache at startup, will retry on next background refresh");
        heroBannerCache.Initialize(null);
    }
    catch (TaskCanceledException ex)
    {
        var startupLog = scope.ServiceProvider.GetRequiredService<ILogger<HeroBannerCache>>();
        startupLog.LogWarning(ex, "Failed to pre-load HeroBannerCache at startup (timeout), will retry on next background refresh");
        heroBannerCache.Initialize(null);
    }
    catch (JsonException ex)
    {
        var startupLog = scope.ServiceProvider.GetRequiredService<ILogger<HeroBannerCache>>();
        startupLog.LogWarning(ex, "Failed to deserialize HeroBannerCache data at startup, will retry on next background refresh");
        heroBannerCache.Initialize(null);
    }
}

// Trust X-Forwarded-Proto and X-Forwarded-For from the Azure App Service reverse proxy.
// Without this, ASP.NET Core sees the inner HTTP request and builds OIDC redirect URIs
// with http:// instead of https://, causing AADSTS50011 redirect URI mismatch errors.
// KnownIPNetworks/KnownProxies are cleared because Azure App Service proxies from
// internal IPs that are not in the default loopback-only trusted list.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

// Intercepts empty 4xx responses and re-executes through /not-found so browsers receive
// a full HTML page instead of an empty body (which Chrome reports as
// ERR_HTTP_RESPONSE_CODE_FAILURE). The original 4xx status code is preserved.
// Excluded for HEAD (which has no response body) and /_blazor: a 404 from a gone
// circuit must not be re-executed as an application error (would corrupt the OTel span name).
app.UseWhen(
    ctx => !HttpMethods.IsHead(ctx.Request.Method) &&
        !ctx.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));

// ── Security and protocol ─────────────────────────────────────────────────────
// All TLS/header-level security in one group, before any URL processing runs.
// Order within the group: HSTS and SecurityHeaders add response headers;
// HttpMethodFilter rejects disallowed methods; HttpsRedirection upgrades plain HTTP.
if (!app.Environment.IsDevelopment())
{
    // Tells browsers to always use HTTPS for this domain for the next year.
    app.UseHsts();
}

app.UseSecurityHeaders();
app.UseHttpMethodFilter();
// Runs before the rate limiter so rejected cross-origin MCP requests don't consume a client's quota.
app.UseMcpOriginValidation();
app.UseMcpStreamRequestRejection();
app.UseHttpsRedirection();

// ── URL correction (301 redirects) ───────────────────────────────────────────
app.UseSubdomainRedirects();
app.UseUrlNormalization();

// ── Static files ─────────────────────────────────────────────────────────────
// Short-circuits for CSS/JS/images before the request filter sees them.
app.UseStaticFilesCaching();
var contentTypeProvider = new FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".jxl"] = "image/jxl";
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = contentTypeProvider });

// ── Request filter ────────────────────────────────────────────────────────────
// Rejects scanner probes, unknown file extensions, and structurally invalid first segments.
// Dotted authors are validated after routing and rate limiting to protect the cache lookup.
app.UseWhen(
    ctx => !InvalidRouteSegmentMiddleware.IsDottedAuthorPath(ctx.Request.Path.Value),
    branch => branch.UseInvalidRouteSegmentFilter());

// ── HEAD request handling (must be immediately before UseRouting) ───────────────
// Extension-less HEAD requests (Blazor page routes) are short-circuited with 200 OK
// before Blazor SSR runs. SSR triggers an API call; when the API is slow, bots and
// crawlers disconnect after their timeout and generate 499s with ~23 s duration.
// File-extension HEAD requests (static assets, RSS) are rewritten to GET with
// Stream.Null to suppress the body — MapStaticAssets then serves correct headers.
// UseRouting() is placed explicitly after this middleware so endpoint selection sees
// GET rather than HEAD (MapRazorComponents only registers GET endpoints).
app.UseHeadRequestHandling();

// Explicit UseRouting() placement: must come AFTER the HEAD→GET rewrite so that
// endpoint selection (including HTTP-method matching) sees GET rather than HEAD.
// Without this, WebApplication auto-inserts UseRouting at the pipeline start,
// before the rewrite, causing all HEAD requests to return 405.
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseWhen(
    ctx => InvalidRouteSegmentMiddleware.IsDottedAuthorPath(ctx.Request.Path.Value),
    branch => branch.UseInvalidRouteSegmentFilter());
app.UseAdminTokenValidation();
app.UseAntiforgery();

// ── Section/collection validation ────────────────────────────────────────────
// Done in MainLayout.razor (runs before @Body renders, covers both HTTP requests
// and Blazor soft-navigation). No middleware needed here.

// MapStaticAssets for optimized static assets (fingerprinting, compression, ETags)
app.MapStaticAssets();

app.MapControllers();

// GET /mcp is not mapped by the (stateless) MCP server, so browsers fall through to the McpInfo landing page.
app.MapMcp("/mcp")
    .RequireRateLimiting("web-mcp");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireRateLimiting("web-general")
    .Add(endpoint =>
    {
        if (endpoint is RouteEndpointBuilder route &&
            string.Equals(route.RoutePattern.RawText, "/all/authors/{authorName}", StringComparison.OrdinalIgnoreCase))
        {
            endpoint.Metadata.Add(new EnableRateLimitingAttribute(AuthorPagesPolicy));
        }
    });

// RSS feed proxy endpoints - serve feeds from same domain as website
app.MapGet("/all/feed.xml", async (TechHubApiClient apiClient, CancellationToken ct) =>
{
    var xml = await apiClient.GetAllContentRssFeedAsync(ct);
    return Results.Content(xml, "application/rss+xml; charset=utf-8");
})
.WithName("GetAllContentRssFeed")
.WithSummary("RSS feed for all content")
.ExcludeFromDescription()
.RequireRateLimiting("web-rss");

app.MapSectionRssFeedEndpoints();

// Map Aspire default health check endpoints (/health and /alive)
app.MapDefaultEndpoints();

// Deployment version probe — returns the image tag and parsed deploy timestamp.
// Used by the deployment script to wait until the new version is live.
// Intentionally exposes only non-sensitive deployment metadata (tag + timestamp).
app.MapGet("/version", (IConfiguration config, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    var tag = config["DEPLOY_IMAGE_TAG"] ?? "unknown";
    DateTimeOffset? deployedAt = null;
    // Tags may be a bare timestamp ("yyyyMMddHHmmss", production)
    // or prefixed ("pr-42-yyyyMMddHHmmss", PR preview). Extract the
    // trailing 14 characters so both formats produce a parsed timestamp.
    var suffix = tag.Length >= 14 ? tag[^14..] : string.Empty;
    if (suffix.Length == 14
        && DateTimeOffset.TryParseExact(suffix, "yyyyMMddHHmmss",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed))
    {
        deployedAt = parsed;
    }

    return Results.Ok(new { tag, deployedAt });
})
.WithName("GetVersion")
.ExcludeFromDescription()
.AllowAnonymous();

// Sitemap proxy — fetches from API and serves from the canonical web domain
app.MapGet("/sitemap.xml", async (TechHubApiClient apiClient, CancellationToken ct) =>
{
    var xml = await apiClient.GetSitemapAsync(ct);
    return Results.Content(xml, "application/xml; charset=utf-8");
})
.WithName("GetSitemap")
.WithSummary("XML sitemap")
.ExcludeFromDescription();

// ─── Admin Logout Endpoint ────────────────────────────────────────────────────
// Microsoft.Identity.Web provides /MicrosoftIdentity/Account/SignIn and /SignOut
// built-in. We expose /admin/logout as a stable alias for the logout button.
// Signs out of OIDC first when registered (issues the end_session request to Azure AD), then
// clears the local cookie. The OIDC sign-out redirects to "/" on completion.
// Uses POST to prevent CSRF / prefetch-triggered logout (antiforgery validated).
app.MapPost("/admin/logout", async (HttpContext context, IAntiforgery antiforgery, IAuthenticationSchemeProvider schemes) =>
{
    // UseAntiforgery() only validates endpoints that carry antiforgery metadata, which this handler does not bind.
    try
    {
        await antiforgery.ValidateRequestAsync(context);
    }
    catch (AntiforgeryValidationException)
    {
        // A non-empty body keeps UseStatusCodePagesWithReExecute from re-executing the POST as /not-found (405).
        return Results.Text("Invalid antiforgery token.", statusCode: StatusCodes.Status400BadRequest);
    }

    var hasOidcScheme = await schemes.GetSchemeAsync(OpenIdConnectDefaults.AuthenticationScheme) is not null;
    if (hasOidcScheme)
    {
        // OIDC sign-out must happen first — it issues the end_session_endpoint redirect.
        await context.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme,
            new AuthenticationProperties { RedirectUri = "/" });
    }

    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    if (!hasOidcScheme)
    {
        return Results.LocalRedirect("/");
    }

    return Results.Empty;
})
.WithName("AdminLogout")
.ExcludeFromDescription();

await app.RunAsync();
