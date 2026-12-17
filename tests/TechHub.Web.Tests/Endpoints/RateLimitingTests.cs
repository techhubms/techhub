using System.Collections.Concurrent;
using System.Diagnostics;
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
        // Arrange: every author page render pauses at its item fetch until the test releases it.
        using var recorder = new ShedTagRecorder();
        using var renderStarted = new SemaphoreSlim(0);
        using var renderRelease = new SemaphoreSlim(0);
        var startedRenders = 0;
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Test", ItemCount = 1 }]);
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        api.Setup(x => x.GetAuthorItemsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int? _, int? _, CancellationToken ct) =>
            {
                Interlocked.Increment(ref startedRenders);
                renderStarted.Release();
                await renderRelease.WaitAsync(ct);
                return new CollectionItemsResponse([], 0);
            });
        await using var baseFactory = new TechHubWebFactory("Production");
        baseFactory.SetConfig("RateLimiting:AuthorPageConcurrency", "2");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueue", "1");
        // Longer than the test deadline, so only immediate queue-full rejections can produce the two 503s
        baseFactory.SetConfig("RateLimiting:AuthorPageQueueTimeoutSeconds", "60");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        factory.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            // Act: five different IPs ask for an author page at once. Two renders start, one waits and two are shed.
            var requests = Enumerable.Range(1, 5)
                .Select(i => GetAuthorPageAsync(factory, $"203.0.113.{100 + i}", timeout.Token))
                .ToList();
            await renderStarted.WaitAsync(timeout.Token);
            await renderStarted.WaitAsync(timeout.Token);
            while (requests.Count(r => r.IsCompleted) < 2)
            {
                await Task.Delay(20, timeout.Token);
            }

            var rendersWhileFull = Volatile.Read(ref startedRenders);
            var otherPage = await GetAuthorPageAsync(factory, "203.0.113.120", timeout.Token, "/about");
            renderRelease.Release();
            await renderStarted.WaitAsync(timeout.Token);
            var rendersAfterRelease = Volatile.Read(ref startedRenders);
            renderRelease.Release(2);
            var results = await Task.WhenAll(requests);

            // Assert
            rendersWhileFull.Should().Be(2, "the third request has to wait for a free slot");
            rendersAfterRelease.Should().Be(3, "the queued request starts when a render finishes");
            otherPage.Status.Should().Be(HttpStatusCode.OK, "only author pages are limited while every render slot is busy");
            results.Count(r => r.Status == HttpStatusCode.OK).Should().Be(3);
            var shed = results.Where(r => r.Status == HttpStatusCode.ServiceUnavailable).ToList();
            shed.Should().HaveCount(2).And.OnlyContain(r => r.RetryAfter == TimeSpan.FromSeconds(10));
            (await recorder.CountTaggedAsync(2)).Should().Be(2, "render limiter rejections are tagged so the failed requests alert ignores them");
        }
        finally
        {
            renderRelease.Release(5);
        }
    }

    [Fact]
    public async Task AuthorPages_ClientOverPerIpLimit_GetsTooManyRequestsEvenWhenAllRenderSlotsAreBusy()
    {
        // Arrange: one render slot, no queue, and a render that stays in flight once blocking is switched on.
        var blockRenders = false;
        using var renderStarted = new SemaphoreSlim(0);
        using var renderRelease = new SemaphoreSlim(0);
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Test", ItemCount = 1 }]);
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        api.Setup(x => x.GetAuthorItemsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int? _, int? _, CancellationToken ct) =>
            {
                if (Volatile.Read(ref blockRenders))
                {
                    renderStarted.Release();
                    await renderRelease.WaitAsync(ct);
                }

                return new CollectionItemsResponse([], 0);
            });
        await using var baseFactory = new TechHubWebFactory("Production");
        baseFactory.SetConfig("RateLimiting:AuthorPageConcurrency", "1");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueue", "0");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        factory.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        for (var i = 0; i < AuthorLimit; i++)
        {
            await GetAuthorPageAsync(factory, "203.0.113.111", timeout.Token);
        }

        try
        {
            // Act: another client takes the only render slot, then the client that used up its quota asks again.
            Volatile.Write(ref blockRenders, true);
            var holdingSlot = GetAuthorPageAsync(factory, "203.0.113.112", timeout.Token);
            await renderStarted.WaitAsync(timeout.Token);
            var overQuota = await GetAuthorPageAsync(factory, "203.0.113.111", timeout.Token);
            var withinQuota = await GetAuthorPageAsync(factory, "203.0.113.113", timeout.Token);
            renderRelease.Release();
            var held = await holdingSlot;

            // Assert
            overQuota.Status.Should().Be(HttpStatusCode.TooManyRequests, "the per-IP limit is checked before a render slot");
            withinQuota.Status.Should().Be(HttpStatusCode.ServiceUnavailable, "no render slot is free for a client within its quota");
            held.Status.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            renderRelease.Release(5);
        }
    }

    [Fact]
    public async Task AuthorPages_WaitingLongerThanQueueTimeout_AreShedWithServiceUnavailable()
    {
        // Arrange: one render slot that stays busy and room in the queue, but only a one second wait for a slot.
        using var renderStarted = new SemaphoreSlim(0);
        using var renderRelease = new SemaphoreSlim(0);
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Test", ItemCount = 1 }]);
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        api.Setup(x => x.GetAuthorItemsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int? _, int? _, CancellationToken ct) =>
            {
                renderStarted.Release();
                await renderRelease.WaitAsync(ct);
                return new CollectionItemsResponse([], 0);
            });
        await using var baseFactory = new TechHubWebFactory("Production");
        baseFactory.SetConfig("RateLimiting:AuthorPageConcurrency", "1");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueue", "5");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueueTimeoutSeconds", "2");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        factory.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            // Act: the first request holds the slot, the second waits in the queue until the deadline passes.
            var holdingSlot = GetAuthorPageAsync(factory, "203.0.113.121", timeout.Token);
            await renderStarted.WaitAsync(timeout.Token);
            var stopwatch = Stopwatch.StartNew();
            var waiting = await GetAuthorPageAsync(factory, "203.0.113.122", timeout.Token);
            stopwatch.Stop();
            renderRelease.Release();
            var held = await holdingSlot;

            // Assert
            waiting.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
            waiting.RetryAfter.Should().Be(TimeSpan.FromSeconds(10));
            stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1800), "the request waits for a slot until the queue timeout");
            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "the configured timeout applies instead of the ten second default");
            held.Status.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            renderRelease.Release(5);
        }
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task DottedAuthor_ColdAuthorListNotLoadedInTime_IsShedWithServiceUnavailable(string method)
    {
        // Arrange: the author list never arrives, so the dotted-name check cannot decide within the one second wait.
        using var release = new SemaphoreSlim(0);
        using var recorder = new ShedTagRecorder();
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken _) =>
            {
                await release.WaitAsync(CancellationToken.None);
                return (IReadOnlyList<AuthorSummary>?)[new AuthorSummary { Name = ".NET Team", ItemCount = 1 }];
            });
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await using var baseFactory = new TechHubWebFactory("Production");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueueTimeoutSeconds", "1");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.130");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            // Act
            using var request = new HttpRequestMessage(new HttpMethod(method), "/all/authors/.NET%20Team");
            var stopwatch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, timeout.Token);
            stopwatch.Stop();

            // Assert
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(10));
            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "the wait is bounded by the configured timeout");
            (await recorder.CountTaggedAsync(1)).Should().Be(0, "a 503 caused by a slow author list is a real failure for the failed requests alert");
        }
        finally
        {
            release.Release();
        }
    }

    [Fact]
    public async Task DottedAuthor_SharedAuthorListFetchFails_IsNotReportedAsBusy()
    {
        // Arrange: the shared author list fetch fails with a cancellation of its own (for example an HTTP client timeout).
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TaskCanceledException("The API call timed out."));
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await using var baseFactory = new TechHubWebFactory("Production");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.131");

        // Act
        using var response = await client.GetAsync("/all/authors/.NET%20Team", TestContext.Current.CancellationToken);

        // Assert
        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Once, "the dotted-name check fetched the author list");
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, "the failure reaches the error handler instead of being reported as busy");
    }

    [Fact]
    public async Task AuthorPages_ClientDisconnectsDuringRender_CancelsTheItemFetchAndLetsTheQueuedRequestRender()
    {
        // Arrange: one render slot and one queue place; renders pause at their item fetch and honour its cancellation token.
        using var renderStarted = new SemaphoreSlim(0);
        using var renderRelease = new SemaphoreSlim(0);
        var cancelledFetches = 0;
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Test", ItemCount = 1 }]);
        api.Setup(x => x.GetFeatureTogglesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        api.Setup(x => x.GetAuthorItemsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int? _, int? _, CancellationToken ct) =>
            {
                renderStarted.Release();
                try
                {
                    await renderRelease.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref cancelledFetches);
                    throw;
                }

                return new CollectionItemsResponse([], 0);
            });
        await using var baseFactory = new TechHubWebFactory("Production");
        baseFactory.SetConfig("RateLimiting:AuthorPageConcurrency", "1");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueue", "1");
        baseFactory.SetConfig("RateLimiting:AuthorPageQueueTimeoutSeconds", "60");
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => api.Object)));
        factory.Services.GetRequiredService<SectionCache>().Initialize([
            new Section("all", "All", "All content", "/all", "All",
                [new Collection("authors", "Authors", "/all/authors", "Authors", "Authors")])
        ]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        try
        {
            // Act: the first client holds the slot, a second one waits in the queue, then the first client disconnects.
            var leaving = GetAuthorPageAsync(factory, "203.0.113.141", disconnect.Token);
            await renderStarted.WaitAsync(timeout.Token);
            var queued = GetAuthorPageAsync(factory, "203.0.113.142", timeout.Token);
            await disconnect.CancelAsync();
            await renderStarted.WaitAsync(timeout.Token);
            var leavingOutcome = await Record.ExceptionAsync(() => leaving);
            renderRelease.Release();
            var queuedResult = await queued;

            // Assert
            leavingOutcome.Should().BeAssignableTo<OperationCanceledException>();
            cancelledFetches.Should().Be(1, "the disconnect reached the item fetch of the first render");
            queuedResult.Status.Should().Be(HttpStatusCode.OK, "the queued request rendered after the disconnected one gave its slot back");
        }
        finally
        {
            renderRelease.Release(5);
        }
    }

    [Fact]
    public void Startup_AuthorPageQueueTimeoutTooLargeForATimer_FailsFast()
    {
        // Arrange: a CancelAfter deadline of this many seconds is not allowed by the runtime.
        using var factory = new TechHubWebFactory("Production");
        factory.SetConfig("RateLimiting:AuthorPageQueueTimeoutSeconds", "4294968");

        // Act
        var act = () =>
        {
            using var client = factory.CreateClient();
        };

        // Assert
        var failure = act.Should().Throw<Exception>().Which;
        failure.ToString().Should().Contain("AuthorPageQueueTimeoutSeconds");
    }

    private sealed class ShedTagRecorder : IDisposable
    {
        private readonly ConcurrentBag<string?> _tags = [];
        private readonly ActivityListener _listener;

        public ShedTagRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => _tags.Add(activity.GetTagItem("techhub.load_shed") as string)
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>Request activities stop shortly after the response is sent, so wait for them before counting.</summary>
        public async Task<int> CountTaggedAsync(int expected)
        {
            for (var i = 0; i < 50 && _tags.Count(t => t == "author-render") < expected; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            return _tags.Count(t => t == "author-render");
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task<(HttpStatusCode Status, TimeSpan? RetryAfter)> GetAuthorPageAsync(
        WebApplicationFactory<Program> factory, string forwardedFor, CancellationToken cancellationToken, string path = "/all/authors/Test")
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.GetAsync(path, cancellationToken);
        return (response.StatusCode, response.Headers.RetryAfter?.Delta);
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
