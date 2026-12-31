using System.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Npgsql;
using Polly;
using TechHub.Api.Authorization;
using TechHub.Api.Endpoints;
using TechHub.Api.HealthChecks;
using TechHub.Api.Middleware;
using TechHub.Api.Services;
using TechHub.Api.Telemetry;
using TechHub.Core.Configuration;
using TechHub.Core.Interfaces;
using TechHub.Core.Logging;
using TechHub.Infrastructure.Data;
using TechHub.Infrastructure.Repositories;
using TechHub.Infrastructure.Services;
using TechHub.Infrastructure.Services.ContentProcessing;
using TechHub.Infrastructure.Services.Newsletter;
using TechHub.Infrastructure.Services.RoundupGeneration;
using TechHub.ServiceDefaults;
var builder = WebApplication.CreateBuilder(args);

// Add Aspire service defaults (OpenTelemetry, service discovery, resilience, health checks)
// SuppressIfCallerNotRecorded drops the calls made for crawler page views, which the Web frontend does not record either.
builder.AddServiceDefaults(additionalResponseEnricher: ApiTelemetryFilters.SuppressIfCallerNotRecorded);

// Register startup state tracking service as singleton
builder.Services.AddSingleton<StartupStateService>();

// Add custom health check that waits for startup operations to complete
builder.Services.AddHealthChecks()
    .AddCheck<StartupHealthCheck>("startup", tags: new[] { "ready" })
    .AddCheck<DatabaseHealthCheck>("database", tags: new[] { "ready" });

// Log environment during startup for verification
using (var loggerFactory = LoggerFactory.Create(b => b.AddConsole()))
{
    var logger = loggerFactory.CreateLogger("Startup");
    logger.LogInformation("🚀 TechHub.Api starting in {Environment} environment", builder.Environment.EnvironmentName);
}

// Configure file logging
// Skipped in production (AppSettings:SkipFileLogging = true) — containers log to stdout/stderr.
var skipFileLogging = builder.Configuration.GetValue<bool>("AppSettings:SkipFileLogging");
if (!skipFileLogging)
{
    // Use TECHHUB_TMP if set (devcontainer), otherwise the system temp directory
    var tmpDir = Environment.GetEnvironmentVariable("TECHHUB_TMP") ?? Path.GetTempPath();
    var logPath = Path.Combine(tmpDir, "logs", $"api-{builder.Environment.EnvironmentName.ToLowerInvariant()}.log");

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

// Add services to the container
builder.Services.AddOpenApi();

// Add Swagger/OpenAPI support
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "Tech Hub API",
        Version = "v1",
        Description = "API for Tech Hub content and sections"
    });
});

// Add memory caching
builder.Services.AddMemoryCache();

builder.Services.Configure<AppSettings>(builder.Configuration.GetSection("AppSettings"));
builder.Services.Configure<TagCloudOptions>(builder.Configuration.GetSection("AppSettings:TagCloud"));
builder.Services.Configure<ApiOptions>(builder.Configuration.GetSection("AppSettings:Api"));
builder.Services.Configure<RssOptions>(builder.Configuration.GetSection("AppSettings:Rss"));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection("Database"));
builder.Services.Configure<ContentOptions>(builder.Configuration.GetSection("AppSettings:Content"));

// Register database connection and repository (PostgreSQL only)
var connectionString = builder.Configuration["Database:ConnectionString"]
    ?? throw new InvalidOperationException("Database:ConnectionString is required. Configure it in appsettings.json.");

// When running with a managed identity (e.g. PR preview containers that use a per-PR
// user-assigned identity), acquire PostgreSQL access tokens via DefaultAzureCredential
// instead of a password. Set Database:UseEntraAuth=true to opt in.
var useEntraAuth = builder.Configuration.GetValue<bool>("Database:UseEntraAuth");

// Register NpgsqlDataSource as singleton — it manages the connection pool internally.
// All connections are acquired from this pool via OpenConnection/OpenConnectionAsync.
// DI owns the lifetime and disposes the data source on application shutdown.
builder.Services.AddSingleton(_ => NpgsqlDataSourceFactory.Create(connectionString, useEntraAuth));

builder.Services.AddSingleton<ISqlDialect, PostgresDialect>();
builder.Services.AddSingleton<IDbConnectionFactory>(sp =>
    new PostgresConnectionFactory(sp.GetRequiredService<NpgsqlDataSource>()));
// The scoped connection is created closed. Dapper opens it for a statement (with the request's cancellation
// token) and returns it to the pool afterwards; transactions open it explicitly. Cache hits and single-flight
// waiters therefore never hold a pooled connection, and a cancelled request stops waiting on a full pool.
builder.Services.AddScoped<IDbConnection>(sp =>
    sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
builder.Services.AddTransient<IContentRepository, ContentRepository>();
builder.Services.AddTransient<IGhcFeatureRepository, GhcFeatureRepository>();
builder.Services.AddScoped<ISearchQueryCorrector, SearchQueryCorrector>();
builder.Services.AddSingleton(TimeProvider.System);

// Register singleton services - none currently

// Register transient services
builder.Services.AddTransient<IMarkdownService, MarkdownService>();
builder.Services.AddTransient<IRssService, RssService>();
builder.Services.AddTransient<IMigrationRunner, MigrationRunner>();

// RSS feed config repository (database-backed)
builder.Services.AddScoped<IRssFeedConfigRepository, RssFeedConfigRepository>();
builder.Services.AddScoped<IProductRepository, ProductRepository>();
builder.Services.AddScoped<IProductFeatureRepository, ProductFeatureRepository>();

// Custom page data repository (database-backed)
builder.Services.AddScoped<ICustomPageDataRepository, CustomPageDataRepository>();

// Background job settings repository (database-backed)
builder.Services.AddScoped<IBackgroundJobSettingRepository, BackgroundJobSettingRepository>();

// Feature toggles repository (database-backed)
builder.Services.AddScoped<IFeatureToggleRepository, FeatureToggleRepository>();

// ─── Content Processing Pipeline ─────────────────────────────────────────────
// Configure content processing options (fails at startup if BrowserUserAgent is missing)
builder.Services.AddOptionsWithValidateOnStart<ContentProcessorOptions>()
    .Bind(builder.Configuration.GetSection(ContentProcessorOptions.SectionName))
    .Validate(o => !string.IsNullOrWhiteSpace(o.BrowserUserAgent),
        "ContentProcessor:BrowserUserAgent must be configured. Set it in appsettings.json or Key Vault.");
builder.Services.Configure<AiCategorizationOptions>(
    builder.Configuration.GetSection(AiCategorizationOptions.SectionName));

// Repository for job tracking (scoped — reuses the scoped IDbConnection)
builder.Services.AddScoped<IContentProcessingJobRepository, ContentProcessingJobRepository>();

// Repository for processed URL tracking (scoped — reuses the scoped IDbConnection)
builder.Services.AddScoped<IProcessedUrlRepository, ProcessedUrlRepository>();

// Typed HTTP clients for external API communication with Polly resilience
builder.Services.AddHttpClient<IRssFeedClient, RssFeedClient>()
    // SSRF protection: feed URLs are admin/third-party supplied, so only public addresses may be contacted
    .ConfigurePrimaryHttpMessageHandler(() => PublicEndpointHandler.Create())
    .ConfigureHttpClient(client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (compatible; TechHub-ContentProcessor/1.0; +https://tech.hub.ms)");
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "application/rss+xml,application/atom+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.Timeout = TimeSpan.FromSeconds(90);
    })
    .AddStandardResilienceHandler(options =>
    {
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(90);
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(90);
        options.Retry.MaxRetryAttempts = 2;
        options.Retry.Delay = TimeSpan.FromSeconds(3);
        options.Retry.BackoffType = DelayBackoffType.Exponential;
    });

builder.Services.AddHttpClient<IArticleFetchClient, ArticleFetchClient>()
    // Auto-redirect is disabled so ArticleFetchClient can follow HTTPS→HTTP downgrade redirects itself
    // (e.g. www.mindbyte.nl → http://mindbyte.nl). Each hop still goes through the public-only connect guard.
    .ConfigurePrimaryHttpMessageHandler(() => PublicEndpointHandler.Create(allowAutoRedirect: false))
    .ConfigureHttpClient((sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<ContentProcessorOptions>>().Value;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.BrowserUserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.Timeout = TimeSpan.FromSeconds(60);
    })
    .AddStandardResilienceHandler(options =>
    {
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(20);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
        options.Retry.MaxRetryAttempts = 2;
        options.Retry.Delay = TimeSpan.FromSeconds(2);
        options.Retry.BackoffType = DelayBackoffType.Exponential;
    });

builder.Services.AddHttpClient<IYouTubeTagClient, YouTubeTagClient>()
    .ConfigurePrimaryHttpMessageHandler(() => PublicEndpointHandler.Create())
    .ConfigureHttpClient((sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<ContentProcessorOptions>>().Value;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.BrowserUserAgent);
        client.Timeout = TimeSpan.FromSeconds(30);
    })
    .AddStandardResilienceHandler(options =>
    {
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
        options.Retry.MaxRetryAttempts = 2;
        options.Retry.Delay = TimeSpan.FromSeconds(1);
        options.Retry.BackoffType = DelayBackoffType.Exponential;
    });

builder.Services.AddSingleton<AiFlexCapacityTracker>();
builder.Services.AddHttpClient<IAiCompletionClient, AiCompletionClient>()
    .ConfigureHttpClient(client =>
    {
        // Flex requests can queue for minutes before they are served, so the HTTP timeout is generous.
        client.Timeout = TimeSpan.FromMinutes(15);
    })
    .AddStandardResilienceHandler(options =>
    {
        // No Polly-level retries — AiCategorizationService handles retries with rate limit awareness
        options.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(15);
        options.AttemptTimeout.Timeout = TimeSpan.FromMinutes(15);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromMinutes(30);
        // Capacity limits must not open the circuit and block Flex retries or Standard-tier fallback.
        var shouldHandle = options.CircuitBreaker.ShouldHandle;
        options.CircuitBreaker.ShouldHandle = args =>
            args.Outcome.Result?.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                ? ValueTask.FromResult(false)
                : shouldHandle(args);
        options.Retry.MaxRetryAttempts = 1;
        options.Retry.ShouldHandle = _ => ValueTask.FromResult(false);
    });

// Processing services (depend on typed clients above, not on HttpClient directly)
builder.Services.AddTransient<IRssFeedIngestionService, RssFeedIngestionService>();
builder.Services.AddTransient<IArticleContentService, ArticleContentService>();
builder.Services.AddTransient<IYouTubeTagService, YouTubeTagService>();
builder.Services.AddTransient<IAiCategorizationService, AiCategorizationService>();

// Admin services
builder.Services.AddTransient<DatabaseStatisticsService>();

// Content review repository — scoped (reuses the scoped IDbConnection)
builder.Services.AddScoped<IContentReviewRepository, ContentReviewRepository>();

// Content fixer service — scoped (reuses the scoped IDbConnection)
builder.Services.AddScoped<IContentFixerService, ContentFixerService>();

// Scoped orchestrator — creates its own scope per call to run in IHostedService
builder.Services.AddScoped<ContentProcessingService>();

// Background service — singleton, schedules processing runs
builder.Services.AddSingleton<ContentProcessingBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ContentProcessingBackgroundService>());

// Content item write repository (scoped — reuses the scoped IDbConnection)
builder.Services.AddScoped<IContentItemWriteRepository, ContentItemWriteRepository>();
builder.Services.AddScoped<ITimelineEventRepository, TimelineEventRepository>();
builder.Services.AddScoped<ITimelineBackfillService, TimelineBackfillService>();

// Content fixer background service — manual trigger only, no periodic schedule
builder.Services.AddSingleton<ContentFixerBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ContentFixerBackgroundService>());
builder.Services.AddSingleton<TimelineBackfillBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TimelineBackfillBackgroundService>());

// ─── Roundup Generator Pipeline ──────────────────────────────────────────────
builder.Services.Configure<RoundupGeneratorOptions>(
    builder.Configuration.GetSection(RoundupGeneratorOptions.SectionName));
builder.Services.Configure<NewsletterOptions>(
    builder.Configuration.GetSection(NewsletterOptions.SectionName));
builder.Services.AddScoped<ISectionRoundupRepository, SectionRoundupRepository>();
builder.Services.AddScoped<INewsletterSubscriberRepository, NewsletterSubscriberRepository>();
builder.Services.AddSingleton<NewsletterTemplateProvider>();
builder.Services.AddScoped<INewsletterService, NewsletterService>();
builder.Services.AddAcsEmailClient();
builder.Services.AddScoped<IEmailSender, AcsEmailSender>();
builder.Services.AddRoundupGeneration();
builder.Services.AddSingleton<RoundupGeneratorBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoundupGeneratorBackgroundService>());
builder.Services.AddSingleton<NewsletterBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NewsletterBackgroundService>());

// Register startup background service that runs migrations and content sync
// after Kestrel starts, so health endpoints are reachable during startup
builder.Services.AddHostedService<StartupBackgroundService>();

// Add CORS
builder.Services.AddCors(options =>
{
    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
        ?? ["https://localhost:5003"];

    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials());
});

// ─── Admin Authentication (Azure AD JWT Bearer) ─────────────────────────────
// When AzureAd:ClientId is configured, admin endpoints require a valid bearer token
// issued by Azure AD (forwarded by the Web front-end). When not configured, the AdminOnly policy
// allows all requests outside Production (local dev/tests) and denies all requests in Production.
var azureAdClientId = builder.Configuration["AzureAd:ClientId"];
if (string.IsNullOrEmpty(azureAdClientId) && builder.Environment.IsProduction())
{
    using var authLoggerFactory = LoggerFactory.Create(b => b.AddConsole());
    authLoggerFactory.CreateLogger("Startup").LogError(
        "AzureAd:ClientId is not configured in Production - all admin endpoints are denied");
}

if (!string.IsNullOrEmpty(azureAdClientId))
{
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
}
else
{
    // Without a concrete scheme a denied AdminOnly request would throw from ChallengeAsync instead of returning 401
    builder.Services.AddAuthentication(DenyAllAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DenyAllAuthenticationHandler>(DenyAllAuthenticationHandler.SchemeName, _ => { });
}

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AdminAuthorization.PolicyName, policy =>
        AdminAuthorization.Configure(policy, azureAdClientId, builder.Environment));
});

var app = builder.Build();

// Global exception handler (must be first)
app.UseMiddleware<ExceptionHandlerMiddleware>();

// Enable Swagger in Development environment
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Tech Hub API v1");
        options.RoutePrefix = "swagger";
    });
}

// Trust X-Forwarded-For from the Azure App Service reverse proxy so logs and telemetry
// record the real client IP rather than the proxy/NAT address.
// KnownIPNetworks/KnownProxies are cleared because the proxy IPs are internal and dynamic.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

app.UseHttpsRedirection();
app.UseCors();

// The API is only reachable from the Web layer (which rate-limits real clients), so it has
// no rate limiting of its own: all traffic arrives from the Web app's single IP.
app.UseAuthentication();
app.UseAuthorization();

// Map API endpoints. The root group's filter wraps every endpoint group below.
var api = app.MapGroup(string.Empty).WithRejectedRequestLogging();
api.MapContentEndpoints();
api.MapCustomPagesEndpoints();
api.MapRssEndpoints();
api.MapSitemapEndpoints();
api.MapAuthorEndpoints();
api.MapGhcFeaturesEndpoints();
api.MapTimelineEndpoints();
api.MapFeatureToggleEndpoints();
api.MapAdminEndpoints();
api.MapNewsletterEndpoints();

// App Service "Always On" pings GET / every ~5 minutes to keep the app warm; without a mapped
// route this 404s and gets counted as a failed request by the failed-requests alert.
app.MapGet("/", () => Results.Ok())
    .ExcludeFromDescription();

// Map Aspire default health check endpoints (/health and /alive)
app.MapDefaultEndpoints();

await app.RunAsync();
