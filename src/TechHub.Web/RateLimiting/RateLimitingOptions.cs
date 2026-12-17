using System.ComponentModel.DataAnnotations;

namespace TechHub.Web.RateLimiting;

/// <summary>
/// Settings for the per-IP rate limiting, bound from the "RateLimiting" configuration section.
/// </summary>
internal sealed class RateLimitingOptions
{
    public const string ConfigurationKey = "RateLimiting";

    /// <summary>
    /// Shared secret that lets the E2E test suite skip the per-IP limits: every E2E browser shares one runner IP and
    /// would otherwise queue behind the limiter. Empty (the default) disables the bypass.
    /// </summary>
    public string E2EBypassToken { get; init; } = string.Empty;

    /// <summary>
    /// How many author pages may render at the same time across all clients. A distributed crawl spreads its requests
    /// over many IPs, so the per-IP limit never triggers while the renders add up in memory.
    /// </summary>
    [Range(1, 1000)]
    public int AuthorPageConcurrency { get; init; } = 4;

    /// <summary>How many author page requests wait for a free slot before further ones are answered with 503.</summary>
    [Range(0, 10000)]
    public int AuthorPageQueue { get; init; } = 16;

    /// <summary>
    /// How long an author page request may wait for a free render slot before it is answered with 503. Without a deadline
    /// a request at the back of the queue can outlast the client or proxy timeout during an API slowdown. Validated at
    /// startup because the wait is a timer, and timers reject very large values.
    /// </summary>
    [Range(1, 3600)]
    public int AuthorPageQueueTimeoutSeconds { get; init; } = 10;

    /// <summary>How long a dotted author name request waits for the shared author list before it is answered with 503.</summary>
    internal TimeSpan AuthorListWait => TimeSpan.FromSeconds(AuthorPageQueueTimeoutSeconds);
}
