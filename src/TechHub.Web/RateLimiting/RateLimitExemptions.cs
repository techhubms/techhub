using System.Net;
using Microsoft.Extensions.Options;

namespace TechHub.Web.RateLimiting;

/// <summary>Decides which requests skip the rate limits, so the per-IP policies and the render limiter agree.</summary>
internal static class RateLimitExemptions
{
    /// <summary>
    /// Returns a partition key naming why the request is exempt, or <c>null</c> when it is not. Loopback clients are
    /// exempt only when <paramref name="isLoopbackExempt"/> is set (Development), because forwarded headers are applied
    /// before rate limiting and a spoofed <c>X-Forwarded-For: 127.0.0.1</c> must not bypass the limits in production.
    /// </summary>
    public static string? GetKey(HttpContext context, bool isLoopbackExempt)
    {
        ArgumentNullException.ThrowIfNull(context);

        var ip = context.Connection.RemoteIpAddress;
        if (isLoopbackExempt && ip != null && IPAddress.IsLoopback(ip))
        {
            return "loopback";
        }

        // The E2E suite runs from a single runner IP; its secret token (never the IP) is what exempts it.
        var bypassToken = context.RequestServices.GetRequiredService<IOptionsMonitor<RateLimitingOptions>>().CurrentValue.E2EBypassToken;
        return E2ERateLimitBypass.Matches(context, bypassToken) ? "e2e-bypass" : null;
    }
}
