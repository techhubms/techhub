using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using TechHub.Core.Interfaces;
using TechHub.Core.Models;
using TechHub.Core.Models.Admin;
using TechHub.Core.Models.ContentProcessing;

namespace TechHub.Api.Tests.Endpoints;

/// <summary>
/// Integration tests for Admin API endpoints.
/// Validates authentication filter, processing job endpoints, and RSS feed CRUD.
/// </summary>
public class AdminEndpointsTests : IClassFixture<TechHubIntegrationTestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TechHubIntegrationTestApiFactory _factory;

    public AdminEndpointsTests(TechHubIntegrationTestApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
        _client = factory.CreateClient();
    }

    // ── Admin Authorization ────────────────────────────────────────────────

    [Fact]
    public async Task AdminEndpoints_WithoutAuth_WhenAzureAdNotConfigured_ReturnsOk()
    {
        // Arrange — no AzureAd:ClientId is set in test configuration,
        // so the AdminOnly policy allows all requests (local dev bypass)

        // Act
        var response = await _client.GetAsync(
            "/api/admin/processing/jobs",
            TestContext.Current.CancellationToken);

        // Assert — should pass because Azure AD is not configured
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── Processing Job Endpoints ─────────────────────────────────────────────

    [Fact]
    public async Task GetProcessingJobs_ReturnsEmptyListInitially()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processing/jobs",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var jobs = await response.Content.ReadFromJsonAsync<List<object>>(
            TestContext.Current.CancellationToken);
        jobs.Should().NotBeNull();
    }

    [Fact]
    public async Task GetProcessingJobs_WithFilters_PassesThemToTheRepository()
    {
        // Arrange — each nonmatching job differs in exactly one filter.
        var jobType = $"filter-test-{Guid.NewGuid():N}";
        var otherJobType = $"{jobType}-other";
        using var scope = _factory.Services.CreateScope();
        var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
        const string InsertSql = """
            INSERT INTO content_processing_jobs (status, job_type, trigger_type)
            VALUES (@Status, @JobType, @TriggerType)
            RETURNING id
            """;

        try
        {
            var matchingId = await connection.ExecuteScalarAsync<long>(InsertSql, new { Status = "failed", JobType = jobType, TriggerType = "manual" });
            var otherStatusId = await connection.ExecuteScalarAsync<long>(InsertSql, new { Status = "completed", JobType = jobType, TriggerType = "manual" });
            var otherTypeId = await connection.ExecuteScalarAsync<long>(InsertSql, new { Status = "failed", JobType = otherJobType, TriggerType = "manual" });
            var otherTriggerId = await connection.ExecuteScalarAsync<long>(InsertSql, new { Status = "failed", JobType = jobType, TriggerType = "scheduled" });

            // Act
            var response = await _client.GetAsync(
                $"/api/admin/processing/jobs?count=100&status=failed&jobType={jobType}&triggerType=manual",
                TestContext.Current.CancellationToken);

            // Assert
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var jobs = await response.Content.ReadFromJsonAsync<List<ContentProcessingJob>>(TestContext.Current.CancellationToken);
            jobs.Should().NotBeNull();
            jobs!.Select(j => j.Id).Should().ContainSingle().Which.Should().Be(matchingId);
            jobs.Select(j => j.Id).Should().NotContain([otherStatusId, otherTypeId, otherTriggerId]);
        }
        finally
        {
            await connection.ExecuteAsync(
                "DELETE FROM content_processing_jobs WHERE job_type IN (@JobType, @OtherJobType)",
                new { JobType = jobType, OtherJobType = otherJobType });
        }
    }

    [Fact]
    public async Task GetProcessingJobById_WithNonExistentId_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processing/jobs/999999",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TriggerRoundupGeneration_ReturnsAccepted()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/roundup/trigger",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task RegenerateRoundup_WithValidSlug_ReturnsAccepted()
    {
        // Act — no existing item to delete; the endpoint is idempotent on missing items
        var response = await _client.PostAsync(
            "/api/admin/roundup/regenerate?collection=roundups&slug=weekly-ai-roundup-2026-05-18",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task RegenerateRoundup_WithInvalidSlug_ReturnsBadRequest()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/roundup/regenerate?collection=roundups&slug=not-a-roundup-slug",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RegenerateRoundup_WithWrongCollection_ReturnsBadRequest()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/roundup/regenerate?collection=blogs&slug=weekly-ai-roundup-2026-05-18",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RegenerateRoundup_WithMissingParams_ReturnsBadRequest()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/roundup/regenerate",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ── RSS Feed CRUD Endpoints ──────────────────────────────────────────────

    [Fact]
    public async Task FeedPollingInterval_CreateUpdateAndRead_Persists()
    {
        // Arrange
        var request = new FeedConfig
        {
            Name = $"Polling API {Guid.NewGuid():N}",
            Url = $"https://example.com/polling-{Guid.NewGuid():N}",
            OutputDir = "_community",
            PollingIntervalMinutes = 15
        };

        // Act
        var create = await _client.PostAsJsonAsync("/api/admin/feeds", request, CancellationToken.None);
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var feed = (await create.Content.ReadFromJsonAsync<FeedConfig>(CancellationToken.None))!;
        feed.PollingIntervalMinutes.Should().Be(15);
        var omittedInterval = new { feed.Name, feed.Url, feed.OutputDir, feed.Enabled };
        var compatibleUpdate = await _client.PutAsJsonAsync($"/api/admin/feeds/{feed.Id}", omittedInterval, CancellationToken.None);
        compatibleUpdate.StatusCode.Should().Be(HttpStatusCode.OK);
        (await compatibleUpdate.Content.ReadFromJsonAsync<FeedConfig>(CancellationToken.None))!
            .PollingIntervalMinutes.Should().Be(15, "older clients must not reset a feed's polling interval");
        feed.PollingIntervalMinutes = 60;
        var update = await _client.PutAsJsonAsync($"/api/admin/feeds/{feed.Id}", feed, CancellationToken.None);
        var read = await _client.GetFromJsonAsync<FeedConfig>($"/api/admin/feeds/{feed.Id}", CancellationToken.None);
        var all = await _client.GetFromJsonAsync<List<FeedConfig>>("/api/admin/feeds", CancellationToken.None);

        // Assert
        update.StatusCode.Should().Be(HttpStatusCode.OK);
        read!.PollingIntervalMinutes.Should().Be(60);
        all!.Single(f => f.Id == feed.Id).PollingIntervalMinutes.Should().Be(60);
        await _client.DeleteAsync($"/api/admin/feeds/{feed.Id}", CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task FeedPollingInterval_InvalidValue_ReturnsBadRequestForCreateAndUpdate(int interval)
    {
        // Arrange
        var feed = new FeedConfig
        {
            Name = $"Invalid polling {Guid.NewGuid():N}",
            Url = $"https://example.com/invalid-polling-{Guid.NewGuid():N}",
            OutputDir = "_blogs"
        };
        var create = await _client.PostAsJsonAsync("/api/admin/feeds", feed, CancellationToken.None);
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        feed = (await create.Content.ReadFromJsonAsync<FeedConfig>(CancellationToken.None))!;
        feed.PollingIntervalMinutes = interval;

        // Act
        var invalidCreate = await _client.PostAsJsonAsync("/api/admin/feeds", feed, CancellationToken.None);
        var invalidUpdate = await _client.PutAsJsonAsync($"/api/admin/feeds/{feed.Id}", feed, CancellationToken.None);

        // Assert
        invalidCreate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        invalidUpdate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetFromJsonAsync<FeedConfig>($"/api/admin/feeds/{feed.Id}", CancellationToken.None))!
            .PollingIntervalMinutes.Should().Be(60);
        await _client.DeleteAsync($"/api/admin/feeds/{feed.Id}", CancellationToken.None);
    }

    [Fact]
    public async Task CreateFeed_WithValidData_ReturnsCreated()
    {
        // Arrange
        var request = new { Name = "API Test Feed", Url = "https://example.com/api-test-feed.xml", OutputDir = "_blogs", Enabled = true };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var feed = await response.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);
        feed.Should().NotBeNull();
        feed!.Id.Should().BeGreaterThan(0);
        feed.Name.Should().Be("API Test Feed");
        feed.Url.Should().Be("https://example.com/api-test-feed.xml");
        feed.OutputDir.Should().Be("_blogs");
        feed.Enabled.Should().BeTrue();
        feed.PollingIntervalMinutes.Should().Be(60);
    }

    [Fact]
    public async Task CreateFeed_WithMissingName_ReturnsBadRequest()
    {
        // Arrange
        var request = new { Url = "https://example.com/feed.xml", OutputDir = "_blogs" };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreateFeed_WithInvalidUrl_ReturnsBadRequest()
    {
        // Arrange
        var request = new { Name = "Bad URL Feed", Url = "not-a-valid-url", OutputDir = "_blogs" };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetFeeds_AfterCreate_ContainsCreatedFeed()
    {
        // Arrange — create a feed first
        var request = new { Name = "List Test Feed", Url = "https://example.com/list-test.xml", OutputDir = "_news", Enabled = true };
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);
        createResponse.EnsureSuccessStatusCode();

        // Act
        var response = await _client.GetAsync(
            "/api/admin/feeds",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var feeds = await response.Content.ReadFromJsonAsync<List<FeedConfig>>(
            TestContext.Current.CancellationToken);
        feeds.Should().NotBeNull();
        feeds!.Should().Contain(f => f.Name == "List Test Feed");
    }

    [Fact]
    public async Task GetFeeds_AfterFailedCheck_ReturnsTheCheckStatus()
    {
        // Arrange — create a feed and record a failed check like the content pipeline does
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            new { Name = "Check Status Feed", Url = "https://example.com/check-status.xml", OutputDir = "_news", Enabled = true },
            TestContext.Current.CancellationToken);
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<FeedConfig>(TestContext.Current.CancellationToken);

        using (var scope = _factory.Services.CreateScope())
        {
            var feedRepo = scope.ServiceProvider.GetRequiredService<IRssFeedConfigRepository>();
            await feedRepo.RecordCheckAsync(created!.Id, "Failed to download feed: HTTP 404 (NotFound)", TestContext.Current.CancellationToken);
        }

        // Act
        var response = await _client.GetAsync("/api/admin/feeds", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var feeds = await response.Content.ReadFromJsonAsync<List<FeedConfig>>(TestContext.Current.CancellationToken);
        var feed = feeds!.Single(f => f.Name == "Check Status Feed");
        feed.LastCheckedAt.Should().NotBeNull();
        feed.LastCheckError.Should().Be("Failed to download feed: HTTP 404 (NotFound)");
        feed.LastContentAt.Should().BeNull();
    }

    [Fact]
    public async Task GetFeedById_WithExistingFeed_ReturnsFeed()
    {
        // Arrange
        var request = new { Name = "GetById Feed", Url = "https://example.com/getbyid.xml", OutputDir = "_blogs", Enabled = true };
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);

        // Act
        var response = await _client.GetAsync(
            $"/api/admin/feeds/{created!.Id}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var feed = await response.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);
        feed.Should().NotBeNull();
        feed!.Name.Should().Be("GetById Feed");
    }

    [Fact]
    public async Task GetFeedById_WithNonExistentId_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/feeds/999999",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateFeed_WithValidData_ReturnsOk()
    {
        // Arrange
        var request = new { Name = "Update Feed", Url = "https://example.com/update.xml", OutputDir = "_blogs", Enabled = true };
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);

        var updateRequest = new { Name = "Updated Feed Name", Url = "https://example.com/updated.xml", OutputDir = "_news", Enabled = false };

        // Act
        var response = await _client.PutAsJsonAsync(
            $"/api/admin/feeds/{created!.Id}",
            updateRequest,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);
        updated.Should().NotBeNull();
        updated!.Name.Should().Be("Updated Feed Name");
        updated.Url.Should().Be("https://example.com/updated.xml");
        updated.OutputDir.Should().Be("_news");
        updated.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateFeed_WithNonExistentId_ReturnsNotFound()
    {
        // Arrange
        var request = new { Name = "Ghost Feed", Url = "https://example.com/ghost.xml", OutputDir = "_blogs", Enabled = true };

        // Act
        var response = await _client.PutAsJsonAsync(
            "/api/admin/feeds/999999",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteFeed_WithExistingFeed_ReturnsNoContent()
    {
        // Arrange
        var request = new { Name = "Delete Feed", Url = "https://example.com/delete.xml", OutputDir = "_blogs", Enabled = true };
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            request,
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);

        // Act
        var response = await _client.DeleteAsync(
            $"/api/admin/feeds/{created!.Id}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify it's deleted
        var getResponse = await _client.GetAsync(
            $"/api/admin/feeds/{created.Id}",
            TestContext.Current.CancellationToken);
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteFeed_WithContent_ReturnsConflictAndKeepsFeed()
    {
        // Arrange — a feed that still has a content item
        const string FeedName = "Feed With Content";
        var createResponse = await _client.PostAsJsonAsync(
            "/api/admin/feeds",
            new { Name = FeedName, Url = "https://example.com/with-content.xml", OutputDir = "_blogs", Enabled = true },
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    ('feed-with-content-item', 'blogs', 'Feed With Content', '# Test', 'Test excerpt',
                     1700000000, 'ai', 'https://example.com/feed-with-content-item', 'Test Author', @FeedName,
                     ',ai,', TRUE, 1, 'feedwithcontenthash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { FeedName });
        }

        // Act
        var response = await _client.DeleteAsync(
            $"/api/admin/feeds/{created!.Id}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var getResponse = await _client.GetAsync(
            $"/api/admin/feeds/{created.Id}",
            TestContext.Current.CancellationToken);
        var feed = await getResponse.Content.ReadFromJsonAsync<FeedConfig>(
            TestContext.Current.CancellationToken);
        feed!.HasContent.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteFeed_WithNonExistentId_ReturnsNotFound()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/feeds/999999",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TriggerProcessing_ReturnsAccepted()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/processing/trigger",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    // ── Processed URL Endpoints ──────────────────────────────────────────────

    [Fact]
    public async Task GetProcessedUrls_ReturnsPagedResult()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processed-urls",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ProcessedUrlListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().NotBeNull();
        result.TotalCount.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task GetProcessedUrls_WithValidStatusFilter_ReturnsOk()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processed-urls?status=succeeded",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetProcessedUrls_WithInvalidStatus_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processed-urls?status=invalid",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetProcessedUrls_WithPagination_ReturnsOk()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processed-urls?page=1&pageSize=10",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ProcessedUrlListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetProcessedUrls_WithSearchFilter_ReturnsOk()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/processed-urls?search=example.com",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeleteProcessedUrl_WithMissingUrl_ReturnsBadRequest()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/processed-urls",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteProcessedUrl_WithNonExistentUrl_ReturnsNotFound()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/processed-urls?url=https://nonexistent.example.com/page",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteProcessedUrl_InvalidatesContentCache()
    {
        // Arrange — seed a content item in a non-external Collection (videos link internally)
        // so we can verify it via the Slug detail endpoint, which uses the content cache.
        const string TestUrl = "/all/videos/cache-invalidation-test";
        const string Slug = "cache-invalidation-test";
        const string CollectionName = "videos";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Cache Invalidation Test', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'testhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = CollectionName, Url = TestUrl });

            await connection.ExecuteAsync(
                @"INSERT INTO processed_urls (external_url, status, feed_name, collection_name)
                  VALUES (@Url, 'succeeded', 'Test Feed', @Collection)
                  ON CONFLICT (external_url) DO NOTHING",
                new { Url = TestUrl, Collection = CollectionName });
        }

        // Act — populate the cache by fetching the item detail, then delete via admin
        var beforeResponse = await _client.GetAsync(
            $"/api/sections/ai/collections/{CollectionName}/{Slug}",
            TestContext.Current.CancellationToken);
        beforeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the seeded item should be returned before deletion");

        var deleteResponse = await _client.DeleteAsync(
            $"/api/admin/processed-urls?url={Uri.EscapeDataString(TestUrl)}",
            TestContext.Current.CancellationToken);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Assert — the same request must now return 204 (cache was invalidated, item no longer exists)
        var afterResponse = await _client.GetAsync(
            $"/api/sections/ai/collections/{CollectionName}/{Slug}",
            TestContext.Current.CancellationToken);
        afterResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the deleted item should not be returned after cache invalidation");
    }

    [Fact]
    public async Task UpdateContentItemEditData_InvalidatesContentCache()
    {
        // Arrange — seed a content item in a non-external Collection (videos link internally)
        // so we can verify cache invalidation via the Slug detail endpoint.
        const string TestUrl = "/all/videos/edit-cache-test";
        const string Slug = "edit-cache-test";
        const string CollectionName = "videos";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Original Title', '# Original', 'Original excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'testhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = CollectionName, Url = TestUrl });
        }

        // Populate the Slug cache by fetching the item
        var beforeResponse = await _client.GetAsync(
            $"/api/sections/ai/collections/{CollectionName}/{Slug}",
            TestContext.Current.CancellationToken);
        beforeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var beforeItem = await beforeResponse.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        beforeItem.GetProperty("title").GetString().Should().Be("Original Title");

        // Act — update the title via admin endpoint
        var editData = new
        {
            CollectionName = CollectionName,
            Slug = Slug,
            DateEpoch = 1700000000L,
            Title = "Updated Title",
            Author = "Test Author",
            Excerpt = "Updated excerpt",
            Content = "# Updated",
            PrimarySectionName = "ai",
            Tags = new[] { "AI" },
            Sections = new[] { "ai" },
            AiMetadata = (string?)null
        };

        var updateResponse = await _client.PutAsJsonAsync(
            $"/api/admin/content-items/edit-data?Collection={Uri.EscapeDataString(CollectionName)}&Slug={Uri.EscapeDataString(Slug)}",
            editData,
            TestContext.Current.CancellationToken);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Assert — fetching the same Slug should return the updated title (cache was invalidated)
        var afterResponse = await _client.GetAsync(
            $"/api/sections/ai/collections/{CollectionName}/{Slug}",
            TestContext.Current.CancellationToken);
        afterResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var afterItem = await afterResponse.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        afterItem.GetProperty("title").GetString().Should().Be("Updated Title",
            "the updated title should be returned after cache invalidation");
    }

    [Fact]
    public async Task GetContentItemEditData_ReturnsFeedName()
    {
        // Arrange — seed a content item with a known feed_name
        const string Slug = "edit-feedname-get-test";
        const string CollectionName = "blogs";
        const string TestUrl = "https://example.com/edit-feedname-get-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Feed Name Test', '# Content', 'Excerpt',
                     1700000000, 'ai', @Url, 'Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'testhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = CollectionName, Url = TestUrl });
        }

        // Act
        var response = await _client.GetAsync(
            $"/api/admin/content-items/edit-data?Collection={Uri.EscapeDataString(CollectionName)}&Slug={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var editData = await response.Content.ReadFromJsonAsync<ContentItemEditData>(
            TestContext.Current.CancellationToken);
        editData.Should().NotBeNull();
        editData!.FeedName.Should().Be("Test Feed");
    }

    [Fact]
    public async Task UpdateContentItemEditData_UpdatesFeedNameInContentAndProcessedUrls()
    {
        // Arrange — seed a content item and matching processed URL with an original feed name
        const string Slug = "edit-feedname-update-test";
        const string CollectionName = "videos";
        const string TestUrl = "/all/videos/edit-feedname-update-test";
        const string NewFeedName = "FeedNameUpdateTestFeed";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();

            // Create the target feed config for the updated feed name (FK constraint)
            await connection.ExecuteAsync(
                @"INSERT INTO rss_feed_configs (name, url, output_dir, enabled)
                  VALUES (@Name, 'https://example.com/feedname-update.xml', '_videos', TRUE)
                  ON CONFLICT DO NOTHING",
                new { Name = NewFeedName });

            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Feed Update Test', '# Content', 'Excerpt',
                     1700000000, 'ai', @Url, 'Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'testhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = CollectionName, Url = TestUrl });

            await connection.ExecuteAsync(
                @"INSERT INTO processed_urls (external_url, status, feed_name, collection_name, Slug, reason)
                  VALUES (@Url, 'succeeded', 'Test Feed', @Collection, @Slug, 'test')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Url = TestUrl, Collection = CollectionName, Slug = Slug });
        }

        // Act — update with a new feed name
        var editData = new
        {
            CollectionName = CollectionName,
            Slug = Slug,
            DateEpoch = 1700000000L,
            Title = "Feed Update Test",
            Author = "Author",
            Excerpt = "Excerpt",
            Content = "# Content",
            PrimarySectionName = "ai",
            FeedName = NewFeedName,
            Tags = new[] { "ai" },
            Sections = new[] { "ai" },
            AiMetadata = (string?)null
        };

        var updateResponse = await _client.PutAsJsonAsync(
            $"/api/admin/content-items/edit-data?Collection={Uri.EscapeDataString(CollectionName)}&Slug={Uri.EscapeDataString(Slug)}",
            editData,
            TestContext.Current.CancellationToken);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Assert — verify feed name updated in content_items via edit-data endpoint
        var getResponse = await _client.GetAsync(
            $"/api/admin/content-items/edit-data?Collection={Uri.EscapeDataString(CollectionName)}&Slug={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedEditData = await getResponse.Content.ReadFromJsonAsync<ContentItemEditData>(
            TestContext.Current.CancellationToken);
        updatedEditData!.FeedName.Should().Be(NewFeedName);

        // Assert — verify feed name also updated in processed_urls
        var puResponse = await _client.GetAsync(
            $"/api/admin/processed-urls?search={Uri.EscapeDataString(TestUrl)}",
            TestContext.Current.CancellationToken);
        puResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var puJson = await puResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var puDoc = JsonDocument.Parse(puJson);
        var puItems = puDoc.RootElement.GetProperty("items");
        puItems.GetArrayLength().Should().BeGreaterThan(0);
        puItems[0].GetProperty("feedName").GetString().Should().Be(NewFeedName,
            "processed_urls.feed_name should be synced when content item feed name is updated");
    }

    [Fact]
    public async Task DeleteAllFailedUrls_ReturnsDeletedCount()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/processed-urls/failed",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        body.GetProperty("deleted").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task GetProcessedUrls_WithFeedMetadata_ReturnsFeedAndCollection()
    {
        // Arrange — seed a processed URL with feed metadata stored directly
        const string TestUrl = "https://example.com/feed-meta-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IProcessedUrlRepository>();
            await repo.RecordSuccessAsync(TestUrl, feedName: "Test Feed", collectionName: "blogs",
                ct: TestContext.Current.CancellationToken);
        }

        // Act
        var response = await _client.GetAsync(
            $"/api/admin/processed-urls?search={Uri.EscapeDataString(TestUrl)}",
            TestContext.Current.CancellationToken);

        // Assert — verify raw JSON contains feedName and CollectionName
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");
        items.GetArrayLength().Should().BeGreaterThan(0);

        var first = items[0];
        first.GetProperty("externalUrl").GetString().Should().Be(TestUrl);
        first.GetProperty("feedName").GetString().Should().Be("Test Feed");
        first.GetProperty("collectionName").GetString().Should().Be("blogs");
    }

    [Fact]
    public async Task GetProcessedUrls_WithFeedMetadata_DeserializesToModel()
    {
        // Arrange — seed a processed URL with feed metadata stored directly
        const string TestUrl = "https://example.com/feed-meta-deserialize";

        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IProcessedUrlRepository>();
            await repo.RecordSuccessAsync(TestUrl, feedName: "Test Feed", collectionName: "blogs",
                ct: TestContext.Current.CancellationToken);
        }

        // Act — deserialize using the same type as the Web client
        var result = await _client.GetFromJsonAsync<PagedResult<ProcessedUrlListItem>>(
            $"/api/admin/processed-urls?search={Uri.EscapeDataString(TestUrl)}",
            TestContext.Current.CancellationToken);

        // Assert — FeedName and CollectionName must survive deserialization
        result.Should().NotBeNull();
        result!.Items.Should().NotBeEmpty();

        var first = result.Items[0];
        first.ExternalUrl.Should().Be(TestUrl);
        first.FeedName.Should().Be("Test Feed");
        first.CollectionName.Should().Be("blogs");
    }

    // ── Background Job Settings Endpoints ────────────────────────────────────

    [Fact]
    public async Task GetJobSettings_ReturnsSeededSettings()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/job-settings",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var settings = await response.Content.ReadFromJsonAsync<List<BackgroundJobSetting>>(
            TestContext.Current.CancellationToken);
        settings.Should().NotBeNull();
        settings!.Should().Contain(s => s.JobName == "ContentProcessor");
        settings.Should().Contain(s => s.JobName == "RoundupGenerator");
    }

    [Fact]
    public async Task UpdateJobSetting_WithValidJob_ReturnsNoContent()
    {
        // Act — toggle ContentProcessor to enabled
        var response = await _client.PutAsJsonAsync(
            "/api/admin/job-settings/ContentProcessor",
            new { Enabled = true },
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify the change persisted
        var getResponse = await _client.GetAsync(
            "/api/admin/job-settings",
            TestContext.Current.CancellationToken);
        var settings = await getResponse.Content.ReadFromJsonAsync<List<BackgroundJobSetting>>(
            TestContext.Current.CancellationToken);
        settings!.First(s => s.JobName == "ContentProcessor").Enabled.Should().BeTrue();

        // Clean up — reset to disabled
        await _client.PutAsJsonAsync(
            "/api/admin/job-settings/ContentProcessor",
            new { Enabled = false },
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UpdateJobSetting_WithNonExistentJob_ReturnsNotFound()
    {
        // Act
        var response = await _client.PutAsJsonAsync(
            "/api/admin/job-settings/NonExistentJob",
            new { Enabled = true },
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Cache Invalidation Endpoints ─────────────────────────────────────────

    [Fact]
    public async Task InvalidateCache_ReturnsOk()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/cache/invalidate",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        body.GetProperty("message").GetString().Should().Be("All caches invalidated");
    }

    // ── Content Review Endpoints ─────────────────────────────────────────────

    [Fact]
    public async Task GetReviews_ReturnsOk()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/reviews",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var reviews = await response.Content.ReadFromJsonAsync<List<ContentReview>>(
            TestContext.Current.CancellationToken);
        reviews.Should().NotBeNull();
    }

    [Fact]
    public async Task GetReviews_WithValidStatusFilter_ReturnsOk()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/reviews?status=pending",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetReviews_WithInvalidStatus_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/reviews?status=invalid",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetReviewSummary_ReturnsSummaryCounts()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/reviews/summary",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var summary = await response.Content.ReadFromJsonAsync<ContentReviewSummary>(
            TestContext.Current.CancellationToken);
        summary.Should().NotBeNull();
        summary!.Pending.Should().BeGreaterThanOrEqualTo(0);
        summary.Approved.Should().BeGreaterThanOrEqualTo(0);
        summary.Rejected.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task ApproveReview_WithNonExistentId_ReturnsNotFound()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/reviews/999999/approve",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RejectReview_WithNonExistentId_ReturnsNotFound()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/reviews/999999/reject",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ApproveReview_WithSeededReview_ApprovesAndAppliesChange()
    {
        // Arrange — seed a content item and a pending review
        const string Slug = "review-approve-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/review-approve-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Review Test', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'reviewhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            var reviewRepo = scope.ServiceProvider.GetRequiredService<IContentReviewRepository>();
            await reviewRepo.CreateAsync(Slug, Collection, "tags", ",ai,", ",ai,copilot,",
                ct: TestContext.Current.CancellationToken);
        }

        // Get the most recent pending review
        var getResponse = await _client.GetAsync(
            "/api/admin/reviews?status=pending",
            TestContext.Current.CancellationToken);
        var reviews = await getResponse.Content.ReadFromJsonAsync<List<ContentReview>>(
            TestContext.Current.CancellationToken);
        var review = reviews!.FirstOrDefault(r => r.Slug == Slug);
        review.Should().NotBeNull();

        // Act
        var response = await _client.PostAsync(
            $"/api/admin/reviews/{review!.Id}/approve",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        body.GetProperty("message").GetString().Should().Contain("approved");
    }

    [Fact]
    public async Task RejectReview_WithSeededReview_RejectsWithoutChangingContent()
    {
        // Arrange — seed a pending review
        const string Slug = "review-reject-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/review-reject-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Reject Test', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'rejecthash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            var reviewRepo = scope.ServiceProvider.GetRequiredService<IContentReviewRepository>();
            await reviewRepo.CreateAsync(Slug, Collection, "author", "OldAuthor", "NewAuthor",
                ct: TestContext.Current.CancellationToken);
        }

        // Get the pending review
        var getResponse = await _client.GetAsync(
            "/api/admin/reviews?status=pending",
            TestContext.Current.CancellationToken);
        var reviews = await getResponse.Content.ReadFromJsonAsync<List<ContentReview>>(
            TestContext.Current.CancellationToken);
        var review = reviews!.FirstOrDefault(r => r.Slug == Slug);
        review.Should().NotBeNull();

        // Act
        var response = await _client.PostAsync(
            $"/api/admin/reviews/{review!.Id}/reject",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ApproveAllReviews_ReturnsApprovedCount()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/reviews/approve-all",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        body.GetProperty("approved").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task RejectAllReviews_ReturnsRejectedCount()
    {
        // Act
        var response = await _client.PostAsync(
            "/api/admin/reviews/reject-all",
            null,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        body.GetProperty("rejected").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    // ── Content Preview Endpoints ────────────────────────────────────────────

    [Fact]
    public async Task PreviewMarkdown_WithValidMarkdown_ReturnsHtml()
    {
        // Arrange
        var request = new { Markdown = "# Hello World\n\nThis is a **test**." };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/admin/content-items/preview-markdown",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(
            TestContext.Current.CancellationToken);
        var html = body.GetProperty("html").GetString();
        html.Should().NotBeNullOrEmpty();
        html.Should().Contain("<h1");
        html.Should().Contain("Hello World");
        html.Should().Contain("<strong>test</strong>");
    }

    [Fact]
    public async Task PreviewMarkdown_WithEmptyMarkdown_ReturnsBadRequest()
    {
        // Arrange
        var request = new { Markdown = "" };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/admin/content-items/preview-markdown",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ── Update Review Fixed Value Endpoints ──────────────────────────────────

    [Fact]
    public async Task UpdateReviewFixedValue_WithNonExistentId_ReturnsNotFound()
    {
        // Arrange
        var request = new { FixedValue = "updated content" };

        // Act
        var response = await _client.PutAsJsonAsync(
            "/api/admin/reviews/999999",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateReviewFixedValue_WithSeededReview_UpdatesFixedValue()
    {
        // Arrange — seed a content item and a pending review
        const string Slug = "review-edit-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/review-edit-test";
        const string NewFixedValue = "corrected markdown content";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Edit Test', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'edithash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            var reviewRepo = scope.ServiceProvider.GetRequiredService<IContentReviewRepository>();
            await reviewRepo.CreateAsync(Slug, Collection, "markdown", "old content", "auto-fixed content",
                ct: TestContext.Current.CancellationToken);
        }

        // Get the pending review
        var getResponse = await _client.GetAsync(
            "/api/admin/reviews?status=pending",
            TestContext.Current.CancellationToken);
        var reviews = await getResponse.Content.ReadFromJsonAsync<List<ContentReview>>(
            TestContext.Current.CancellationToken);
        var review = reviews!.FirstOrDefault(r => r.Slug == Slug);
        review.Should().NotBeNull();

        // Act
        var request = new { FixedValue = NewFixedValue };
        var response = await _client.PutAsJsonAsync(
            $"/api/admin/reviews/{review!.Id}",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UpdateReviewFixedValue_WithNullFixedValue_ReturnsBadRequest()
    {
        // Arrange — send request without FixedValue
        var request = new { };

        // Act
        var response = await _client.PutAsJsonAsync(
            "/api/admin/reviews/1",
            request,
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetReviews_IncludesPrimarySectionName()
    {
        // Arrange — seed a content item and review so we can verify PrimarySectionName is returned
        const string Slug = "review-section-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/review-section-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Section Test', '# Test', 'Test excerpt',
                     1700000000, 'github-copilot', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'sectionhash')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            var reviewRepo = scope.ServiceProvider.GetRequiredService<IContentReviewRepository>();
            await reviewRepo.CreateAsync(Slug, Collection, "tags", ",ai,", ",ai,copilot,",
                ct: TestContext.Current.CancellationToken);
        }

        // Act
        var response = await _client.GetAsync(
            "/api/admin/reviews?status=pending",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var reviews = await response.Content.ReadFromJsonAsync<List<ContentReview>>(
            TestContext.Current.CancellationToken);
        var review = reviews!.FirstOrDefault(r => r.Slug == Slug);
        review.Should().NotBeNull();
        review!.PrimarySectionName.Should().Be("github-copilot");
    }

    // ── Content Items Listing Endpoints ──────────────────────────────────────

    [Fact]
    public async Task GetContentItemsPaged_ReturnsOkWithPagedResult()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/content-items",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().NotBeNull();
    }

    [Fact]
    public async Task GetContentItemsPaged_WithSearchFilter_ReturnsFilteredResults()
    {
        // Arrange — seed a content item with a known title
        const string Slug = "content-items-search-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/content-items-search-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'UniqueSearchableTitle', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'searchhash1')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });
        }

        // Act
        var response = await _client.GetAsync(
            "/api/admin/content-items?search=UniqueSearchableTitle",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().Contain(i => i.Slug == Slug);
    }

    [Fact]
    public async Task GetContentItemsPaged_WithCollectionFilter_ReturnsFilteredResults()
    {
        // Act
        var response = await _client.GetAsync(
            "/api/admin/content-items?CollectionName=nonexistent-Collection",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task DeleteContentItem_WithMissingParams_ReturnsBadRequest()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/content-items",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteContentItem_WithNonExistentItem_ReturnsNotFound()
    {
        // Act
        var response = await _client.DeleteAsync(
            "/api/admin/content-items?Collection=nonexistent&Slug=nonexistent",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteContentItem_WithExistingItem_ReturnsNoContent()
    {
        // Arrange — seed a content item
        const string Slug = "content-items-delete-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/content-items-delete-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Delete Test Item', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'Test Feed',
                     ',ai,', TRUE, 1, 'deletehash1')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });
        }

        // Act
        var response = await _client.DeleteAsync(
            $"/api/admin/content-items?Collection={Uri.EscapeDataString(Collection)}&Slug={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify it's actually gone
        var getResponse = await _client.GetAsync(
            $"/api/admin/content-items?search={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);
        var result = await getResponse.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result!.Items.Should().NotContain(i => i.Slug == Slug && i.CollectionName == Collection);
    }

    [Fact]
    public async Task DeleteContentItem_CascadesToProcessedUrls()
    {
        // Arrange — seed a content item WITH a processed_url record
        const string Slug = "content-items-cascade-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/content-items-cascade-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();

            // Create required feed config for FK
            await connection.ExecuteAsync(
                @"INSERT INTO rss_feed_configs (name, url, output_dir, enabled)
                  VALUES ('CascadeTestFeed', 'https://example.com/cascade.xml', '_blogs', TRUE)
                  ON CONFLICT DO NOTHING");

            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'Cascade Test Item', '# Test', 'Test excerpt',
                     1700000000, 'ai', @Url, 'Test Author', 'CascadeTestFeed',
                     ',ai,', TRUE, 1, 'cascadehash1')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            await connection.ExecuteAsync(
                @"INSERT INTO processed_urls (external_url, status, feed_name, collection_name, Slug, reason)
                  VALUES (@Url, 'succeeded', 'CascadeTestFeed', @Collection, @Slug, 'test')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Url = TestUrl, Collection = Collection, Slug = Slug });
        }

        // Act — delete the content item
        var response = await _client.DeleteAsync(
            $"/api/admin/content-items?Collection={Uri.EscapeDataString(Collection)}&Slug={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify the processed_url was also deleted via FK cascade
        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            var processedUrl = await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT external_url FROM processed_urls WHERE external_url = @Url",
                new { Url = TestUrl });
            processedUrl.Should().BeNull("processed_url should be cascade-deleted when content_item is deleted");
        }
    }

    [Fact]
    public async Task GetContentItemsPaged_ShowsHasProcessedUrl()
    {
        // Arrange — seed a content item with a processed_url
        const string Slug = "has-processed-url-test";
        const string Collection = "blogs";
        const string TestUrl = "https://example.com/has-processed-url-test";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();

            await connection.ExecuteAsync(
                @"INSERT INTO rss_feed_configs (name, url, output_dir, enabled)
                  VALUES ('HasPuTestFeed', 'https://example.com/haspu.xml', '_blogs', TRUE)
                  ON CONFLICT DO NOTHING");

            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, @Collection, 'HasPU Test', '# Test', 'Test',
                     1700000000, 'ai', @Url, 'Author', 'HasPuTestFeed',
                     ',ai,', TRUE, 1, 'haspuhash')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { Slug = Slug, Collection = Collection, Url = TestUrl });

            await connection.ExecuteAsync(
                @"INSERT INTO processed_urls (external_url, status, feed_name, collection_name, Slug, reason)
                  VALUES (@Url, 'succeeded', 'HasPuTestFeed', @Collection, @Slug, 'test')
                  ON CONFLICT (external_url) DO NOTHING",
                new { Url = TestUrl, Collection = Collection, Slug = Slug });
        }

        // Act
        var response = await _client.GetAsync(
            $"/api/admin/content-items?search={Uri.EscapeDataString(Slug)}",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        var item = result!.Items.FirstOrDefault(i => i.Slug == Slug);
        item.Should().NotBeNull();
        item!.HasProcessedUrl.Should().BeTrue();
    }

    [Fact]
    public async Task GetContentItemsPaged_WithSectionFilter_ReturnsOnlySectionItems()
    {
        // Arrange — seed one AI item and one Azure-only item
        const string AiSlug = "section-filter-ai-item";
        const string AzureSlug = "section-filter-azure-item";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, is_azure, sections_bitmask, content_hash)
                  VALUES
                    (@AiSlug, 'blogs', 'Section Filter AI Item', '# AI', 'AI excerpt',
                     1700000000, 'ai', 'https://example.com/section-filter-ai',
                     'Author', 'Test Feed', ',ai,', TRUE, FALSE, 1, 'secfilterhash1'),
                    (@AzureSlug, 'blogs', 'Section Filter Azure Item', '# Azure', 'Azure excerpt',
                     1700000000, 'azure', 'https://example.com/section-filter-azure',
                     'Author', 'Test Feed', ',azure,', FALSE, TRUE, 2, 'secfilterhash2')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { AiSlug, AzureSlug });
        }

        // Act — filter by AI section
        var response = await _client.GetAsync(
            "/api/admin/content-items?sectionName=ai",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().Contain(i => i.Slug == AiSlug);
        result.Items.Should().NotContain(i => i.Slug == AzureSlug);
    }

    [Fact]
    public async Task GetContentItemsPaged_WithPrimarySectionOnly_ExcludesSecondarySectionItems()
    {
        // Arrange — seed an item that belongs to both AI and Azure sections,
        // but has Azure as primary. With primarySectionOnly it should NOT appear in AI results.
        const string MultiSlug = "primary-section-only-multi";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, is_azure, sections_bitmask, content_hash)
                  VALUES
                    (@Slug, 'blogs', 'Primary Section Only Test', '# Multi', 'Multi excerpt',
                     1700000000, 'azure', 'https://example.com/primary-section-only-multi',
                     'Author', 'Test Feed', ',ai,azure,', TRUE, TRUE, 3, 'primarysechash1')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { Slug = MultiSlug });
        }

        // Act 1 — without primarySectionOnly: item should appear in AI results (is_ai = TRUE)
        var allResponse = await _client.GetAsync(
            $"/api/admin/content-items?search={Uri.EscapeDataString(MultiSlug)}&sectionName=ai",
            TestContext.Current.CancellationToken);
        var allResult = await allResponse.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        allResult!.Items.Should().Contain(i => i.Slug == MultiSlug,
            "item has is_ai=true so it should appear in all-sections AI filter");

        // Act 2 — with primarySectionOnly: item should NOT appear (primary is azure, not ai)
        var primaryOnlyResponse = await _client.GetAsync(
            $"/api/admin/content-items?search={Uri.EscapeDataString(MultiSlug)}&sectionName=ai&primarySectionOnly=true",
            TestContext.Current.CancellationToken);
        var primaryOnlyResult = await primaryOnlyResponse.Content.ReadFromJsonAsync<PagedResult<ContentItemListItem>>(
            TestContext.Current.CancellationToken);
        primaryOnlyResult!.Items.Should().NotContain(i => i.Slug == MultiSlug,
            "item's primary section is azure, not ai, so it should be excluded");
    }

    [Fact]
    public async Task GetProcessedUrls_WithSectionFilter_ReturnsOnlySectionItems()
    {
        // Arrange — seed two content items in different sections, each with a processed URL
        const string AiSlug = "pu-section-filter-ai";
        const string AzureSlug = "pu-section-filter-azure";
        const string AiUrl = "https://example.com/pu-section-filter-ai";
        const string AzureUrl = "https://example.com/pu-section-filter-azure";

        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();
            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (Slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, is_azure, sections_bitmask, content_hash)
                  VALUES
                    (@AiSlug, 'blogs', 'PU Section AI', '# AI', 'AI',
                     1700000000, 'ai', @AiUrl, 'Author', 'Test Feed',
                     ',ai,', TRUE, FALSE, 1, 'pusecfilterhash1'),
                    (@AzureSlug, 'blogs', 'PU Section Azure', '# Azure', 'Azure',
                     1700000000, 'azure', @AzureUrl, 'Author', 'Test Feed',
                     ',azure,', FALSE, TRUE, 2, 'pusecfilterhash2')
                  ON CONFLICT (collection_name, Slug) DO NOTHING",
                new { AiSlug, AzureSlug, AiUrl, AzureUrl });

            await connection.ExecuteAsync(
                @"INSERT INTO processed_urls (external_url, status, collection_name, Slug)
                  VALUES
                    (@AiUrl, 'succeeded', 'blogs', @AiSlug),
                    (@AzureUrl, 'succeeded', 'blogs', @AzureSlug)
                  ON CONFLICT (external_url) DO NOTHING",
                new { AiSlug, AzureSlug, AiUrl, AzureUrl });
        }

        // Act — filter processed URLs by AI section
        var response = await _client.GetAsync(
            "/api/admin/processed-urls?sectionName=ai",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PagedResult<ProcessedUrlListItem>>(
            TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().Contain(i => i.ExternalUrl == AiUrl);
        result.Items.Should().NotContain(i => i.ExternalUrl == AzureUrl);
    }
}
