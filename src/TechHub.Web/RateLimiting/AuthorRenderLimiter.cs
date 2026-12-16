using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace TechHub.Web.RateLimiting;

/// <summary>
/// Caps how many author pages render at the same time across all clients. A distributed crawl asks for author pages
/// from many IPs, so the per-IP policy never triggers while the large HTML responses add up in memory.
/// </summary>
internal sealed class AuthorRenderLimiter : IDisposable
{
    /// <summary>Name of the per-IP rate limit policy of the author detail route, which also marks the route for this limiter.</summary>
    public const string PolicyName = "web-authors";

    private readonly ConcurrencyLimiter _limiter;
    private readonly TimeSpan _queueTimeout;

    public AuthorRenderLimiter(IOptions<RateLimitingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _queueTimeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.AuthorPageQueueTimeoutSeconds));
        _limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Max(1, options.Value.AuthorPageConcurrency),
            QueueLimit = Math.Max(0, options.Value.AuthorPageQueue),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }

    /// <summary>
    /// Waits for a render slot. The returned lease is not acquired when the render queue is full or no slot became free
    /// within the queue timeout. Cancelling <paramref name="cancellationToken"/> (the client left) throws.
    /// </summary>
    public async ValueTask<RateLimitLease> AcquireAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_queueTimeout);
        try
        {
            return await _limiter.AcquireAsync(1, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FailedLease.Instance;
        }
    }

    public void Dispose() => _limiter.Dispose();

    private sealed class FailedLease : RateLimitLease
    {
        public static FailedLease Instance { get; } = new();

        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}
