using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TechHub.Core.Models;
using TechHub.Web.Middleware;
using TechHub.Web.Services;

namespace TechHub.Web.Tests.Middleware;

/// <summary>
/// Tests for InvalidRouteSegmentMiddleware.
///
/// The middleware enforces two layers of rejection:
///   1. File-extension requests: only known static asset paths (js/, css/, images/, etc.) pass through;
///      everything else with a file extension is immediately rejected with 404.
///   2. Extension-less paths: scanner/attacker probe segments (wp-admin, actuator, etc.) and
///      structurally invalid first segments (digits, percent-encoding, etc.) → 404.
/// </summary>
public class InvalidRouteSegmentMiddlewareTests
{
    [Theory]
    // Digits at start of segment
    [InlineData("/123abc")]
    [InlineData("/2024-something")]
    // Underscores or special chars
    [InlineData("/bad_segment")]
    [InlineData("/bad%20segment")]
    public async Task InvalidFirstSegment_Returns404(string path)
    {
        // Arrange
        var (middleware, context, nextCalled) = CreateMiddleware(path: path);

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        nextCalled().Should().BeFalse("middleware should not call next for invalid segments");
    }

    [Theory]
    // WordPress probes
    [InlineData("/wp-admin")]
    [InlineData("/wp-admin/admin.php")]
    [InlineData("/wp-admin/setup-config.php")]
    [InlineData("/wp-content/themes/twenty/style.css")]
    [InlineData("/wp-includes/functions.php")]
    [InlineData("/wp-login.php")]
    // WordPress XML-RPC
    [InlineData("/xmlrpc.php")]
    // PHP admin panels
    [InlineData("/phpmyadmin")]
    [InlineData("/phpmyadmin/index.php")]
    // CGI / Spring Boot
    [InlineData("/cgi-bin/test.cgi")]
    [InlineData("/actuator")]
    [InlineData("/actuator/health")]
    // Script extensions
    [InlineData("/setup.php")]
    [InlineData("/config.asp")]
    [InlineData("/install.aspx")]
    // Config / credential files
    [InlineData("/.env")]
    [InlineData("/.htaccess")]
    [InlineData("/server/.htpasswd")]
    // Backup files
    [InlineData("/backup.sql")]
    [InlineData("/database.bak")]
    // Archives
    [InlineData("/site.zip")]
    [InlineData("/export.tar.gz")]
    // Keys / certs
    [InlineData("/private.key")]
    [InlineData("/cert.pem")]
    // Source map files (never published to production; browser devtools / scanners only)
    [InlineData("/js/bundle.js.map")]
    [InlineData("/css/styles.css.map")]
    // Generic application probes
    [InlineData("/app")]
    [InlineData("/app/dashboard")]
    [InlineData("/login")]
    [InlineData("/login/callback")]
    [InlineData("/ip")]
    // Common static-asset / build-output directories
    [InlineData("/assets")]
    [InlineData("/assets/images/logo.png")]
    [InlineData("/static")]
    [InlineData("/media")]
    [InlineData("/dist")]
    [InlineData("/vendor")]
    // Common backend / config directories
    [InlineData("/backend")]
    [InlineData("/config")]
    [InlineData("/config/database.yml")]
    // Unknown file extensions at the root — not in the static asset whitelist
    [InlineData("/config.json")]
    [InlineData("/secrets.json")]
    // .xml that is NOT a feed or sitemap
    [InlineData("/wp-content/plugins/foo.xml")]
    [InlineData("/random.xml")]
    [InlineData("/some/evil.xml")]
    public async Task ProbeRequest_Returns404_WithoutCallingNext(string path)
    {
        // Arrange
        var (middleware, context, nextCalled) = CreateMiddleware(path: path);

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        nextCalled().Should().BeFalse("probe requests must be rejected without touching downstream middleware");
    }

    /// <summary>
    /// Smoke test: the middleware wrapper delegates to ProbeDetector.
    /// Full probe-detection logic is covered by TechHub.Core.Tests.Security.ProbeDetectorTests.
    /// </summary>
    [Theory]
    [InlineData("/wp-admin", true)]
    [InlineData("/all/feed.xml", false)]
    public void IsProbeRequest_DelegatesToProbeDetector(string path, bool expected)
    {
        InvalidRouteSegmentMiddleware.IsProbeRequest(path).Should().Be(expected);
    }

    [Theory]
    [InlineData("/github-copilot")]
    [InlineData("/GitHub-Copilot")]
    [InlineData("/AI")]
    [InlineData("/github-copilot/features")]
    [InlineData("/github-copilot/features/some-article")]
    [InlineData("/all")]
    [InlineData("/all/roundups/weekly-ai-and-tech-news-roundup-2026-03-16")]
    [InlineData("/not-found")]
    [InlineData("/about")]
    [InlineData("/ai")]
    [InlineData("/")]
    // Admin paths — must not be blocked by probe keyword detection
    [InlineData("/admin/login")]
    // Blazor internals: _-prefixed paths must always pass through
    [InlineData("/_blazor")]
    [InlineData("/_blazor/negotiate")]
    [InlineData("/_framework/blazor.server.js")]
    [InlineData("/_content/some-lib/styles.css")]
    // Unknown section — structurally valid, caught downstream
    [InlineData("/fake-section")]
    // Known static asset paths pass through after whitelist check
    [InlineData("/TechHub.Web.fwv5rmn5un.styles.css")]
    [InlineData("/css/cards.kh78ex0xwt.css")]
    [InlineData("/js/nav-helpers.fmmqw6nflr.js")]
    // RSS and sitemap .xml endpoints (allowed through the .xml probe exception)
    [InlineData("/github-copilot/feed.xml")]
    [InlineData("/all/feed.xml")]
    [InlineData("/all/roundups/feed.xml")]
    [InlineData("/sitemap.xml")]
    public async Task ValidSegment_Or_StaticFile_PassesThrough(string path)
    {
        // Arrange
        var (middleware, context, nextCalled) = CreateMiddleware(path: path);

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        nextCalled().Should().BeTrue("middleware should call next for valid segments");
        context.Response.StatusCode.Should().NotBe(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ValidPath_PreservesQueryString()
    {
        // Arrange — query string must not affect pass-through behaviour
        var (middleware, context, nextCalled) = CreateMiddleware(
            path: "/github-copilot/features",
            queryString: "?tags=copilot");

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        nextCalled().Should().BeTrue();
    }

    [Theory]
    [InlineData("/all/authors/.NET Team", true)]
    [InlineData("/all/authors/Unknown.php", false)]
    [InlineData("/all/authors/.env", false)]
    [InlineData("/all/authors/feed.xml", false)]
    [InlineData("/all/authors/.NET Team/extra.php", false)]
    public async Task DottedAuthorPath_OnlyKnownAuthorsPassThrough(string path, bool expected)
    {
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = ".NET Team", ItemCount = 1 }]);
        var services = new ServiceCollection()
            .AddSingleton(api.Object)
            .AddSingleton(new AuthorCache(TimeProvider.System));
        using var provider = services.BuildServiceProvider();
        var (middleware, context, nextCalled) = CreateMiddleware(path);
        context.RequestServices = provider;

        await middleware.InvokeAsync(context);

        nextCalled().Should().Be(expected);
        if (!expected)
        {
            context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        }
    }

    private static (InvalidRouteSegmentMiddleware middleware, HttpContext context, Func<bool> nextCalled) CreateMiddleware(
        string path = "/",
        string? queryString = null)
    {
        var wasCalled = false;
        RequestDelegate next = _ =>
        {
            wasCalled = true;
            return Task.CompletedTask;
        };

        var middleware = new InvalidRouteSegmentMiddleware(next);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (queryString != null)
        {
            context.Request.QueryString = new QueryString(queryString);
        }

        return (middleware, context, () => wasCalled);
    }
}
