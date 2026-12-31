using Microsoft.Extensions.Options;

namespace TechHub.Web.Middleware;

/// <summary>
/// Answers 403 to crawlers listed in <see cref="CrawlerBlockingOptions"/> before any page is rendered.
/// It is meant for crawlers that ignore <c>robots.txt</c>, which itself stays readable for them.
/// </summary>
internal sealed class CrawlerBlockingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string[] _userAgents;

    public CrawlerBlockingMiddleware(RequestDelegate next, IOptions<CrawlerBlockingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);

        _next = next;
        // An empty entry would match every visitor.
        _userAgents = [.. options.Value.UserAgents.Where(userAgent => !string.IsNullOrWhiteSpace(userAgent))];
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (IsBlocked(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Crawling is not allowed.", context.RequestAborted);
            return;
        }

        await _next(context);
    }

    private bool IsBlocked(HttpRequest request)
    {
        if (request.Path.Equals("/robots.txt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var userAgent = request.Headers.UserAgent.ToString();
        return _userAgents.Any(blocked => userAgent.Contains(blocked, StringComparison.OrdinalIgnoreCase));
    }
}
