using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace TechHub.Web.RateLimiting;

/// <summary>
/// Limits for author page renders, bound from the same "RateLimiting" configuration section as
/// <see cref="RateLimitingOptions"/> and validated at startup. They live apart from the per-IP settings so that an invalid
/// value can only stop the app from starting; it can never break the per-request reads of the E2E bypass token.
/// The values are read once (<c>IOptions</c>), so a configuration reload does not change them.
/// </summary>
internal sealed class AuthorPageLimitsOptions
{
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
    /// a request at the back of the queue can outlast the client or proxy timeout during an API slowdown. Range checked
    /// because the wait is a timer, and timers reject very large values.
    /// </summary>
    [Range(1, 3600)]
    public int AuthorPageQueueTimeoutSeconds { get; init; } = 10;

    /// <summary>How long a dotted author name request waits for the shared author list before it is answered with 503.</summary>
    internal TimeSpan AuthorListWait => TimeSpan.FromSeconds(AuthorPageQueueTimeoutSeconds);

    /// <summary>
    /// Reads and validates the limits once. This deliberately avoids the options monitor: it subscribes to configuration
    /// reloads and would validate again on every reload, throwing on the reload thread for a bad value even though
    /// the limits in use never change.
    /// </summary>
    public static IOptions<AuthorPageLimitsOptions> Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var limits = configuration.GetSection(RateLimitingOptions.ConfigurationKey).Get<AuthorPageLimitsOptions>()
            ?? new AuthorPageLimitsOptions();
        Validator.ValidateObject(limits, new ValidationContext(limits), validateAllProperties: true);
        return Options.Create(limits);
    }
}
