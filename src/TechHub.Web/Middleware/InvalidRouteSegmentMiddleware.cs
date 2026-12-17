using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TechHub.Core.Models;
using TechHub.Core.Security;
using TechHub.Web.RateLimiting;
using TechHub.Web.Services;

namespace TechHub.Web.Middleware;

/// <summary>
/// Middleware that short-circuits two categories of bad requests before Blazor routing runs:
///
/// 1. **File-extension requests** — any URL with a file extension is checked against a
///    whitelist of known static asset patterns (js/, css/, images/, /_framework/, etc.).
///    Requests that don't match are rejected with 404 immediately, before Blazor sees them,
///    except dotted author names found in the cached author list.
///    This covers both scanner probes (.php, .env, .bak) and mis-routed legitimate assets
///    such as /devops/js/mobile-nav.abc.js (which is not under a served path).
///
/// 2. **Structurally invalid first segments** — extension-less paths whose first segment
///    contains dots, percent-encoding, or characters that can never match a section,
///    collection, or known page route. Also rejects well-known scanner path substrings
///    (wp-admin, actuator, etc.) before Blazor routing runs.
///
/// Valid first segments: letters and hyphens only, starting with a letter. Matches every
/// real section name plus "all", "not-found", "about", "error", etc.
/// </summary>
public partial class InvalidRouteSegmentMiddleware
{
    private readonly RequestDelegate _next;

    public InvalidRouteSegmentMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);

        _next = next;
    }

    // A valid segment is letters + hyphens, starting with a letter (case-insensitive).
    // Matches the same character set as RouteParameterValidator.IsValidNameSegment.
    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z-]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex ValidSegmentPattern();

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var path = context.Request.Path.Value;

        if (!string.IsNullOrEmpty(path) && path != "/")
        {
            // Dotted author names are routes, not file extensions. Only existing authors
            // bypass the file-probe filter so arbitrary file probes remain rejected.
            if (PathHasFileExtension(path))
            {
                bool allowed;
                if (ProbeDetector.IsAuthorDetailPath(path))
                {
                    var known = await IsKnownDottedAuthorAsync(context, path);
                    if (known is null)
                    {
                        // The author list is not available in time (cold cache, slow API): shed instead of piling up waiters.
                        await AuthorRenderLimitMiddleware.WriteBusyAsync(context);
                        return;
                    }

                    allowed = known.Value;
                }
                else
                {
                    allowed = ProbeDetector.IsKnownStaticAssetPath(path);
                }

                if (!allowed)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                if (IsDottedAuthorPath(path) && context.Items.ContainsKey(typeof(HeadRequestMiddleware)))
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "text/html; charset=utf-8";
                    return;
                }

                await _next(context);
                return;
            }

            // Extension-less paths: check for scanner/attacker probe patterns
            // (WordPress, actuator, etc.) before letting Blazor routing see them.
            if (IsProbeRequest(path))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Extract the first path segment (everything between the first and second slash)
            var span = path.AsSpan().TrimStart('/');
            var slashIdx = span.IndexOf('/');
            var firstSegment = slashIdx >= 0 ? span[..slashIdx].ToString() : span.ToString();

            // Allow Blazor/framework internal paths (/_blazor SignalR hub, /_framework JS, /_content)
            if (firstSegment.StartsWith('_', StringComparison.Ordinal))
            {
                await _next(context);
                return;
            }

            // Allow Microsoft Identity platform paths (/MicrosoftIdentity/Account/SignIn, /SignOut)
            if (string.Equals(firstSegment, "MicrosoftIdentity", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // If the segment contains anything other than letters and hyphens it can never match a Blazor route — return 404.
            if (!string.IsNullOrEmpty(firstSegment) && !ValidSegmentPattern().IsMatch(firstSegment))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        await _next(context);
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="path"/> matches a known scanner or attacker
    /// probe pattern. Called both by <see cref="InvokeAsync"/> (to return 404) and by the
    /// OpenTelemetry request filter in ServiceDefaults (to suppress telemetry entirely).
    /// Probe definitions live in <see cref="ProbeDetector"/> (TechHub.Core).
    /// </summary>
    internal static bool IsProbeRequest(string path)
        => ProbeDetector.IsProbeRequest(path);

    internal static bool IsDottedAuthorPath(string? path)
    {
        return !string.IsNullOrEmpty(path) && PathHasFileExtension(path) && ProbeDetector.IsAuthorDetailPath(path);
    }

    // Null when the author list could not be loaded within the wait limit; the caller then answers 503.
    private static async Task<bool?> IsKnownDottedAuthorAsync(HttpContext context, string path)
    {
        if (!ProbeDetector.IsAuthorDetailPath(path) || IsProbeRequest(path))
        {
            return false;
        }

        var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/', StringComparison.Ordinal) + 1)..]);
        var cache = context.RequestServices.GetRequiredService<AuthorCache>();
        var apiClient = context.RequestServices.GetRequiredService<ITechHubApiClient>();
        var limits = context.RequestServices.GetService<IOptions<AuthorPageLimitsOptions>>()?.Value ?? new AuthorPageLimitsOptions();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(limits.AuthorListWait);
        IReadOnlyList<AuthorSummary> authors;
        try
        {
            authors = await cache.GetAsync(apiClient, deadline.Token);
        }
        // Only this request's own deadline counts; a timeout or failure of the shared fetch must reach the error handler.
        catch (OperationCanceledException ex) when (ex.CancellationToken == deadline.Token && !context.RequestAborted.IsCancellationRequested)
        {
            return null;
        }

        return authors.Any(author => string.Equals(author.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool PathHasFileExtension(string path)
    {
        var lastSlash = path.LastIndexOf('/', StringComparison.Ordinal);
        return path.AsSpan()[(lastSlash + 1)..].Contains('.');
    }
}

/// <summary>
/// Extension methods for registering InvalidRouteSegmentMiddleware.
/// </summary>
public static class InvalidRouteSegmentMiddlewareExtensions
{
    public static IApplicationBuilder UseInvalidRouteSegmentFilter(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<InvalidRouteSegmentMiddleware>();
    }
}
