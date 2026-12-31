using System.Net;
using FluentAssertions;

namespace TechHub.Web.Tests.Endpoints;

/// <summary>
/// Tests for the crawler rules: the user agents configured in <c>CrawlerBlocking:UserAgents</c> get a short 403,
/// and <c>robots.txt</c> stays readable for everyone and keeps crawlers out of the author pages.
/// </summary>
public class CrawlerBlockingTests(ProductionWebFixture fixture) : IClassFixture<ProductionWebFixture>
{
    private const string Bytespider = "Mozilla/5.0 (Linux; Android 5.0) AppleWebKit/537.36 (KHTML, like Gecko) Mobile Safari/537.36 (compatible; Bytespider; spider-feedback@bytedance.com)";

    [Theory]
    [InlineData(Bytespider)]
    [InlineData("bytespider")]
    [InlineData("meta-webindexer/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler)")]
    public async Task Get_BlockedCrawler_GetsShortForbiddenAnswer(string userAgent)
    {
        // Arrange
        using var client = CreateClient(userAgent, "198.51.100.160");

        // Act
        using var response = await client.GetAsync("/about", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        body.Should().Be("Crawling is not allowed.");
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36")]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [InlineData("facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)")]
    [InlineData("")]
    public async Task Get_OtherClient_GetsThePage(string userAgent)
    {
        // Arrange
        using var client = CreateClient(userAgent, "198.51.100.161");

        // Act
        using var response = await client.GetAsync("/about", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetRobotsTxt_BlockedCrawler_CanReadTheRules()
    {
        // Arrange
        using var client = CreateClient(Bytespider, "198.51.100.162");

        // Act
        using var response = await client.GetAsync("/robots.txt", TestContext.Current.CancellationToken);
        var lines = (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Split('\n', StringSplitOptions.TrimEntries);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var everyone = lines.SkipWhile(line => line != "User-agent: *").TakeWhile(line => line != "User-agent: Bytespider");
        everyone.Should().Contain("Disallow: /all/authors").And.NotContain("Disallow: /");
        lines.SkipWhile(line => line != "User-agent: Bytespider").Should().Contain("Disallow: /");
    }

    private HttpClient CreateClient(string userAgent, string clientIp)
    {
        var client = fixture.CreateClient(clientIp);
        if (userAgent.Length > 0)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        }

        return client;
    }
}
