using System.Data;
using Dapper;
using FluentAssertions;
using TechHub.Infrastructure.Repositories;

namespace TechHub.Infrastructure.Tests.Repositories;

/// <summary>
/// Integration tests for 070_frontier_company_engineering_feed.sql, which follows the rename of the Microsoft ISE Developer Blog.
/// Each test puts the feed back in the state from before the migration, inside a transaction that is rolled back.
/// </summary>
public class FrontierEngineeringFeedMigrationTests : IClassFixture<DatabaseFixture<FrontierEngineeringFeedMigrationTests>>
{
    private const string OldName = "Microsoft ISE Developer Blog";
    private const string NewName = "Microsoft Frontier Company Engineering Blog";
    private const string OldestBlog = "https://devblogs.microsoft.com/ise/";
    private const string OldBlog = "https://devblogs.microsoft.com/frontier-engineering/";
    private const string NewBlog = "https://devblogs.microsoft.com/microsoft-frontier-company-engineering/";

    private readonly DatabaseFixture<FrontierEngineeringFeedMigrationTests> _fixture;

    public FrontierEngineeringFeedMigrationTests(DatabaseFixture<FrontierEngineeringFeedMigrationTests> fixture) => _fixture = fixture;

    [Theory]
    [InlineData("https://devblogs.microsoft.com/ise/feed/")]
    [InlineData(OldBlog + "feed/")]
    [InlineData(NewBlog + "feed/")]
    public async Task Migration_FeedAtAnyKnownAddress_GetsTheNewAddressAndName(string currentUrl)
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await RestoreOldFeedAsync(currentUrl, transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var feeds = await _fixture.Connection.QueryAsync<(string Name, string Url)>(
            "SELECT name, url FROM rss_feed_configs WHERE url IN (@currentUrl, @NewUrl) OR name IN (@OldName, @NewName)",
            new { currentUrl, NewUrl = NewBlog + "feed/", OldName, NewName }, transaction);
        feeds.Should().ContainSingle().Which.Should().Be((NewName, NewBlog + "feed/"));
        transaction.Rollback();
    }

    [Fact]
    public async Task Migration_StoredPosts_AreRecognizedAtTheirNewAddress()
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await RestoreOldFeedAsync(OldBlog + "feed/", transaction);
        await AddPostAsync("moved-post", OldBlog + "moved/", "![Chart](https://devblogs.microsoft.com/ise/wp-content/chart.webp)", OldName, transaction);
        await AddPostAsync("other-post", "https://example.com/frontier-engineering/other/", $"See [this post]({OldBlog}moved/).", "TechHub", transaction);
        await _fixture.Connection.ExecuteAsync(
            "INSERT INTO processed_urls (external_url, status, feed_name) VALUES (@Url, 'succeeded', @OldName)",
            new { Url = OldBlog + "moved/", OldName }, transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var posts = (await _fixture.Connection.QueryAsync<(string Slug, string Url, string Feed, string Content)>(
            "SELECT slug, external_url, feed_name, content FROM content_items WHERE slug IN ('moved-post', 'other-post') ORDER BY slug",
            transaction: transaction)).ToList();
        posts.Should().Equal(
            ("moved-post", NewBlog + "moved/", NewName, $"![Chart]({NewBlog}wp-content/chart.webp)"),
            ("other-post", "https://example.com/frontier-engineering/other/", "TechHub", $"See [this post]({NewBlog}moved/)."));
        var processed = await _fixture.Connection.QueryAsync<(string Url, string Feed)>(
            "SELECT external_url, feed_name FROM processed_urls WHERE external_url LIKE '%/moved/'", transaction: transaction);
        processed.Should().ContainSingle().Which.Should().Be((NewBlog + "moved/", NewName));
        transaction.Rollback();
    }

    [Theory]
    [InlineData(OldestBlog, OldBlog)]
    [InlineData(OldBlog, NewBlog)]
    public async Task Migration_PostStoredAtTwoAddresses_MovesOneToTheNewAddress(string firstBlog, string secondBlog)
    {
        // Arrange: addresses are unique, so moving both rows would fail and keep the app from starting
        using var transaction = _fixture.Connection.BeginTransaction();
        await RestoreOldFeedAsync(OldBlog + "feed/", transaction);
        foreach (var (slug, blog) in new[] { ("twice-1", firstBlog), ("twice-2", secondBlog) })
        {
            await AddPostAsync(slug, blog + "twice/", "Text", OldName, transaction);
            await _fixture.Connection.ExecuteAsync(
                "INSERT INTO processed_urls (external_url, status, feed_name) VALUES (@Url, 'succeeded', @OldName)",
                new { Url = blog + "twice/", OldName }, transaction);
        }

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        foreach (var table in new[] { "content_items", "processed_urls" })
        {
            var urls = (await _fixture.Connection.QueryAsync<string>(
                $"SELECT external_url FROM {table} WHERE external_url LIKE '%/twice/'", transaction: transaction)).ToList();
            urls.Should().HaveCount(2).And.ContainSingle(url => url == NewBlog + "twice/");
        }

        transaction.Rollback();
    }

    [Fact]
    public async Task Migration_FeedsAtBothOldAddresses_MovesOneToTheNewAddress()
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await RestoreOldFeedAsync(OldBlog + "feed/", transaction);
        await _fixture.Connection.ExecuteAsync(
            "INSERT INTO rss_feed_configs (name, url, output_dir) VALUES ('Second feed', @Url, '_news')",
            new { Url = OldestBlog + "feed/" }, transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var moved = await _fixture.Connection.QueryAsync<string>(
            "SELECT name FROM rss_feed_configs WHERE url = @Url", new { Url = NewBlog + "feed/" }, transaction);
        moved.Should().ContainSingle().Which.Should().Be(NewName);
        transaction.Rollback();
    }

    private Task<int> RestoreOldFeedAsync(string url, IDbTransaction transaction) =>
        _fixture.Connection.ExecuteAsync(
            "UPDATE rss_feed_configs SET name = @OldName, url = @Url WHERE name IN (@OldName, @NewName)",
            new { OldName, NewName, Url = url }, transaction);

    private Task<int> AddPostAsync(string slug, string url, string content, string feedName, IDbTransaction transaction) =>
        _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name, external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', @Slug, @Content, '', 1, 'ai', @Url, 'Test', @FeedName, '', 1, 'hash')
            """,
            new { Slug = slug, Url = url, Content = content, FeedName = feedName }, transaction);

    private async Task RunMigrationAsync(IDbTransaction transaction)
    {
        var assembly = typeof(RssFeedConfigRepository).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("070_frontier_company_engineering_feed.sql", StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        await _fixture.Connection.ExecuteAsync(await reader.ReadToEndAsync(), transaction: transaction);
    }
}
