using System.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;

namespace TechHub.Web.RateLimiting;

/// <summary>
/// Holds a render slot of <see cref="AuthorRenderLimiter"/> for the duration of an author page request and answers
/// <c>503</c> with <c>Retry-After</c> when the render queue is full. It runs after the rate limiter, so a client that is
/// over its per-IP quota is rejected there and never takes a place in this queue.
/// </summary>
internal sealed class AuthorRenderLimitMiddleware
{
    /// <summary>Request telemetry property that marks a deliberately shed request, so alerts can ignore it.</summary>
    public const string LoadShedTag = "techhub.load_shed";

    public const string LoadShedValue = "author-render";

    private readonly RequestDelegate _next;
    private readonly AuthorRenderLimiter _limiter;
    private readonly bool _isLoopbackExempt;

    public AuthorRenderLimitMiddleware(RequestDelegate next, AuthorRenderLimiter limiter, IHostEnvironment environment)
    {
        _next = next;
        _limiter = limiter;
        _isLoopbackExempt = environment.IsDevelopment();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var policyName = context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (policyName != AuthorRenderLimiter.PolicyName || RateLimitExemptions.GetKey(context, _isLoopbackExempt) is not null)
        {
            await _next(context);
            return;
        }

        using var lease = await _limiter.AcquireAsync(context.RequestAborted);
        if (!lease.IsAcquired)
        {
            // Only this rejection is tagged: the Failed HTTP requests alert (infra/modules/alerts.bicep) ignores it, while
            // a 503 from a slow author list (InvalidRouteSegmentMiddleware) still counts as a failure.
            Activity.Current?.SetTag(LoadShedTag, LoadShedValue);
            await WriteBusyAsync(context);
            return;
        }

        await _next(context);
    }

    /// <summary>Answers 503 with <c>Retry-After</c>: the server is busy, the client is not over its quota, so it is not a 429.</summary>
    internal static async Task WriteBusyAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "10";
        await context.Response.WriteAsync("The server is busy. Please retry later.", context.RequestAborted);
    }
}
