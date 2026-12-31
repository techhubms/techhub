namespace TechHub.Web.Middleware;

/// <summary>
/// Crawlers that are refused on every page, bound from the "CrawlerBlocking" configuration section.
/// </summary>
internal sealed class CrawlerBlockingOptions
{
    public const string ConfigurationKey = "CrawlerBlocking";

    /// <summary>
    /// Product names to look for in the <c>User-Agent</c> header (case-insensitive, matched anywhere in it).
    /// </summary>
    public IReadOnlyList<string> UserAgents { get; init; } = [];
}
