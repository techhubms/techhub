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

    public AuthorRenderLimiter(IOptions<RateLimitingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Max(1, options.Value.AuthorPageConcurrency),
            QueueLimit = Math.Max(0, options.Value.AuthorPageQueue),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }

    /// <summary>Waits for a render slot. The returned lease is not acquired when the render queue is full.</summary>
    public ValueTask<RateLimitLease> AcquireAsync(CancellationToken cancellationToken) =>
        _limiter.AcquireAsync(1, cancellationToken);

    public void Dispose() => _limiter.Dispose();
}
