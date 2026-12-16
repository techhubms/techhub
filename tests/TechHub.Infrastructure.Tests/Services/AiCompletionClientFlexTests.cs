using System.Net;
using System.Text.Json;
using Azure.Core;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TechHub.Core.Configuration;
using TechHub.Infrastructure.Services;

namespace TechHub.Infrastructure.Tests.Services;

/// <summary>
/// Tests for the Flex service tier handling and per-call usage logging of <see cref="AiCompletionClient"/>.
/// </summary>
public class AiCompletionClientFlexTests
{
    private const string FlexBody = """{"model":"gpt-6-luna","messages":[],"service_tier":"flex"}""";
    private const string StandardBody = """{"model":"gpt-5.2","messages":[]}""";
    private const string OkResponse = """{"choices":[]}""";

    private static AiCategorizationOptions FastOptions(
        TimeSpan? maxWait = null,
        bool fallback = true) => new()
        {
            Endpoint = "https://ai.example.com/",
            FlexMaxWait = maxWait ?? TimeSpan.FromMilliseconds(200),
            FlexMinRetryDelay = TimeSpan.FromMilliseconds(5),
            FlexMaxRetryDelay = TimeSpan.FromMilliseconds(20),
            FlexFallbackToDefaultTier = fallback
        };

    private static AiCompletionClient CreateClient(
        HttpMessageHandler handler,
        AiCategorizationOptions options,
        ILogger<AiCompletionClient>? logger = null,
        AiFlexCapacityTracker? tracker = null)
    {
        return new AiCompletionClient(
            new HttpClient(handler),
            Options.Create(options),
            logger ?? NullLogger<AiCompletionClient>.Instance,
            new StubTokenCredential(),
            tracker);
    }

    private static string RequestedTier(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("service_tier", out var tier) ? tier.GetString()! : "default";
    }

    [Fact]
    public async Task SendCompletionAsync_FlexRateLimitedThenSuccess_RetriesOnFlex()
    {
        // Arrange
        var bodies = new List<string>();
        var calls = 0;
        using var handler = new RecordingHandler(bodies, _ => ++calls < 3
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) });
        var client = CreateClient(handler, FastOptions());

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        result.IsRateLimited.Should().BeFalse();
        result.ResponseBody.Should().Be(OkResponse);
        bodies.Should().HaveCount(3);
        bodies.Should().OnlyContain(b => RequestedTier(b) == "flex");
    }

    [Fact]
    public async Task SendCompletionAsync_FlexRetryAfterBeyondMaxRetryDelay_IsNotShortened()
    {
        // Arrange: the server asks for 3s, longer than FlexMaxRetryDelay (20ms) and FlexMaxWait (200ms).
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, request =>
        {
            if (RequestedTier(request) != "flex")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) };
            }

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "3");
            return response;
        });
        var client = CreateClient(handler, FastOptions());

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert: waiting would exceed FlexMaxWait, so there is no second Flex attempt before the fallback.
        result.ResponseBody.Should().Be(OkResponse);
        bodies.Should().HaveCount(2);
        RequestedTier(bodies[0]).Should().Be("flex");
        RequestedTier(bodies[1]).Should().Be("default");
    }

    [Fact]
    public async Task SendCompletionAsync_FlexStaysRateLimited_FallsBackToStandardTier()
    {
        // Arrange
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, request =>
            RequestedTier(request) == "flex"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) });
        var client = CreateClient(handler, FastOptions(maxWait: TimeSpan.FromMilliseconds(40)));

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        result.ResponseBody.Should().Be(OkResponse);
        bodies.Should().HaveCountGreaterThan(1);
        RequestedTier(bodies[^1]).Should().Be("default");
        bodies.Take(bodies.Count - 1).Should().OnlyContain(b => RequestedTier(b) == "flex");
    }

    [Fact]
    public async Task SendCompletionAsync_FallbackKeepsTheRestOfTheRequestUnchanged()
    {
        // Arrange
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, request =>
            RequestedTier(request) == "flex"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) });
        var client = CreateClient(handler, FastOptions(maxWait: TimeSpan.FromMilliseconds(20)));

        // Act
        await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        using var doc = JsonDocument.Parse(bodies[^1]);
        doc.RootElement.GetProperty("model").GetString().Should().Be("gpt-6-luna");
        doc.RootElement.TryGetProperty("messages", out _).Should().BeTrue();
    }

    [Fact]
    public async Task SendCompletionAsync_FlexStaysRateLimitedWithoutFallback_ReturnsRateLimited()
    {
        // Arrange
        var bodies = new List<string>();
        var logger = new CapturingLogger();
        using var handler = new RecordingHandler(bodies, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var client = CreateClient(handler, FastOptions(maxWait: TimeSpan.FromMilliseconds(40), fallback: false), logger);

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        result.IsRateLimited.Should().BeTrue();
        bodies.Should().OnlyContain(b => RequestedTier(b) == "flex");
        logger.Messages.Should().ContainSingle(message => message.StartsWith("AI completion unavailable:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendCompletionAsync_StandardTierRateLimited_ReturnsImmediatelyWithoutRetry()
    {
        // Arrange
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var client = CreateClient(handler, FastOptions());

        // Act
        var result = await client.SendCompletionAsync(StandardBody, TestContext.Current.CancellationToken);

        // Assert
        result.IsRateLimited.Should().BeTrue();
        bodies.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SendCompletionAsync_RateLimit_OnlyReportsUnavailableWhenNoTierSucceeds(bool flex, bool standardSucceeds)
    {
        var logger = new CapturingLogger();
        using var handler = new RecordingHandler([], body =>
            RequestedTier(body) != "flex" && standardSucceeds
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) }
                : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var client = CreateClient(handler, FastOptions(maxWait: TimeSpan.Zero), logger);

        var result = await client.SendCompletionAsync(flex ? FlexBody : StandardBody, TestContext.Current.CancellationToken);

        result.IsRateLimited.Should().Be(!standardSucceeds);
        logger.Messages.Count(message => message.StartsWith("AI completion unavailable:", StringComparison.Ordinal))
            .Should().Be(standardSucceeds ? 0 : 1);
    }

    [Fact]
    public async Task SendCompletionAsync_FlexContentFilter_DoesNotRetry()
    {
        // Arrange
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"code":"content_filter","message":"blocked"}}""")
        });
        var client = CreateClient(handler, FastOptions());

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        result.ContentFilterMessage.Should().NotBeNull();
        bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task SendCompletionAsync_Success_LogsUsageAndServedTier()
    {
        // Arrange
        const string Response = """
            {
              "model": "gpt-6-luna-2026-09-22",
              "service_tier": "flex",
              "choices": [],
              "usage": {
                "prompt_tokens": 1000,
                "completion_tokens": 700,
                "prompt_tokens_details": { "cached_tokens": 640 },
                "completion_tokens_details": { "reasoning_tokens": 500 }
              }
            }
            """;
        var logger = new CapturingLogger();
        using var handler = new RecordingHandler([], _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response) });
        var client = CreateClient(handler, FastOptions(), logger);

        // Act
        await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert
        var message = logger.Messages.Should().ContainSingle(m => m.Contains("AI usage", StringComparison.Ordinal)).Subject;
        message.Should().Contain("gpt-6-luna");
        message.Should().Contain("flex");
        message.Should().Contain("1000");
        message.Should().Contain("640");
        message.Should().Contain("700");
        message.Should().Contain("500");
    }

    [Fact]
    public async Task SendCompletionAsync_SuccessWithoutUsage_DoesNotThrow()
    {
        // Arrange
        using var handler = new RecordingHandler([], _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") });
        var client = CreateClient(handler, FastOptions());

        // Act
        var result = await client.SendCompletionAsync(StandardBody, TestContext.Current.CancellationToken);

        // Assert
        result.ResponseBody.Should().Be("not json");
    }

    [Fact]
    public async Task SendCompletionAsync_FlexFellBackRecently_NextCallFallsBackWithoutWaiting()
    {
        // Arrange: one shared tracker, as in production (singleton)
        var bodies = new List<string>();
        using var handler = new RecordingHandler(bodies, request =>
            RequestedTier(request) == "flex"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) });
        var options = FastOptions(maxWait: TimeSpan.FromMilliseconds(100));
        var client = CreateClient(handler, options, tracker: new AiFlexCapacityTracker());
        await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);
        bodies.Clear();

        // Act
        var result = await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert: a single Flex probe, then the Standard tier
        result.ResponseBody.Should().Be(OkResponse);
        bodies.Should().HaveCount(2);
        RequestedTier(bodies[0]).Should().Be("flex");
        RequestedTier(bodies[1]).Should().Be("default");
    }

    [Fact]
    public async Task SendCompletionAsync_FlexServesAgainAfterFallback_WaitsFullWindowAgain()
    {
        // Arrange: Flex is unavailable for the first call only
        var bodies = new List<string>();
        var flexAvailable = false;
        using var handler = new RecordingHandler(bodies, request =>
            RequestedTier(request) == "flex" && !flexAvailable
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OkResponse) });
        var tracker = new AiFlexCapacityTracker();
        var client = CreateClient(handler, FastOptions(maxWait: TimeSpan.FromMilliseconds(40)), tracker: tracker);
        await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);
        tracker.IsUnavailable.Should().BeTrue();
        flexAvailable = true;

        // Act
        await client.SendCompletionAsync(FlexBody, TestContext.Current.CancellationToken);

        // Assert: the successful Flex call clears the unavailable state
        tracker.IsUnavailable.Should().BeFalse();
    }

    [Fact]
    public void FlexCapacityTracker_CooldownExpires()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var tracker = new AiFlexCapacityTracker(time);

        // Act
        tracker.MarkUnavailable(TimeSpan.FromMinutes(10));
        var during = tracker.IsUnavailable;
        time.Advance(TimeSpan.FromMinutes(11));

        // Assert
        during.Should().BeTrue();
        tracker.IsUnavailable.Should().BeFalse();
    }

    [Fact]
    public void FlexCapacityTracker_ZeroCooldown_DisablesTracking()
    {
        // Arrange
        var tracker = new AiFlexCapacityTracker();

        // Act
        tracker.MarkUnavailable(TimeSpan.Zero);

        // Assert
        tracker.IsUnavailable.Should().BeFalse();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies;
        private readonly Func<string, HttpResponseMessage> _responder;

        public RecordingHandler(List<string> bodies, Func<string, HttpResponseMessage> responder)
        {
            _bodies = bodies;
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            _bodies.Add(body);
            return _responder(body);
        }
    }

    private sealed class StubTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(new AccessToken("test-token", DateTimeOffset.MaxValue));
    }

    private sealed class CapturingLogger : ILogger<AiCompletionClient>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
