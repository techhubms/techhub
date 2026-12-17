using Microsoft.Extensions.Options;

namespace TechHub.Web.RateLimiting;

/// <summary>
/// Caps how many author pages render at the same time across all clients. A distributed crawl asks for author pages
/// from many IPs, so the per-IP policy never triggers while the large HTML responses add up in memory.
/// Waiting requests queue in arrival order. The queue is bounded in both count and time, and a request that times out
/// or whose client disconnects leaves the queue immediately, so stalled renders cannot make cancelled waiters pile up.
/// </summary>
internal sealed class AuthorRenderLimiter
{
    /// <summary>Name of the per-IP rate limit policy of the author detail route, which also marks the route for this limiter.</summary>
    public const string PolicyName = "web-authors";

    private readonly object _gate = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private readonly int _queueLimit;
    private readonly TimeSpan _queueTimeout;
    private int _freeSlots;

    public AuthorRenderLimiter(IOptions<AuthorPageLimitsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _freeSlots = Math.Max(1, options.Value.AuthorPageConcurrency);
        _queueLimit = Math.Max(0, options.Value.AuthorPageQueue);
        _queueTimeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.AuthorPageQueueTimeoutSeconds));
    }

    /// <summary>Number of requests waiting for a render slot.</summary>
    internal int WaitingCount
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    /// <summary>Number of render slots nobody holds or waits for.</summary>
    internal int FreeSlotCount
    {
        get
        {
            lock (_gate)
            {
                return _freeSlots;
            }
        }
    }

    /// <summary>
    /// Waits for a render slot and returns a lease that gives it back when disposed. Returns <c>null</c> when the queue is
    /// full or no slot became free within the queue timeout. Cancelling <paramref name="cancellationToken"/> (the client
    /// left) throws.
    /// </summary>
    public async ValueTask<IDisposable?> AcquireAsync(CancellationToken cancellationToken)
    {
        // A client that is already gone must not claim a free slot.
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource waiter;
        LinkedListNode<TaskCompletionSource> node;
        lock (_gate)
        {
            if (_freeSlots > 0)
            {
                _freeSlots--;
                return new Lease(this);
            }

            if (_waiters.Count >= _queueLimit)
            {
                return null;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast(waiter);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_queueTimeout);
        try
        {
            await waiter.Task.WaitAsync(deadline.Token);
            return new Lease(this);
        }
        catch (OperationCanceledException)
        {
            bool slotHandedOver;
            lock (_gate)
            {
                // Leave the queue right away, unless a slot was handed over at the same moment.
                slotHandedOver = waiter.Task.IsCompleted;
                if (!slotHandedOver)
                {
                    _waiters.Remove(node);
                }
            }

            if (slotHandedOver)
            {
                // The wait was already cancelled or timed out, so pass the slot on instead of rendering for this request.
                Release();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            // The slot goes straight to the oldest waiter; it is only free again when nobody waits.
            if (_waiters.First is { } oldest)
            {
                _waiters.RemoveFirst();
                oldest.Value.SetResult();
                return;
            }

            _freeSlots++;
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly AuthorRenderLimiter _limiter;
        private int _released;

        public Lease(AuthorRenderLimiter limiter)
        {
            _limiter = limiter;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _limiter.Release();
            }
        }
    }
}
