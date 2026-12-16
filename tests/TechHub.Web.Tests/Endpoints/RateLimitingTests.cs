using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TechHub.Core.Models;
using TechHub.Web.Services;

namespace TechHub.Web.Tests.Endpoints;

/// <summary>
/// Tests for the per-IP rate limiting configured in Program.cs: web-general (90/min), web-rss (20/min) and
/// web-mcp (60/min). Loopback clients are exempt in Development only, so a spoofed
/// <c>X-Forwarded-For: 127.0.0.1</c> cannot bypass the limit in Production.
/// Each test uses its own client IP (via <c>X-Forwarded-For</c>) so limiter partitions never overlap.
/// </summary>
public class RateLimitingTests(DevelopmentWebFixture development, ProductionWebFixture production)
    : IClassFixture<DevelopmentWebFixture>, IClassFixture<ProductionWebFixture>
{
    private const string RssPath = "/all/feed.xml";
    private const string McpPath = "/mcp";
    private const int RssLimit = 20;
    private const int McpLimit = 60;
    private const int AuthorLimit = 20;

    // ── web-rss ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task RssFeed_WithinLimit_ServesAllRequests()
    {
        // Arrange
        using var client = development.CreateClient("198.51.100.10");

        // Act
        var statuses = await GetRepeatedlyAsync(client, RssPath, RssLimit);

        // Assert
        statuses.Should().OnlyContain(s => s == HttpStatusCode.OK);
    }

    [Fact]
    public async Task RssFeed_OverLimit_ReturnsTooManyRequestsWithRetryAfterAndMessage()
    {
        // Arrange
        using var client = development.CreateClient("198.51.100.11");
        await GetRepeatedlyAsync(client, RssPath, RssLimit);

        // Act
        using var response = await client.GetAsync(RssPath, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        body.Should().Be("Rate limit exceeded. Please retry later.");
        response.Headers.RetryAfter.Should().NotBeNull();
        response.Headers.RetryAfter!.Delta.Should().NotBeNull();
        response.Headers.RetryAfter.Delta!.Value.TotalSeconds.Should().BeInRange(0, 60);
    }

    [Fact]
    public async Task RssFeed_OneIpExhausted_OtherIpsAreUnaffected()
    {
        // Arrange
        using var heavyClient = development.CreateClient("198.51.100.12");
        await GetRepeatedlyAsync(heavyClient, RssPath, RssLimit + 1);
        using var otherClient = development.CreateClient("198.51.100.13");

        // Act
        using var heavyResponse = await heavyClient.GetAsync(RssPath, TestContext.Current.CancellationToken);
        using var otherResponse = await otherClient.GetAsync(RssPath, TestContext.Current.CancellationToken);

        // Assert
        heavyResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        otherResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RssFeed_ExhaustedLimit_StillAllowsNonRateLimitedEndpoints()
    {
        // Arrange
        using var client = development.CreateClient("198.51.100.14");
        await GetRepeatedlyAsync(client, RssPath, RssLimit + 1);

        // Act
        using var response = await client.GetAsync("/version", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the deployment probe is not behind a rate-limit policy");
    }

    // ── Loopback exemption ──────────────────────────────────────────────────

    [Fact]
    public async Task RssFeed_DevelopmentLoopbackClient_IsExemptFromRateLimit()
    {
        // Arrange
        using var client = development.CreateClient("127.0.0.1");

        // Act
        var statuses = await GetRepeatedlyAsync(client, RssPath, RssLimit + 10);

        // Assert
        statuses.Should().NotContain(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task RssFeed_DevelopmentNonLoopbackClient_IsStillRateLimited()
    {
        // Arrange
        using var client = development.CreateClient("203.0.113.20");

        // Act
        var statuses = await GetRepeatedlyAsync(client, RssPath, RssLimit + 1);

        // Assert
        statuses.Take(RssLimit).Should().OnlyContain(s => s == HttpStatusCode.OK);
        statuses[RssLimit].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task RssFeed_ProductionSpoofedLoopbackForwardedFor_IsStillRateLimited(string spoofedAddress)
    {
        // Arrange
        using var client = production.CreateClient(spoofedAddress);

        // Act
        var statuses = await GetRepeatedlyAsync(client, RssPath, RssLimit + 1);

        // Assert
        statuses.Take(RssLimit).Should().OnlyContain(s => s == HttpStatusCode.OK);
        statuses[RssLimit].Should().Be(HttpStatusCode.TooManyRequests, "loopback is only exempt in Development");
    }

    [Fact]
    public async Task RssFeed_ProductionRegularClient_IsRateLimitedAfterTwentyRequests()
    {
        // Arrange
        using var client = production.CreateClient("203.0.113.21");

        // Act
        var statuses = await GetRepeatedlyAsync(client, RssPath, RssLimit + 1);

        // Assert
        statuses.Take(RssLimit).Should().OnlyContain(s => s == HttpStatusCode.OK);
        statuses[RssLimit].Should().Be(HttpStatusCode.TooManyRequests);
    }

    // ── web-mcp ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Mcp_OverSixtyRequestsPerMinute_ReturnsTooManyRequests()
    {
        // Arrange
        using var client = development.CreateClient("203.0.113.30");

        // Act
        var statuses = await PostRepeatedlyAsync(client, McpPath, McpLimit + 1);

        // Assert
        statuses.Take(McpLimit).Should().NotContain(HttpStatusCode.TooManyRequests);
        statuses[McpLimit].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Mcp_ProductionSpoofedLoopbackForwardedFor_IsStillRateLimited()
    {
        // Arrange
        using var client = production.CreateClient("127.0.0.1");

        // Act
        var statuses = await PostRepeatedlyAsync(client, McpPath, McpLimit + 1);

        // Assert
        statuses[McpLimit].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Mcp_ExhaustedLimit_DoesNotConsumeRssQuotaOfSameIp()
    {
        // Arrange
        using var client = development.CreateClient("203.0.113.31");
        await PostRepeatedlyAsync(client, McpPath, McpLimit + 1);

        // Act
        using var response = await client.GetAsync(RssPath, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK, "each policy keeps its own per-IP counter");
    }

    [Fact]
    public async Task AuthorPages_OverLimit_AreRejectedWithoutAffectingOtherPages()
    {
        using var client = production.CreateClient("203.0.113.51");

        var statuses = await GetRepeatedlyAsync(client, "/all/authors/Test", AuthorLimit);
        using var rejected = await client.GetAsync("/ALL/AUTHORS/Another", TestContext.Current.CancellationToken);
        using var otherPage = await client.GetAsync("/about", TestContext.Current.CancellationToken);

        statuses.Should().NotContain(HttpStatusCode.TooManyRequests);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter.Should().NotBeNull();
        otherPage.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AuthorPages_ExhaustedLimit_DoesNotAffectAnotherIp()
    {
        using var heavyClient = production.CreateClient("203.0.113.52");
        using var otherClient = production.CreateClient("203.0.113.53");
        await GetRepeatedlyAsync(heavyClient, "/all/authors/Test", AuthorLimit + 1);

        using var response = await otherClient.GetAsync("/all/authors/Test", TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task DottedAuthor_ExhaustedLimit_DoesNotLoadAuthors(string method)
    {
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = ".NET Team", ItemCount = 1 }]);
        api.Setup(x => x.GetAuthorItemsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectionItemsResponse([], 0));
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await using var factory = new TechHubWebFactory("Production");
        await using var configured = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        using var client = configured.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        configured.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.55");
        using var knownRequest = new HttpRequestMessage(new HttpMethod(method), "/all/authors/.NET%20Team");
        using var known = await client.SendAsync(knownRequest, TestContext.Current.CancellationToken);
        using var unknownRequest = new HttpRequestMessage(new HttpMethod(method), "/all/authors/Missing.name");
        using var unknown = await client.SendAsync(unknownRequest, TestContext.Current.CancellationToken);
        known.StatusCode.Should().Be(HttpStatusCode.OK);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        client.DefaultRequestHeaders.Remove("X-Forwarded-For");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.54");
        await GetRepeatedlyAsync(client, "/all/authors/Test", AuthorLimit);
        configured.Services.GetRequiredService<AuthorCache>().Invalidate();
        api.Invocations.Clear();

        using var request = new HttpRequestMessage(new HttpMethod(method), "/all/authors/.NET%20Team");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Never);
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "response was {0}", response);
    }

    // ── Author page concurrency ─────────────────────────────────────────────

    [Fact]
    public async Task AuthorPages_OverConcurrencyLimit_AreShedWithServiceUnavailableUntilSlotsFree()
    {
        // Arrange: the author list request blocks, so every admitted author page render stays in flight.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = new TechHubWebFactory("Production", async (request, ct) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/authors")
            {
                await gate.Task.WaitAsync(ct);
            }
        });
        factory.SetConfig("RateLimiting:AuthorPageConcurrency", "2");
        factory.SetConfig("RateLimiting:AuthorPageQueue", "1");
        var clients = Enumerable.Range(1, 5).Select(i => CreateClient(factory, $"203.0.113.{100 + i}")).ToList();

        // Without a valid section the layout answers 404 before the author page renders and reaches the blocked call.
        factory.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        try
        {
            // Act: five different IPs ask for an author page at once; two renders run, one waits, two are shed.
            var requests = clients
                .Select(client => client.GetAsync("/all/authors/Test", TestContext.Current.CancellationToken))
                .ToList();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (requests.Count(r => r.IsCompleted) < 2)
            {
                await Task.Delay(20, timeout.Token);
            }

            using var otherPage = await clients[0].GetAsync("/about", TestContext.Current.CancellationToken);
            var shed = requests.Where(r => r.IsCompleted).Select(r => r.Result).ToList();
            gate.SetResult();
            var finished = await Task.WhenAll(requests);

            // Assert
            shed.Should().HaveCount(2).And.OnlyContain(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
            shed.Should().OnlyContain(r => r.Headers.RetryAfter != null);
            finished.Count(r => r.StatusCode == HttpStatusCode.ServiceUnavailable).Should().Be(2, "the admitted and queued renders are not shed");
            otherPage.StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable, "only author pages are limited");
        }
        finally
        {
            gate.TrySetResult();
            clients.ForEach(c => c.Dispose());
        }
    }

    private static HttpClient CreateClient(TechHubWebFactory factory, string forwardedFor)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return client;
    }

    // ── Policy wiring ───────────────────────────────────────────────────────

    [Fact]
    public void Endpoints_RazorPages_UseWebGeneralPolicy()
    {
        // Act
        var policies = PoliciesFor("/about");

        // Assert
        policies.Should().NotBeEmpty();
        policies.Should().OnlyContain(p => p == "web-general");
    }

    [Fact]
    public void Endpoints_AuthorDetail_UsesAuthorPolicy()
    {
        PoliciesFor("/all/authors/{authorName}").Should().Equal("web-authors");
        PoliciesFor("/all/authors").Should().Equal("web-general");
    }

    [Fact]
    public void Endpoints_BlazorHub_UsesWebGeneralPolicy()
    {
        // Act
        var policies = PoliciesFor("/_blazor");

        // Assert
        policies.Should().NotBeEmpty("the interactive server hub is mapped by MapRazorComponents");
        policies.Should().OnlyContain(p => p == "web-general", "every circuit costs a negotiate request and a WebSocket upgrade");
    }

    [Fact]
    public void Endpoints_AllContentRssFeed_UsesWebRssPolicy()
    {
        // Act
        var policies = PoliciesFor(RssPath);

        // Assert
        policies.Should().Equal("web-rss");
    }

    [Fact]
    public void Endpoints_VersionProbe_HasNoRateLimitPolicy()
    {
        // Act
        var policies = PoliciesFor("/version");

        // Assert
        policies.Should().Equal((string?)null);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private List<string?> PoliciesFor(string routePattern)
    {
        var dataSource = development.Services.GetRequiredService<EndpointDataSource>();
        return dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => string.Equals(e.RoutePattern.RawText, routePattern, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName)
            .ToList();
    }

    private static async Task<List<HttpStatusCode>> GetRepeatedlyAsync(HttpClient client, string path, int count)
    {
        var statuses = new List<HttpStatusCode>(count);
        for (var i = 0; i < count; i++)
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }

    private static async Task<List<HttpStatusCode>> PostRepeatedlyAsync(HttpClient client, string path, int count)
    {
        var statuses = new List<HttpStatusCode>(count);
        for (var i = 0; i < count; i++)
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(path, content, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }
}
