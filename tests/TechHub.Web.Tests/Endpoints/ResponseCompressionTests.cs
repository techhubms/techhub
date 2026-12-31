using System.IO.Compression;
using System.Net;
using FluentAssertions;

namespace TechHub.Web.Tests.Endpoints;

/// <summary>
/// Tests for the response compression in Program.cs: public pages, feeds and the sitemap are compressed over HTTPS,
/// admin responses are not.
/// </summary>
public class ResponseCompressionTests(ProductionWebFixture fixture) : IClassFixture<ProductionWebFixture>
{
    [Theory]
    [InlineData("/about", "</html>")]
    [InlineData("/all/feed.xml", "</rss>")]
    [InlineData("/sitemap.xml", "</urlset>")]
    public async Task Get_PublicResponse_IsCompressedAndComplete(string path, string expectedEnd)
    {
        // Arrange
        using var client = fixture.CreateClient("198.51.100.150");
        client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip");

        // Act
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        response.Content.Headers.ContentEncoding.Should().Equal("gzip");
        await using var gzip = new GZipStream(
            await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var body = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Vary.Should().Contain("Accept-Encoding", "a shared cache must keep the compressed and plain versions apart");
        body.Should().Contain(expectedEnd);
    }

    [Theory]
    [InlineData("/about", null)]
    [InlineData("/admin/login", "gzip")]
    public async Task Get_ClientWithoutSupportOrAdminPage_IsNotCompressed(string path, string? acceptEncoding)
    {
        // Arrange
        using var client = fixture.CreateClient("198.51.100.151");
        if (acceptEncoding is not null)
        {
            client.DefaultRequestHeaders.Add("Accept-Encoding", acceptEncoding);
        }

        // Act
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        body.Should().Contain("</html>");
    }
}
