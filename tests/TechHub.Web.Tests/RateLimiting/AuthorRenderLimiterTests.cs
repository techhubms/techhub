using FluentAssertions;
using Microsoft.Extensions.Options;
using TechHub.Web.RateLimiting;

namespace TechHub.Web.Tests.RateLimiting;

public class AuthorRenderLimiterTests
{
    private static AuthorRenderLimiter CreateLimiter(int concurrency, int queue, int timeoutSeconds = 60) =>
        new(Options.Create(new AuthorPageLimitsOptions
        {
            AuthorPageConcurrency = concurrency,
            AuthorPageQueue = queue,
            AuthorPageQueueTimeoutSeconds = timeoutSeconds
        }));

    [Fact]
    public async Task AcquireAsync_QueueFull_ReturnsNullWithoutWaiting()
    {
        // Arrange
        var limiter = CreateLimiter(concurrency: 1, queue: 1);
        using var held = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        var waiting = limiter.AcquireAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var overflow = await limiter.AcquireAsync(TestContext.Current.CancellationToken);

        // Assert
        overflow.Should().BeNull();
        limiter.WaitingCount.Should().Be(1);
        held!.Dispose();
        (await waiting)!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_ClientDisconnectsWhileWaiting_LeavesTheQueueAtOnce()
    {
        // Arrange: every slot is stalled, so nothing releases and cleans up the queue.
        var limiter = CreateLimiter(concurrency: 1, queue: 2);
        using var held = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        using var disconnect = new CancellationTokenSource();
        var waiting = limiter.AcquireAsync(disconnect.Token).AsTask();
        limiter.WaitingCount.Should().Be(1);

        // Act
        await disconnect.CancelAsync();
        var act = async () => await waiting;

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        limiter.WaitingCount.Should().Be(0, "a cancelled waiter must not stay in the queue until a slot is released");
        var next = limiter.AcquireAsync(TestContext.Current.CancellationToken).AsTask();
        limiter.WaitingCount.Should().Be(1, "the freed queue place can be used again");
        held!.Dispose();
        (await next)!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_NoSlotWithinTimeout_ReturnsNullAndLeavesTheQueue()
    {
        // Arrange
        var limiter = CreateLimiter(concurrency: 1, queue: 1, timeoutSeconds: 1);
        using var held = await limiter.AcquireAsync(TestContext.Current.CancellationToken);

        // Act
        var timedOut = await limiter.AcquireAsync(TestContext.Current.CancellationToken);

        // Assert
        timedOut.Should().BeNull();
        limiter.WaitingCount.Should().Be(0);
    }

    [Fact]
    public async Task Release_HandsTheSlotToTheOldestWaiterFirst()
    {
        // Arrange
        var limiter = CreateLimiter(concurrency: 1, queue: 3);
        var held = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        var first = limiter.AcquireAsync(TestContext.Current.CancellationToken).AsTask();
        var second = limiter.AcquireAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        held!.Dispose();
        var firstLease = await first;

        // Assert
        second.IsCompleted.Should().BeFalse("only one slot is free and the older waiter gets it");
        firstLease!.Dispose();
        (await second)!.Dispose();
        limiter.WaitingCount.Should().Be(0);
    }

    [Fact]
    public async Task AcquireAsync_ClientAlreadyDisconnected_DoesNotTakeAFreeSlot()
    {
        // Arrange
        var limiter = CreateLimiter(concurrency: 1, queue: 0);
        using var disconnected = new CancellationTokenSource();
        await disconnected.CancelAsync();

        // Act
        var act = async () => await limiter.AcquireAsync(disconnected.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        using var next = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        next.Should().NotBeNull("the only slot is still free");
    }

    [Fact]
    public async Task AcquireAsync_CancelRacesWithSlotHandoff_NeverLosesOrDuplicatesASlot()
    {
        // Arrange: many rounds in which the waiter's cancellation and the holder's release happen at the same moment.
        for (var round = 0; round < 500; round++)
        {
            var limiter = CreateLimiter(concurrency: 1, queue: 1);
            var held = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
            using var cancel = new CancellationTokenSource();
            var waiting = limiter.AcquireAsync(cancel.Token).AsTask();
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceller = Task.Run(async () =>
            {
                await go.Task.WaitAsync(TestContext.Current.CancellationToken);
                cancel.Cancel();
            }, TestContext.Current.CancellationToken);
            var releaser = Task.Run(async () =>
            {
                await go.Task.WaitAsync(TestContext.Current.CancellationToken);
                held!.Dispose();
            }, TestContext.Current.CancellationToken);

            // Act
            go.SetResult();
            await Task.WhenAll(canceller, releaser);
            var outcome = await Record.ExceptionAsync(async () => (await waiting)?.Dispose());

            // Assert: whichever side won, nobody keeps the slot and nobody stays queued.
            outcome.Should().Match<Exception?>(e => e == null || e is OperationCanceledException);
            limiter.WaitingCount.Should().Be(0);
            limiter.FreeSlotCount.Should().Be(1, $"round {round} must give the slot back exactly once");
        }
    }

    [Fact]
    public async Task Dispose_CalledTwice_ReleasesTheSlotOnlyOnce()
    {
        // Arrange
        var limiter = CreateLimiter(concurrency: 1, queue: 0);
        var lease = await limiter.AcquireAsync(TestContext.Current.CancellationToken);

        // Act
        lease!.Dispose();
        lease.Dispose();

        // Assert: one slot exists, so a second concurrent acquire is rejected.
        using var first = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        var second = await limiter.AcquireAsync(TestContext.Current.CancellationToken);
        first.Should().NotBeNull();
        second.Should().BeNull();
    }
}
