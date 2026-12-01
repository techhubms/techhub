using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using TechHub.Core.Models.Admin;
using TechHub.E2E.Tests.Helpers;
using TechHub.Web.Services;

namespace TechHub.E2E.Tests.Web;

public class AdminDashboardFilterTests : PlaywrightTestBase
{
    public AdminDashboardFilterTests(PlaywrightCollectionFixture fixture) : base(fixture) { }

    [Fact]
    public async Task Dashboard_FiltersAndClearsHistory_KeepsHiddenRunningJobCancellable()
    {
        // Arrange
        await using var factory = new AdminDashboardWebFactory();
        factory.UseKestrel(0);
        factory.StartServer();
        var addresses = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        await Page.GotoAndWaitForBlazorAsync($"{addresses!.Addresses.Single()}/admin");
        var rows = Page.Locator("tbody tr");
        await Assertions.Expect(rows).ToHaveCountAsync(5);

        // Act
        await Page.Locator("#jobStatusFilter").SelectOptionAsync("failed");
        await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"[?&]status=failed"));
        await Assertions.Expect(rows).ToHaveCountAsync(3);
        await Page.Locator("#jobTypeFilter").SelectOptionAsync("timeline-backfill");
        await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"[?&]type=timeline-backfill"));
        await Assertions.Expect(rows).ToHaveCountAsync(2);
        await Page.Locator("#jobTriggerFilter").SelectOptionAsync("manual");
        await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"^(?=.*[?&]status=failed(?:&|$))(?=.*[?&]type=timeline-backfill(?:&|$))(?=.*[?&]trigger=manual(?:&|$)).*"));

        // Assert
        await Assertions.Expect(rows).ToHaveCountAsync(1);
        await Assertions.Expect(rows).ToContainTextAsync(["101"]);
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Cancel Running" })).ToBeVisibleAsync();

        // Act — restore the unfiltered history.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Clear filters" }).ClickAsync();

        // Assert
        await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"/admin$"));
        await Assertions.Expect(rows).ToHaveCountAsync(5);
        await Assertions.Expect(Page.Locator("#jobStatusFilter")).ToHaveValueAsync("");
        await Assertions.Expect(Page.Locator("#jobTypeFilter")).ToHaveValueAsync("");
        await Assertions.Expect(Page.Locator("#jobTriggerFilter")).ToHaveValueAsync("");
    }

    private sealed class AdminDashboardWebFactory : WebApplicationFactory<TechHubApiClient>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("AppSettings:SkipFileLogging", "true");
            builder.UseSetting("AzureAd:ClientId", string.Empty);
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<TechHubApiClient>().ConfigurePrimaryHttpMessageHandler(() => new AdminApiHandler());
                services.AddHttpClient<ApiHealthCheck>().ConfigurePrimaryHttpMessageHandler(() => new AdminApiHandler());
                services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = "TestAdmin";
                        options.DefaultChallengeScheme = "TestAdmin";
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAdminHandler>("TestAdmin", _ => { });
            });
        }

    }

    private sealed class AdminApiHandler : HttpMessageHandler
    {
        private readonly ContentProcessingJob[] _jobs =
        [
            Job(101, "failed", "timeline-backfill", "manual"),
            Job(102, "running", "content-processing", "scheduled"),
            Job(103, "failed", "roundup-generation", "manual"),
            Job(104, "failed", "timeline-backfill", "scheduled"),
            Job(105, "completed", "timeline-backfill", "manual")
        ];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.RequestUri?.AbsolutePath == "/api/admin/processing/jobs")
            {
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                var status = query.TryGetValue("status", out var statusValue) ? statusValue.ToString() : "";
                var type = query.TryGetValue("jobType", out var typeValue) ? typeValue.ToString() : "";
                var trigger = query.TryGetValue("triggerType", out var triggerValue) ? triggerValue.ToString() : "";
                var jobs = _jobs.Where(j =>
                    (status.Length == 0 || j.Status == status) &&
                    (type.Length == 0 || j.JobType == type) &&
                    (trigger.Length == 0 || j.TriggerType == trigger)).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(jobs) });
            }

            if (request.RequestUri?.AbsolutePath is "/api/sections" or "/api/feature-toggles")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static ContentProcessingJob Job(long id, string status, string type, string trigger) => new()
        {
            Id = id,
            StartedAt = DateTimeOffset.UtcNow,
            Status = status,
            JobType = type,
            TriggerType = trigger
        };
    }

    private sealed class TestAdminHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAdminHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Test admin")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
