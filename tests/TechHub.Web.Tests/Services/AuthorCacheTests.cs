using System.Globalization;
using FluentAssertions;
using Moq;
using TechHub.Core.Models;
using TechHub.Web.Services;

namespace TechHub.Web.Tests.Services;

public class AuthorCacheTests
{
    [Fact]
    public async Task GetAsync_ConcurrentMisses_FetchesOnlyOnce()
    {
        var response = new TaskCompletionSource<IReadOnlyList<AuthorSummary>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>())).Returns(response.Task);
        var cache = new AuthorCache(TimeProvider.System);

        var requests = Enumerable.Range(0, 20).Select(_ => cache.GetAsync(api.Object, CancellationToken.None)).ToArray();
        response.SetResult([new AuthorSummary { Name = "Alice", ItemCount = 1 }]);
        var results = await Task.WhenAll(requests);

        results.Should().OnlyContain(result => result.Single().Name == "Alice");
        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetAsync_FailedFetch_RetriesInsteadOfCachingFailure()
    {
        var api = new Mock<ITechHubApiClient>();
        api.SetupSequence(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API unavailable"))
            .ReturnsAsync([new AuthorSummary { Name = "Alice", ItemCount = 1 }]);
        var cache = new AuthorCache(TimeProvider.System);

        await FluentActions.Awaiting(() => cache.GetAsync(api.Object, CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
        var authors = await cache.GetAsync(api.Object, CancellationToken.None);

        authors.Should().ContainSingle().Which.Name.Should().Be("Alice");
        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetAsync_ConcurrentFailure_IsSharedAndLaterRequestRetries()
    {
        var response = new TaskCompletionSource<IReadOnlyList<AuthorSummary>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<ITechHubApiClient>();
        api.SetupSequence(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .Returns(response.Task)
            .ReturnsAsync([new AuthorSummary { Name = "Alice", ItemCount = 1 }]);
        var cache = new AuthorCache(TimeProvider.System);

        var requests = Enumerable.Range(0, 20).Select(_ => cache.GetAsync(api.Object, CancellationToken.None)).ToArray();
        response.SetException(new HttpRequestException("API unavailable"));

        foreach (var request in requests)
        {
            await FluentActions.Awaiting(() => request).Should().ThrowAsync<HttpRequestException>();
        }

        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Once);
        var authors = await cache.GetAsync(api.Object, CancellationToken.None);
        authors.Should().ContainSingle().Which.Name.Should().Be("Alice");
        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetAsync_CallerCancels_DoesNotCancelSharedFetch()
    {
        var response = new TaskCompletionSource<IReadOnlyList<AuthorSummary>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<ITechHubApiClient>();
        api.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>())).Returns(response.Task);
        var cache = new AuthorCache(TimeProvider.System);
        using var cancellation = new CancellationTokenSource();

        var cancelled = cache.GetAsync(api.Object, cancellation.Token);
        var waiting = cache.GetAsync(api.Object, CancellationToken.None);
        await cancellation.CancelAsync();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        response.SetResult([new AuthorSummary { Name = "Alice", ItemCount = 1 }]);

        (await waiting).Should().ContainSingle().Which.Name.Should().Be("Alice");
        api.Verify(x => x.GetAuthorsAsync(CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task Invalidate_DuringFetch_DoesNotCacheStaleResult()
    {
        var response = new TaskCompletionSource<IReadOnlyList<AuthorSummary>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<ITechHubApiClient>();
        api.SetupSequence(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                started.SetResult();
                return response.Task;
            })
            .ReturnsAsync([new AuthorSummary { Name = "Updated", ItemCount = 1 }]);
        var cache = new AuthorCache(TimeProvider.System);

        var staleRequest = cache.GetAsync(api.Object, CancellationToken.None);
        await started.Task;
        cache.Invalidate();
        var freshRequest = cache.GetAsync(api.Object, CancellationToken.None);
        response.SetResult([new AuthorSummary { Name = "Old", ItemCount = 1 }]);
        await staleRequest;
        var fresh = await freshRequest;
        var cached = await cache.GetAsync(api.Object, CancellationToken.None);

        fresh.Should().ContainSingle().Which.Name.Should().Be("Updated");
        cached.Should().ContainSingle().Which.Name.Should().Be("Updated");
        api.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetAsync_AfterExpiration_Refreshes()
    {
        var clock = new TestTimeProvider();
        var api = new Mock<ITechHubApiClient>();
        api.SetupSequence(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Old", ItemCount = 1 }])
            .ReturnsAsync([new AuthorSummary { Name = "Updated", ItemCount = 1 }]);
        var cache = new AuthorCache(clock);

        await cache.GetAsync(api.Object, CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(5);
        var authors = await cache.GetAsync(api.Object, CancellationToken.None);

        authors.Should().ContainSingle().Which.Name.Should().Be("Updated");
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
