using System.Data;
using System.Globalization;
using System.Net;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using TechHub.Core.Models;
using TechHub.TestUtilities;

namespace TechHub.Api.Tests.Endpoints;

/// <summary>
/// Integration tests for Section API endpoints
/// Tests all 6 section endpoints with mocked file system dependencies
/// </summary>
public class ContentEndpointsTests : IClassFixture<TechHubIntegrationTestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TechHubIntegrationTestApiFactory _factory;

    public ContentEndpointsTests(TechHubIntegrationTestApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task GetAllSections_ReturnsAllSections()
    {
        // Act
        var response = await _client.GetAsync("/api/sections", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var sections = await response.Content.ReadFromJsonAsync<List<Section>>(TestContext.Current.CancellationToken);
        sections.Should().NotBeNull();
        sections!.Should().HaveCount(8);
        sections.Should().Contain(s => s.Name == "all");
        sections.Should().Contain(s => s.Name == "ai");
        sections.Should().Contain(s => s.Name == "github-copilot");
        sections.Should().Contain(s => s.Name == "ml");
        sections.Should().Contain(s => s.Name == "devops");
        sections.Should().Contain(s => s.Name == "azure");
        sections.Should().Contain(s => s.Name == "dotnet");
        sections.Should().Contain(s => s.Name == "security");
    }

    [Fact]
    public async Task GetAllSections_ReturnsCorrectStructure()
    {
        // Act
        var response = await _client.GetAsync("/api/sections", TestContext.Current.CancellationToken);
        var sections = await response.Content.ReadFromJsonAsync<List<Section>>(TestContext.Current.CancellationToken);

        // Assert
        var aiSection = sections!.First(s => s.Name == "ai");
        aiSection.Title.Should().Be("Artificial Intelligence");
        aiSection.Description.Should().Be("Your gateway to the AI revolution. From breakthrough announcements to practical tutorials, explore how artificial intelligence is reshaping the way we work and create.");
        aiSection.Url.Should().Be("/ai");
        aiSection.Name.Should().Be("ai");
        aiSection.Collections.Should().HaveCount(10);
        aiSection.Collections.Should().Contain(c => c.Name == "news");
        aiSection.Collections.Should().Contain(c => c.Name == "blogs");
        aiSection.Collections.Should().Contain(c => c.Name == "videos");
        aiSection.Collections.Should().Contain(c => c.Name == "community");
        aiSection.Collections.Should().Contain(c => c.Name == "roundups");
        aiSection.Collections.Should().Contain(c => c.Name == "genai-basics");
        aiSection.Collections.Should().Contain(c => c.Name == "genai-advanced");
        aiSection.Collections.Should().Contain(c => c.Name == "genai-applied");
        aiSection.Collections.Should().Contain(c => c.Name == "sdlc");
        aiSection.Collections.Should().Contain(c => c.Name == "timeline" && c.IsCustom);
    }

    [Fact]
    public async Task GetSectionByName_WithValidName_ReturnsSection()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var section = await response.Content.ReadFromJsonAsync<Section>(TestContext.Current.CancellationToken);
        section.Should().NotBeNull();
        section!.Name.Should().Be("ai");
        section.Title.Should().Be("Artificial Intelligence");
        section.Collections.Should().HaveCount(10);
    }

    [Fact]
    public async Task GetSectionByName_WithInvalidName_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetSectionItems_WithValidSection_ReturnsItems()
    {
        // Act - Use collections/all endpoint to get all items in a section
        var response = await _client.GetAsync("/api/sections/ai/collections/all/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
        items!.Should().NotBeEmpty(); // AI section has items
    }

    [Fact]
    public async Task GetSectionItems_WithInvalidSection_ReturnsNotFound()
    {
        // Act - Use collections/all endpoint for invalid section
        var response = await _client.GetAsync("/api/sections/invalid/collections/all/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSectionCollections_WithValidSection_ReturnsCollections()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/github-copilot/collections", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var collections = await response.Content.ReadFromJsonAsync<List<Collection>>(TestContext.Current.CancellationToken);
        collections.Should().NotBeNull();
        collections!.Should().HaveCount(13);
        collections.Should().Contain(c => c.Name == "news");
        collections.Should().Contain(c => c.Name == "blogs");
        collections.Should().Contain(c => c.Name == "videos");
        collections.Should().Contain(c => c.Name == "community");
        collections.Should().Contain(c => c.Name == "roundups");
        collections.Should().Contain(c => c.Name == "timeline");
        collections.Should().Contain(c => c.Name == "features" && c.IsCustom);
        collections.Should().Contain(c => c.Name == "vscode-updates");
        collections.Should().Contain(c => c.Name == "levels-of-enlightenment");
        collections.Should().Contain(c => c.Name == "handbook");
        collections.Should().Contain(c => c.Name == "tool-tips");
        collections.Should().Contain(c => c.Name == "getting-started");
        collections.Should().Contain(c => c.Name == "discord");
    }

    [Fact]
    public async Task GetSectionCollections_WithInvalidSection_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid/collections", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetSectionCollection_WithValidParameters_ReturnsCollection()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/news", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var collection = await response.Content.ReadFromJsonAsync<Collection>(TestContext.Current.CancellationToken);
        collection.Should().NotBeNull();
        collection!.Name.Should().Be("news");
        collection.Title.Should().Be("News");
        collection.Url.Should().Be("/ai/news");
    }

    [Fact]
    public async Task GetSectionCollection_WithInvalidSection_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid/collections/news", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetSectionCollection_WithInvalidCollection_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/invalid", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetSectionCollectionItems_WithValidParameters_ReturnsItems()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/news/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
        items!.Should().NotBeEmpty(); // AI news collection has items
        items.Should().AllSatisfy(item =>
        {
            item.CollectionName.Should().Be("news");
        });
    }

    [Fact]
    public async Task GetSectionCollectionItems_FiltersCorrectly()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/github-copilot/collections/videos/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
        items!.Should().NotBeEmpty(); // GitHub Copilot videos collection has items
        items.Should().AllSatisfy(item =>
        {
            // Videos collection stores all video items including ghc-features and vscode-updates
            var validCollections = new[] { "videos" };
            item.CollectionName.Should().BeOneOf(validCollections);
        });
    }

    [Fact]
    public async Task GetSectionCollectionItems_WithInvalidSection_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid/collections/news/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSectionCollectionItems_WithInvalidCollection_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/invalid/items", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSectionCollectionItems_GeneratesCorrectUrls_ForInternalCollections()
    {
        // Act - Use videos collection in github-copilot section (links internally, not news/blogs/community which link externally)
        var response = await _client.GetAsync("/api/sections/github-copilot/collections/videos/items", TestContext.Current.CancellationToken);
        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Assert - Internal collections generate URLs with primary section and slug WITHOUT date prefix
        // All URL components are lowercase
        items.Should().NotBeEmpty("github-copilot section should have videos");
        items!.Should().AllSatisfy(item =>
        {
            item.GetHref().Should().MatchRegex(@"^/[a-z-]+/videos/[a-z0-9-]+$",
                "URL should include primary section, collection, and slug without date prefix");
        });
    }

    [Fact]
    public async Task GetSectionCollectionItems_ReturnsExternalUrls_ForExternalCollections()
    {
        // Act - News collection links externally
        var response = await _client.GetAsync("/api/sections/ai/collections/news/items", TestContext.Current.CancellationToken);
        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Assert - External collections (news, blogs, community) return ExternalUrl
        items.Should().NotBeEmpty();
        items!.Should().AllSatisfy(item =>
        {
            item.LinksExternally().Should().BeTrue("news items should link externally");
            item.GetHref().Should().StartWith("https://", "external URLs should be full HTTPS URLs");
        });
    }

    [Theory]
    [InlineData("ai", "ai")]
    [InlineData("github-copilot", "github-copilot")]
    public async Task GetSectionByName_ReturnsCorrectSection(string sectionName, string expectedSection)
    {
        // Act
        var response = await _client.GetAsync($"/api/sections/{sectionName}", TestContext.Current.CancellationToken);
        var section = await response.Content.ReadFromJsonAsync<Section>(TestContext.Current.CancellationToken);

        // Assert
        section!.Name.Should().Be(expectedSection);
    }

    /// <summary>
    /// INTEGRATION TEST: Verify API can serialize sections correctly through the HTTP layer
    /// Why: Ensures the entire request/response pipeline works, including JSON serialization
    /// This catches issues that might not show up in unit tests but appear when using Swagger/HTTP clients
    /// </summary>
    [Fact]
    public async Task GetAllSections_SerializesCorrectlyThroughHttpPipeline()
    {
        // This test verifies the complete HTTP request/response cycle works correctly
        // The same serialization path is used by Swagger UI

        // Act: Make HTTP request to get sections
        var response = await _client.GetAsync("/api/sections", TestContext.Current.CancellationToken);

        // Assert: Should return success
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Verify Content-Type is JSON
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        // Verify we can deserialize the response
        var jsonString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        jsonString.Should().NotBeEmpty();

        var sections = await response.Content.ReadFromJsonAsync<List<Section>>(TestContext.Current.CancellationToken);
        sections.Should().NotBeNull();
        sections.Should().NotBeEmpty();

        // Verify the structure matches what Swagger expects
        foreach (var section in sections!)
        {
            section.Name.Should().NotBeNullOrEmpty();
            section.Title.Should().NotBeNullOrEmpty();
            section.Description.Should().NotBeNullOrEmpty();
            section.Collections.Should().NotBeNull();
        }
    }

    #region Tag Cloud Endpoint Tests

    [Fact]
    public async Task GetCollectionTags_WithValidParameters_ReturnsTagCloud()
    {
        // Arrange - Use AI collection with "all" to get section-wide tags (more likely to have results)

        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/tags", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Tag cloud may be empty if no content matches the default filters (lastDays, minUses)
        // The important thing is the endpoint returns successfully
        if (tagCloud!.Count > 0)
        {
            // Verify tag cloud structure when tags are present
            tagCloud.Should().AllSatisfy(item =>
            {
                item.Tag.Should().NotBeNullOrEmpty("Tag should have a name");
                item.Count.Should().BeGreaterThan(0, "Tag count should be positive");
                item.Size.Should().BeOneOf(TagSize.Small, TagSize.Medium, TagSize.Large);
            });

            // Verify tags are sorted by count descending (most popular first)
            for (int i = 0; i < tagCloud.Count - 1; i++)
            {
                tagCloud[i].Count.Should().BeGreaterThanOrEqualTo(tagCloud[i + 1].Count,
                    "Tags should be sorted by count descending");
            }
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithAllCollection_ReturnsSectionTagCloud()
    {
        // Arrange - Use "all" collection to get section-wide tag cloud

        // Act
        var response = await _client.GetAsync("/api/sections/github-copilot/collections/all/tags", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();
        tagCloud!.Should().NotBeEmpty("GitHub Copilot section should have tags across all collections");
    }

    [Fact]
    public async Task GetCollectionTags_WithInvalidSection_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid-section/collections/news/tags", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetCollectionTags_WithInvalidCollection_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/invalid-collection/tags", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetCollectionTags_WithMaxTagsParameter_RespectsLimit()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/news/tags?maxTags=5", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();
        tagCloud!.Should().HaveCountLessThanOrEqualTo(5, "maxTags parameter should limit results");
    }

    [Fact]
    public async Task GetCollectionTags_WithMinUsesParameter_FiltersLowCountTags()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/news/tags?minUses=3", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Verify all tags meet minimum usage threshold
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Count.Should().BeGreaterThanOrEqualTo(3, "All tags should meet minimum usage threshold");
        });
    }

    [Fact]
    public async Task GetCollectionTags_WithLastDaysParameter_FiltersOldContent()
    {
        // Act - Request tags from last 30 days only
        var response = await _client.GetAsync("/api/sections/ai/collections/news/tags?lastDays=30", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Tag cloud should only include tags from recent content
        // The exact tags will vary, but structure should be valid
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Tag.Should().NotBeNullOrEmpty();
            item.Count.Should().BeGreaterThan(0);
        });
    }

    [Fact]
    public async Task GetCollectionTags_WithMultipleParameters_CombinesFilters()
    {
        // Act - Combine multiple filtering parameters
        var response = await _client.GetAsync("/api/sections/github-copilot/collections/videos/tags?maxTags=3&minUses=2&lastDays=90", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();
        tagCloud!.Should().HaveCountLessThanOrEqualTo(3, "maxTags should be respected");
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Count.Should().BeGreaterThanOrEqualTo(2, "minUses should be respected");
        });
    }

    #region Dynamic Tag Counts Tests (With Filter Parameters)

    [Fact]
    public async Task GetCollectionTags_WithNoFilters_ReturnsStaticCounts()
    {
        // Arrange - No filter parameters = static counts (total items with each tag)

        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/tags", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        if (tagCloud!.Count > 0)
        {
            // All counts should be positive (static counts)
            tagCloud.Should().AllSatisfy(item =>
            {
                item.Count.Should().BeGreaterThan(0, "Static counts should be positive");
            });
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithTagsFilter_ReturnsDynamicCounts()
    {
        // Arrange - When tags parameter is provided, counts should show intersection
        // (how many items would remain if BOTH the selected tag AND this tag are applied)
        const string SelectedTag = "ai";

        // Act - Get tag cloud with AI tag already selected
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={SelectedTag}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        if (tagCloud!.Count > 0)
        {
            // Counts should reflect intersection with selected tag
            // Some tags may have count = 0 (no items with BOTH tags)
            tagCloud.Should().AllSatisfy(item =>
            {
                item.Count.Should().BeGreaterThanOrEqualTo(0, "Dynamic counts can be zero or positive");
            });

            // At least one tag should have count > 0 (tags that co-occur with AI)
            tagCloud.Should().Contain(item => item.Count > 0,
                "Some tags should co-occur with the selected tag");
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithMultipleTags_CalculatesIntersection()
    {
        // Arrange - Select multiple tags, counts should show items matching ALL selected tags AND each tag
        const string Tag1 = "ai";
        const string Tag2 = "copilot";

        // Act - Get tag cloud with both AI and Copilot selected
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={Tag1},{Tag2}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        if (tagCloud!.Count > 0)
        {
            // Counts should be for items with AI AND Copilot AND this tag
            // Many tags will likely have count = 0 (intersection is smaller)
            tagCloud.Should().AllSatisfy(item =>
            {
                item.Count.Should().BeGreaterThanOrEqualTo(0, "Intersection counts can be zero");
            });
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithDateRangeFilter_FiltersCountsByDate()
    {
        // Arrange - Date range should affect tag counts
        var fromDate = DateTimeOffset.UtcNow.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Act - Get tag cloud for last 30 days
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/tags?from={fromDate}&to={toDate}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Response structure should be valid (counts filtered to date range)
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Tag.Should().NotBeNullOrEmpty();
            item.Count.Should().BeGreaterThan(0); // minUses filters out zeros
        });
    }

    [Fact]
    public async Task GetCollectionTags_WithTagsAndDateRange_CombinesFilters()
    {
        // Arrange - Combine tags and date range filters
        const string SelectedTag = "ai";
        var fromDate = DateTimeOffset.UtcNow.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Act - Get tag cloud with both filters
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={SelectedTag}&from={fromDate}&to={toDate}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Counts should reflect items matching tag AND within date range
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Tag.Should().NotBeNullOrEmpty();
            item.Count.Should().BeGreaterThanOrEqualTo(0);
        });
    }

    [Fact]
    public async Task GetCollectionTags_WithInvalidDateFormat_ReturnsBadRequest()
    {
        // Act - Invalid date format should return 400
        var response = await _client.GetAsync("/api/sections/ai/collections/all/tags?from=invalid-date", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionTags_IntersectionCounts_ShouldBeSymmetric()
    {
        // This test verifies the bug fix where tag counts should be consistent
        // regardless of the order in which tags are selected
        //
        // Bug scenario:
        // - Start with tags A,B selected
        // - Click tag C → see count for tag D
        // - Reset, start with tags A,B selected again
        // - Click tag D → see count for tag C
        // - Both counts should be EQUAL (representing A AND B AND C AND D intersection)

        // Arrange - Select two initial tags
        const string InitialTag1 = "copilot coding agent";
        const string InitialTag2 = "vs code";

        // Get tag cloud with initial tags selected
        var initialResponse = await _client.GetAsync($"/api/sections/github-copilot/collections/all/tags?tags={Uri.EscapeDataString(InitialTag1)},{Uri.EscapeDataString(InitialTag2)}", TestContext.Current.CancellationToken);
        initialResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var initialTagCloud = await initialResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        initialTagCloud.Should().NotBeNull();

        // Find two additional tags that have counts > 0 in the initial state
        var additionalTag1 = initialTagCloud!
            .FirstOrDefault(t => t.Count > 0 &&
                               !t.Tag.Equals(InitialTag1, StringComparison.OrdinalIgnoreCase) &&
                               !t.Tag.Equals(InitialTag2, StringComparison.OrdinalIgnoreCase));
        var additionalTag2 = initialTagCloud!
            .Skip(1)
            .FirstOrDefault(t => t.Count > 0 &&
                               !t.Tag.Equals(InitialTag1, StringComparison.OrdinalIgnoreCase) &&
                               !t.Tag.Equals(InitialTag2, StringComparison.OrdinalIgnoreCase) &&
                               !t.Tag.Equals(additionalTag1?.Tag, StringComparison.OrdinalIgnoreCase));

        if (additionalTag1 == null || additionalTag2 == null)
        {
            // Skip test if we don't have enough tags with intersection
            return;
        }

        // Path 1: Select additional tag 1, check count for additional tag 2
        var path1Response = await _client.GetAsync($"/api/sections/github-copilot/collections/all/tags?tags={Uri.EscapeDataString(InitialTag1)},{Uri.EscapeDataString(InitialTag2)},{Uri.EscapeDataString(additionalTag1.Tag)}", TestContext.Current.CancellationToken);
        path1Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var path1TagCloud = await path1Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        var path1Count = path1TagCloud!
            .FirstOrDefault(t => t.Tag.Equals(additionalTag2.Tag, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;

        // Path 2: Select additional tag 2, check count for additional tag 1
        var path2Response = await _client.GetAsync($"/api/sections/github-copilot/collections/all/tags?tags={Uri.EscapeDataString(InitialTag1)},{Uri.EscapeDataString(InitialTag2)},{Uri.EscapeDataString(additionalTag2.Tag)}", TestContext.Current.CancellationToken);
        path2Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var path2TagCloud = await path2Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        var path2Count = path2TagCloud!
            .FirstOrDefault(t => t.Tag.Equals(additionalTag1.Tag, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;

        // Assert - The intersection counts should be symmetric
        path1Count.Should().Be(path2Count,
            $"Intersection count should be symmetric. " +
            $"With tags [{InitialTag1}, {InitialTag2}, {additionalTag1.Tag}] → count for {additionalTag2.Tag} = {path1Count}. " +
            $"With tags [{InitialTag1}, {InitialTag2}, {additionalTag2.Tag}] → count for {additionalTag1.Tag} = {path2Count}. " +
            $"Both represent the intersection of all 4 tags, so counts must be equal.");
    }

    [Fact]
    public async Task GetCollectionTags_TagCloudCount_ShouldMatchItemsFilteredByTag()
    {
        // This test verifies the critical invariant: the count shown in the tag cloud
        // for a tag must equal the number of items returned when filtering by that tag.
        //
        // Bug scenario (word-level matching):
        // - Tag cloud shows "Automation: 152" (counting only exact full tags)
        // - Clicking "Automation" filters with tag_word='automation' (word-level match)
        // - This returns 322 items (includes "Workflow Automation", "Code Automation", etc.)
        // - User sees count jump from 152 to 322 — a confusing mismatch
        //
        // The tag cloud count MUST use word-level matching to match the items query.

        // Arrange - Get the tag cloud for a section
        var tagCloudResponse = await _client.GetAsync(
            "/api/sections/github-copilot/collections/all/tags?maxTags=50&minUses=1",
            TestContext.Current.CancellationToken);
        tagCloudResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await tagCloudResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(
            TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();
        tagCloud!.Should().HaveCountGreaterThan(0, "Should have tags in the test data");

        // Act & Assert - For each tag in the tag cloud, verify its count matches the items endpoint
        foreach (var tag in tagCloud)
        {
            // Get items filtered by this tag
            var itemsResponse = await _client.GetAsync(
                $"/api/sections/github-copilot/collections/all/items?tags={Uri.EscapeDataString(tag.Tag.ToLowerInvariant())}",
                TestContext.Current.CancellationToken);
            itemsResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            var items = await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(
                TestContext.Current.CancellationToken);

            // The tag cloud count MUST match the items count
            tag.Count.Should().Be((int)items!.TotalCount,
                $"Tag cloud count for '{tag.Tag}' ({tag.Count}) should match " +
                $"the actual items returned when filtering by that tag ({items.TotalCount}). " +
                $"Both should use word-level matching on tag_word.");
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithSimilarCounts_AppliesAppropriateSize()
    {
        // This test uses data from the real database, so it acts as an integration test
        // to verify that tag sizing works reasonably when tags have similar counts.
        //
        // The current repository contains many tags with similar low counts (1-3 items each).
        // When filtering to recent content or specific collections, this becomes evident.
        //
        // Expected behavior: Tags with very similar counts should not have drastically
        // different sizes (e.g., count 3 should not be "Large" while count 2 is "Small").

        // Arrange - Use the exact filter combination from the user's bug report
        // URL: /github-copilot?from=2025-11-21&to=2026-02-19&tags=agent%20deployment%2Cdev%2Ccode%2Cmcp%2Cai%20agents%2Cmicrosoft%20foundry
        var selectedTags = new[] { "agent deployment", "dev", "code", "mcp", "ai agents", "microsoft foundry" };
        var tagsParam = string.Join(",", selectedTags.Select(Uri.EscapeDataString));

        var response = await _client.GetAsync(
            $"/api/sections/github-copilot/collections/all/tags?from=2025-11-21&to=2026-02-19&selectedTags={tagsParam}&maxTags=20",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Diagnostic: Show what we got (will help understand the data)
        if (tagCloud!.Count > 0)
        {
            var minCount = tagCloud.Min(t => t.Count);
            var maxCount = tagCloud.Max(t => t.Count);
            var ratio = maxCount / (double)minCount;
            // Only check if we have tags with very similar counts
            if (tagCloud.Count >= 5 && ratio <= 2.0)
            {
                // Counts are very similar (max is at most 2x min)
                // All tags should be same size, or at most span 2 adjacent sizes
                var sizesUsed = tagCloud.Select(t => t.Size).Distinct().ToList();
                sizesUsed.Should().HaveCountLessThanOrEqualTo(2,
                    $"When tag counts are very similar (max {maxCount} <= 2x min {minCount}), " +
                    "sizes should not span all three categories. " +
                    $"Tags: {string.Join(", ", tagCloud.Select(t => $"{t.Tag}:{t.Count}({t.Size})"))}");

                // Should not use all three sizes for very uniform data
                if (tagCloud.Count >= 8)
                {
                    sizesUsed.Should().HaveCountLessThan(3,
                        "Very similar counts should not span all size categories");
                }
            }
        }
    }

    #endregion

    #region TagsToCount Parameter Tests

    [Fact]
    public async Task GetCollectionTags_WithTagsToCount_ReturnsRequestedTagsPlusPopular()
    {
        // Arrange - Get baseline tags first (use 'all' section for more tags)
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?maxTags=10", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();
        baselineTags!.Should().HaveCountGreaterThanOrEqualTo(3, "Need at least 3 baseline tags for test");

        // Select up to 3 specific tags to count
        var requestedTags = baselineTags!.Take(3).Select(t => t.Tag).ToList();
        var tagsToCountParam = string.Join(",", requestedTags.Select(Uri.EscapeDataString));

        // Act - Request counts for those specific tags (API also fills with popular tags)
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var filteredTags = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        filteredTags.Should().NotBeNull();

        // All requested tags should be in the results
        foreach (var requestedTag in requestedTags)
        {
            filteredTags!.Should().Contain(
                t => t.Tag.Equals(requestedTag, StringComparison.OrdinalIgnoreCase),
                $"Requested tag '{requestedTag}' should always be in results");
        }

        // Results should include more tags than just the requested ones (popular fill)
        filteredTags!.Count.Should().BeGreaterThan(requestedTags.Count,
            "Should include popular tags beyond the requested tags");
    }

    [Fact]
    public async Task GetCollectionTags_WithTagsToCount_BypassesMaxTagsLimit()
    {
        // Arrange - Get baseline tags (use 'all' section for more tags)
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?maxTags=20", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();

        // Skip test if not enough tags in test data
        if (baselineTags!.Count < 6)
        {
            return; // Can't test maxTags bypass without enough tags
        }

        // Request counts for all tags, even with maxTags=5
        var tagsToCountParam = string.Join(",", baselineTags!.Select(t => Uri.EscapeDataString(t.Tag)));

        // Act - Request with low maxTags but full tagsToCount list
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?maxTags=5&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var resultTags = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        resultTags.Should().NotBeNull();

        // tagsToCount should bypass maxTags limit - should get all requested tags
        resultTags!.Count.Should().BeGreaterThanOrEqualTo(baselineTags!.Count,
            "tagsToCount parameter should bypass maxTags limit and return all requested tags");
    }

    [Fact]
    public async Task GetCollectionTags_WithTagsToCount_AndSelectedTags_ReturnsFilteredCounts()
    {
        // Arrange - Get baseline tags (use 'all' section for more tags)
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?maxTags=10", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();
        baselineTags!.Should().HaveCountGreaterThanOrEqualTo(2, "Need at least 2 baseline tags for test");

        // Use first tag as filter, request counts for remaining tags
        var filterTag = baselineTags![0].Tag;
        var tagsToCount = baselineTags!.Skip(1).Take(5).Select(t => t.Tag).ToList();
        var tagsToCountParam = string.Join(",", tagsToCount.Select(Uri.EscapeDataString));

        // Act - Get counts for specific tags, filtered by another tag
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={Uri.EscapeDataString(filterTag)}&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var filteredTags = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        filteredTags.Should().NotBeNull();

        // All returned tags should include our requested list (plus popular fill)
        foreach (var tag in tagsToCount)
        {
            filteredTags!.Should().Contain(
                t => t.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase),
                $"Requested tag '{tag}' should be in results");
        }

        // Counts should reflect intersection with the filter tag
        // (some may have count 0 if no items match both tags)
        filteredTags.Should().AllSatisfy(t =>
            t.Count.Should().BeGreaterThanOrEqualTo(0, "Counts can be 0 or positive"));
    }

    [Fact]
    public async Task GetCollectionTags_WithTagsToCount_BypassesMinUsesFilter()
    {
        // Arrange - Get baseline tags with no minUses filter (use 'all' section for more tags)
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?maxTags=20&minUses=1", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();
        baselineTags!.Should().NotBeEmpty();

        // Find a tag with low count (if available)
        var lowCountTag = baselineTags!.LastOrDefault(t => t.Count <= 2);
        if (lowCountTag == null)
        {
            // Skip test if no low-count tags exist
            return;
        }

        var tagsToCountParam = Uri.EscapeDataString(lowCountTag.Tag);

        // Act - Request with high minUses filter but including the low-count tag in tagsToCount
        var response = await _client.GetAsync($"/api/sections/all/collections/all/tags?minUses=10&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var resultTags = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        resultTags.Should().NotBeNull();

        // tagsToCount should bypass minUses filter
        resultTags!.Should().Contain(t => t.Tag.Equals(lowCountTag.Tag, StringComparison.OrdinalIgnoreCase),
            "tagsToCount parameter should bypass minUses filter for requested tags");
    }

    [Fact]
    public async Task GetCollectionTags_TagsToCount_EnsuresConsistentCountsRegardlessOfClickOrder()
    {
        // This is the key test for the bug fix:
        // When user clicks tags in different orders, the baseline tags should always
        // show consistent counts because we use tagsToCount to request exact counts.

        // Arrange - Get baseline tags (use 'all' section for more tags in test data)
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?maxTags=20", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();

        // Skip test if not enough tags in test data
        if (baselineTags!.Count < 4)
        {
            return; // Can't test symmetric counts without enough tags with intersections
        }

        // Get list of baseline tag names
        var baselineTagNames = baselineTags!.Select(t => t.Tag).ToList();
        var tagsToCountParam = string.Join(",", baselineTagNames.Select(Uri.EscapeDataString));

        // Select first tag, request counts for all baseline tags
        var selectedTag1 = baselineTags![0].Tag;
        var path1Response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={Uri.EscapeDataString(selectedTag1)}&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);
        path1Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var path1Counts = await path1Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);

        // Select second tag, request counts for all baseline tags
        var selectedTag2 = baselineTags![1].Tag;
        var path2Response = await _client.GetAsync($"/api/sections/all/collections/all/tags?tags={Uri.EscapeDataString(selectedTag2)}&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);
        path2Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var path2Counts = await path2Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);

        // Assert - When selecting tag1, the count for tag2 should equal
        // when selecting tag2, the count for tag1 (symmetric intersection)
        var tag2CountWithTag1Selected = path1Counts!
            .FirstOrDefault(t => t.Tag.Equals(selectedTag2, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;
        var tag1CountWithTag2Selected = path2Counts!
            .FirstOrDefault(t => t.Tag.Equals(selectedTag1, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;

        tag1CountWithTag2Selected.Should().Be(tag2CountWithTag1Selected,
            "Intersection counts should be symmetric regardless of selection order");
    }

    #endregion

    #region Text Search Filter Tests

    [Fact]
    public async Task GetCollectionTags_WithSearchQuery_FiltersTagsBySearchResults()
    {
        // Arrange - Get baseline tags without search filter
        var baselineResponse = await _client.GetAsync("/api/sections/all/collections/all/tags", TestContext.Current.CancellationToken);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var baselineTags = await baselineResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        baselineTags.Should().NotBeNull();
        baselineTags!.Should().NotBeEmpty();

        // Act - Get tag cloud filtered by a search query that should narrow results
        var response = await _client.GetAsync("/api/sections/all/collections/all/tags?q=copilot", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var filteredTags = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        filteredTags.Should().NotBeNull();

        // Search-filtered tag counts should be less than or equal to unfiltered counts
        // because search narrows the content set
        if (filteredTags!.Count > 0)
        {
            filteredTags.Should().AllSatisfy(item =>
            {
                item.Tag.Should().NotBeNullOrEmpty();
                item.Count.Should().BeGreaterThan(0);
            });
        }
    }

    [Fact]
    public async Task GetCollectionTags_WithSearchQueryAndTags_CombinesFilters()
    {
        // Arrange - Combine search query with tag filter

        // Act - Get tag cloud with both search and tag filters
        var response = await _client.GetAsync("/api/sections/all/collections/all/tags?q=copilot&tags=ai", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        // Counts should reflect items matching BOTH search query AND selected tag
        tagCloud!.Should().AllSatisfy(item =>
        {
            item.Tag.Should().NotBeNullOrEmpty();
            item.Count.Should().BeGreaterThanOrEqualTo(0);
        });
    }

    [Fact]
    public async Task GetCollectionTags_WithSearchQuery_ReducesTagCounts()
    {
        // Arrange - Get unfiltered tag cloud with lastDays=0 to disable date filtering.
        // This ensures the test uses ALL test data (including older items without "copilot")
        // and isn't affected by the default 90-day window as test data ages.
        var unfilteredResponse = await _client.GetAsync("/api/sections/all/collections/all/tags?lastDays=0", TestContext.Current.CancellationToken);
        unfilteredResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var unfilteredTags = await unfilteredResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        unfilteredTags.Should().NotBeNull();
        unfilteredTags!.Should().NotBeEmpty();

        // Build tagsToCount from unfiltered tags so we compare same set
        var tagsToCountParam = string.Join(",", unfilteredTags!.Select(t => Uri.EscapeDataString(t.Tag)));

        // Act - Get tag cloud with a specific search query + tagsToCount (also lastDays=0)
        var filteredResponse = await _client.GetAsync($"/api/sections/all/collections/all/tags?q=copilot&lastDays=0&tagsToCount={tagsToCountParam}", TestContext.Current.CancellationToken);
        filteredResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var filteredTags = await filteredResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        filteredTags.Should().NotBeNull();

        // Search-filtered tag counts should be <= unfiltered counts (search narrows the content set)
        var unfilteredLookup = unfilteredTags!.ToDictionary(t => t.Tag, t => t.Count, StringComparer.OrdinalIgnoreCase);

        filteredTags!.Should().AllSatisfy(filteredTag =>
        {
            if (unfilteredLookup.TryGetValue(filteredTag.Tag, out var unfilteredCount))
            {
                filteredTag.Count.Should().BeLessThanOrEqualTo(unfilteredCount,
                    $"Search-filtered count for '{filteredTag.Tag}' should not exceed unfiltered count");
            }
        });

        // At least one tag count must be strictly less than unfiltered —
        // proving that search actually narrowed the content set
        var hasReducedCount = filteredTags!.Any(filteredTag =>
            unfilteredLookup.ContainsKey(filteredTag.Tag) &&
            filteredTag.Count < unfilteredLookup[filteredTag.Tag]);

        hasReducedCount.Should().BeTrue(
            "Search should reduce at least one tag count compared to unfiltered results");
    }

    [Fact]
    public async Task GetCollectionItems_WithPrefixSearch_MatchesPartialWords()
    {
        // Arrange - Search for "thom" should match content containing "Thomas"
        // This tests FTS5 prefix matching capability

        // Act - Search for partial word "thom"
        var response = await _client.GetAsync("/api/sections/all/collections/all/items?q=thom", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().NotBeNullOrEmpty("prefix search 'thom' should match content with 'Thomas'");

        // Verify at least one item contains "Thomas" in title, excerpt, or author
        var hasMatch = result.Items.Any(item =>
            (item.Title != null && item.Title.Contains("Thomas", StringComparison.OrdinalIgnoreCase)) ||
            (item.Excerpt != null && item.Excerpt.Contains("Thomas", StringComparison.OrdinalIgnoreCase)) ||
            (item.Author != null && item.Author.Contains("Thomas", StringComparison.OrdinalIgnoreCase)));

        hasMatch.Should().BeTrue("at least one item should contain 'Thomas'");
    }

    [Fact]
    public async Task GetCollectionItems_WithPrefixSearch_MatchesDifferentPrefixLengths()
    {
        // Arrange - Test various prefix lengths for "copilot"

        // Act - Search with 3-character prefix
        var response3 = await _client.GetAsync("/api/sections/all/collections/all/items?q=cop", TestContext.Current.CancellationToken);

        // Act - Search with 4-character prefix
        var response4 = await _client.GetAsync("/api/sections/all/collections/all/items?q=copi", TestContext.Current.CancellationToken);

        // Act - Search with full word
        var responseFull = await _client.GetAsync("/api/sections/all/collections/all/items?q=copilot", TestContext.Current.CancellationToken);

        // Assert - All searches should succeed
        response3.StatusCode.Should().Be(HttpStatusCode.OK);
        response4.StatusCode.Should().Be(HttpStatusCode.OK);
        responseFull.StatusCode.Should().Be(HttpStatusCode.OK);

        var result3 = await response3.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        var result4 = await response4.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        var resultFull = await responseFull.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);

        // All prefix searches should return results
        result3!.Items.Should().NotBeEmpty("'cop' prefix should match 'copilot' content");
        result4!.Items.Should().NotBeEmpty("'copi' prefix should match 'copilot' content");
        resultFull!.Items.Should().NotBeEmpty("'copilot' full word should match content");

        // Verify results are ordering properly (all should have similar results since they match "copilot")
        result3.TotalCount.Should().BeGreaterThan(0);
        result4.TotalCount.Should().BeGreaterThan(0);
        resultFull.TotalCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task GetCollectionItems_WithATypoInTheSearch_ReturnsTheResultsOfTheClosestWordAndSaysSo()
    {
        // Act: "copilott" is nobody's word, "copilot" is in the test content
        var response = await _client.GetAsync("/api/sections/all/collections/all/items?q=copilott&lastDays=0", TestContext.Current.CancellationToken);
        var expected = await _client.GetFromJsonAsync<CollectionItemsResponse>("/api/sections/all/collections/all/items?q=copilot&lastDays=0", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result!.CorrectedQuery.Should().Be("copilot");
        result.TotalCount.Should().Be(expected!.TotalCount).And.BeGreaterThan(0);
        expected.CorrectedQuery.Should().BeNull("a query that finds something is used as typed");
    }

    [Fact]
    public async Task GetCollectionTags_WithATypoInTheSearch_CountsTheTagsOfTheClosestWord()
    {
        // Act
        var typo = await _client.GetFromJsonAsync<List<TagCloudItem>>("/api/sections/all/collections/all/tags?q=copilott&lastDays=0", TestContext.Current.CancellationToken);
        var correct = await _client.GetFromJsonAsync<List<TagCloudItem>>("/api/sections/all/collections/all/tags?q=copilot&lastDays=0", TestContext.Current.CancellationToken);

        // Assert
        typo.Should().NotBeNullOrEmpty();
        typo!.Select(t => (t.Tag, t.Count)).Should().BeEquivalentTo(correct!.Select(t => (t.Tag, t.Count)));
    }

    [Fact]
    public async Task GetCollectionItems_WithSearch_OrderedByRelevanceThenDate()
    {
        // Arrange - Search for a common term that matches multiple items

        // Act
        var response = await _client.GetAsync("/api/sections/all/collections/all/items?q=copilot", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().HaveCountGreaterThan(1, "Need multiple results to verify ordering");

        // Items with "copilot" in title should appear in the first half of results (relevance-based ordering)
        var items = result.Items.ToList();
        var titleMatchIndices = items
            .Select((item, index) => new { item, index })
            .Where(x => x.item.Title.Contains("copilot", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.index)
            .ToList();
        titleMatchIndices.Should().NotBeEmpty("Items with 'copilot' in title should appear in results");
        titleMatchIndices.First().Should().BeLessThan(items.Count / 2,
            "Title matches should rank in the first half due to relevance ordering");
    }

    #endregion

    #endregion

    #region Content Detail Endpoint Tests

    [Fact]
    public async Task GetContentDetail_WithValidSlug_ReturnsContentWithRenderedHtml()
    {
        // Arrange - Use roundups collection which links internally (not externally like news/blogs/community)
        var itemsResponse = await _client.GetAsync("/api/sections/github-copilot/collections/roundups/items", TestContext.Current.CancellationToken);
        var items = (await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
        items!.Should().NotBeEmpty();

        var testItem = items!.First();
        var slug = testItem.Slug;

        // Act
        var response = await _client.GetAsync($"/api/sections/github-copilot/collections/roundups/{slug}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await response.Content.ReadFromJsonAsync<ContentItemDetail>(TestContext.Current.CancellationToken);
        detail.Should().NotBeNull();
        detail!.Slug.Should().Be(slug);
        detail.Title.Should().NotBeNullOrEmpty();
        detail.RenderedHtml.Should().NotBeNullOrEmpty("Content should be rendered to HTML");
        detail.RenderedHtml.Should().Contain("<", "Rendered content should contain HTML tags");
    }

    [Fact]
    public async Task GetContentDetail_WithInvalidSection_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/invalid-section/collections/news/test-slug", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetContentDetail_WithInvalidCollection_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/invalid-collection/test-slug", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetContentDetail_WithInvalidSlug_ReturnsNoContent()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/news/non-existent-slug-12345", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetContentDetail_IncludesMetadata()
    {
        // Arrange - Use roundups collection which links internally (not externally like news/blogs/community)
        var itemsResponse = await _client.GetAsync("/api/sections/github-copilot/collections/roundups/items", TestContext.Current.CancellationToken);
        var items = (await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        var testItem = items!.First();

        // Act
        var response = await _client.GetAsync($"/api/sections/github-copilot/collections/roundups/{testItem.Slug}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await response.Content.ReadFromJsonAsync<ContentItemDetail>(TestContext.Current.CancellationToken);
        detail.Should().NotBeNull();

        // Verify all metadata is populated
        detail!.Slug.Should().NotBeNullOrEmpty();
        detail.Title.Should().NotBeNullOrEmpty();
        detail.Author.Should().NotBeNullOrEmpty();
        detail.DateEpoch.Should().BeGreaterThan(0);
        detail.CollectionName.Should().Be("roundups");
        detail.Tags.Should().NotBeNull();
        detail.Excerpt.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GetContentDetail_ReturnsDetailForInternalContent()
    {
        // Arrange - Use roundups collection which links internally (not externally like news/blogs/community)
        var itemsResponse = await _client.GetAsync("/api/sections/github-copilot/collections/roundups/items", TestContext.Current.CancellationToken);
        var items = (await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        var testItem = items!.First();

        // Act
        var response = await _client.GetAsync($"/api/sections/github-copilot/collections/roundups/{testItem.Slug}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var detail = await response.Content.ReadFromJsonAsync<ContentItemDetail>(TestContext.Current.CancellationToken);
        detail.Should().NotBeNull();
    }

    [Fact]
    public async Task GetContentDetail_WithExternalUrl_ReturnsDetailForSummaryRendering()
    {
        // External collections (news, blogs, community) link to original sources, but the detail
        // endpoint still returns the item so the Web layer can render a summary + link to the source.

        // Arrange - Get a news item (external collection)
        var itemsResponse = await _client.GetAsync("/api/sections/ai/collections/news/items", TestContext.Current.CancellationToken);
        var items = (await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        var testItem = items!.First();

        // Verify it's actually an external item
        testItem.LinksExternally().Should().BeTrue("News items should link externally");

        // Act - Access detail endpoint
        var response = await _client.GetAsync($"/api/sections/ai/collections/news/{testItem.Slug}", TestContext.Current.CancellationToken);

        // Assert - Should return 200 with the item so the Web layer can render a summary and CTA link
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "external collections should still return detail data so a summary can be rendered at the canonical URL");

        var detail = await response.Content.ReadFromJsonAsync<ContentItemDetail>(TestContext.Current.CancellationToken);
        detail.Should().NotBeNull();
        detail!.Slug.Should().Be(testItem.Slug);
        detail.Excerpt.Should().NotBeNullOrEmpty();
        detail.ExternalUrl.Should().NotBeNullOrEmpty();
        detail.RenderedHtml.Should().BeNull("external detail pages render a summary instead of the full article body");
    }

    /// <summary>
    /// INTEGRATION TEST: Verify pagination with tag filters works correctly
    /// This test validates the fix for the bug where batch loading + tag filtering was broken
    /// </summary>
    [Fact]
    public async Task GetCollectionItems_WithTagFilter_PaginatesCorrectly()
    {
        // Arrange - Use "AI" tag which exists in test data (25 items per TestDataConstants)
        // lastDays=0 bypasses the default 90-day date filter to include all test data
        const string Tag = "AI";
        const int PageSize = 10;  // Smaller page size to test pagination with test data

        // First, get total count by requesting all items with this tag
        var allItemsResponse = await _client.GetAsync($"/api/sections/all/collections/all/items?tags={Tag}&take=100&lastDays=0", TestContext.Current.CancellationToken);
        allItemsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var allItems = (await allItemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        var totalCount = allItems!.Count;

        // Verify we have enough items to test pagination
        totalCount.Should().Be(TestDataConstants.FilteredByAiTotalCount, "AI tag should match expected test data count");
        totalCount.Should().BeGreaterThan(PageSize, "should have enough items to require pagination");

        // Act - Fetch first batch (skip=0, take=10)
        var batch1Response = await _client.GetAsync($"/api/sections/all/collections/all/items?tags={Tag}&skip=0&take={PageSize}&lastDays=0", TestContext.Current.CancellationToken);
        batch1Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch1 = (await batch1Response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Act - Fetch second batch (skip=10, take=10)
        var batch2Response = await _client.GetAsync($"/api/sections/all/collections/all/items?tags={Tag}&skip={PageSize}&take={PageSize}&lastDays=0", TestContext.Current.CancellationToken);
        batch2Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch2 = (await batch2Response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Act - Fetch third batch (skip=20, take=10) to get remaining items
        var batch3Response = await _client.GetAsync($"/api/sections/all/collections/all/items?tags={Tag}&skip={PageSize * 2}&take={PageSize}&lastDays=0", TestContext.Current.CancellationToken);
        batch3Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch3 = (await batch3Response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Assert - Batches should work correctly
        batch1.Should().NotBeNull();
        batch2.Should().NotBeNull();
        batch3.Should().NotBeNull();

        batch1!.Should().HaveCount(PageSize, "first batch should contain exactly 10 items");
        batch1.Should().OnlyContain(item => item.Tags.Any(t => t.Contains("ai", StringComparison.OrdinalIgnoreCase)),
            "all items in batch 1 should have AI in their tags");

        batch2!.Should().HaveCount(PageSize, "second batch should contain exactly 10 items");
        batch2.Should().OnlyContain(item => item.Tags.Any(t => t.Contains("ai", StringComparison.OrdinalIgnoreCase)),
            "all items in batch 2 should have AI in their tags");

        var expectedBatch3Count = totalCount - (PageSize * 2);
        batch3!.Should().HaveCount(expectedBatch3Count, $"third batch should contain {expectedBatch3Count} remaining items");
        batch3.Should().OnlyContain(item => item.Tags.Any(t => t.Contains("ai", StringComparison.OrdinalIgnoreCase)),
            "all items in batch 3 should have AI in their tags");

        // Verify no duplicate items between batches
        var batch1Slugs = batch1.Select(i => i.Slug).ToHashSet();
        var batch2Slugs = batch2.Select(i => i.Slug).ToHashSet();
        var batch3Slugs = batch3.Select(i => i.Slug).ToHashSet();

        batch1Slugs.Should().NotIntersectWith(batch2Slugs, "batches 1 and 2 should not contain duplicate items");
        batch1Slugs.Should().NotIntersectWith(batch3Slugs, "batches 1 and 3 should not contain duplicate items");
        batch2Slugs.Should().NotIntersectWith(batch3Slugs, "batches 2 and 3 should not contain duplicate items");

        // Verify combined count matches total
        (batch1.Count + batch2.Count + batch3.Count).Should().Be(totalCount,
            "combined batches should equal total items with tag filter");
    }

    #endregion

    #region Tag Cloud Tests

    [Fact]
    public async Task GetCollectionTags_WithMultiWordTagFilters_ShouldReturnSymmetricCounts()
    {
        // This test verifies the bug fix for tag count symmetry when using multi-word tags as filters
        // Bug scenario: Tag counts differ based on which tags are clicked first
        // 
        // Test data setup (in TestCollections):
        // - 1 item with all 4 tags: [Copilot Coding Agent, VS Code, Agent Mode, Pull Requests]
        // - 1 item with 3 tags: [Copilot Coding Agent, VS Code, Agent Mode] (missing Pull Requests)
        // - 1 item with 3 tags: [Copilot Coding Agent, VS Code, Pull Requests] (missing Agent Mode)
        // - 1 item with 2 tags: [Copilot Coding Agent, VS Code]
        //
        // Expected behavior:
        // Path 1: Filter by [Copilot Coding Agent, VS Code, Agent Mode] → Pull Requests count = 1
        // Path 2: Filter by [Copilot Coding Agent, VS Code, Pull Requests] → Agent Mode count = 1
        // Both represent the same intersection, so counts must be equal (symmetric).

        var tag1 = "Copilot Coding Agent";
        var tag2 = "VS Code";
        var tag3 = "Agent Mode";
        var tag4 = "Pull Requests";

        // Act - Path 1: Filter by tag1, tag2, tag3 and get tag4's count
        var path1Response = await _client.GetAsync($"/api/sections/github-copilot/collections/all/tags?maxTags=50&minUses=1&tags={Uri.EscapeDataString(tag1)},{Uri.EscapeDataString(tag2)},{Uri.EscapeDataString(tag3)}", TestContext.Current.CancellationToken);
        path1Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var path1Tags = await path1Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        path1Tags.Should().NotBeNull();

        var tag4CountInPath1 = path1Tags!.FirstOrDefault(t => t.Tag.Equals(tag4, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;

        // Act - Path 2: Filter by tag1, tag2, tag4 and get tag3's count
        var path2Response = await _client.GetAsync($"/api/sections/github-copilot/collections/all/tags?maxTags=50&minUses=1&tags={Uri.EscapeDataString(tag1)},{Uri.EscapeDataString(tag2)},{Uri.EscapeDataString(tag4)}", TestContext.Current.CancellationToken);
        path2Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var path2Tags = await path2Response.Content.ReadFromJsonAsync<List<TagCloudItem>>(TestContext.Current.CancellationToken);
        path2Tags.Should().NotBeNull();

        var tag3CountInPath2 = path2Tags!.FirstOrDefault(t => t.Tag.Equals(tag3, StringComparison.OrdinalIgnoreCase))?.Count ?? 0;

        // Assert - Both paths should return the same count (symmetric intersection)
        // With the bug fix, both should return 1 (one item has all 4 tags)
        tag4CountInPath1.Should().Be(tag3CountInPath2,
            "Tag counts should be symmetric. " +
            $"Filtering by [{tag1}, {tag2}, {tag3}] and counting {tag4} should equal " +
            $"filtering by [{tag1}, {tag2}, {tag4}] and counting {tag3}. " +
            $"Both represent the intersection of all 4 tags. " +
            $"Path1={tag4CountInPath1}, Path2={tag3CountInPath2}");

        // Verify the expected count is 1 (one item with all 4 tags exists in test data)
        tag4CountInPath1.Should().Be(1, "Test data includes 1 item with all 4 tags");
        tag3CountInPath2.Should().Be(1, "Test data includes 1 item with all 4 tags");
    }

    #endregion

    #region Content Items - Date Range Filtering

    [Fact]
    public async Task GetCollectionItems_WithDateRange_ReturnsFilteredItems()
    {
        // Arrange - Use a date range that should include some items
        var fromDate = DateTimeOffset.UtcNow.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Act
        var response = await _client.GetAsync($"/api/sections/all/collections/all/items?from={fromDate}&to={toDate}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
    }

    [Fact]
    public async Task GetCollectionItems_WithInvalidFromDate_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/all/collections/all/items?from=not-a-date", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithTimeComponentInToDate_NormalizesToEndOfDay()
    {
        // Arrange - an explicit 'to' with a time component should still be treated as the whole
        // day (not truncated), so it must return the same total as the plain date-only 'to'.
        var fromDate = DateTimeOffset.UtcNow.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDateOnly = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toWithTime = $"{toDateOnly}T00:00:01Z";

        // Act
        var dayPrecisionResponse = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?from={fromDate}&to={toDateOnly}", TestContext.Current.CancellationToken);
        var timeComponentResponse = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?from={fromDate}&to={toWithTime}", TestContext.Current.CancellationToken);

        // Assert
        dayPrecisionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        timeComponentResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var dayPrecisionResult = await dayPrecisionResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        var timeComponentResult = await timeComponentResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);

        timeComponentResult!.TotalCount.Should().Be(dayPrecisionResult!.TotalCount,
            "an explicit time component in 'to' should be normalized to end-of-day, not cut off same-day results");
    }

    [Fact]
    public async Task GetCollectionItems_WithInvalidToDate_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/all/collections/all/items?to=invalid", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithDateRangeAndTags_CombinesFilters()
    {
        // Arrange - Combine tags and date range
        const string Tag = "AI";
        var fromDate = DateTimeOffset.UtcNow.AddDays(-365).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Act
        var response = await _client.GetAsync($"/api/sections/all/collections/all/items?tags={Tag}&from={fromDate}&to={toDate}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        items.Should().NotBeNull();
        items!.Should().OnlyContain(item =>
            item.Tags.Any(t => t.Contains("ai", StringComparison.OrdinalIgnoreCase)),
            "all items should have AI in their tags");
    }

    [Fact]
    public async Task GetCollectionItems_WithDateRangeAndPagination_WorksCorrectly()
    {
        // Arrange
        var fromDate = DateTimeOffset.UtcNow.AddYears(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const int PageSize = 5;

        // Act - Get first page
        var batch1Response = await _client.GetAsync($"/api/sections/all/collections/all/items?from={fromDate}&to={toDate}&skip=0&take={PageSize}", TestContext.Current.CancellationToken);
        batch1Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch1 = (await batch1Response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Act - Get second page
        var batch2Response = await _client.GetAsync($"/api/sections/all/collections/all/items?from={fromDate}&to={toDate}&skip={PageSize}&take={PageSize}", TestContext.Current.CancellationToken);
        batch2Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var batch2 = (await batch2Response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // Assert
        batch1.Should().NotBeNull();
        batch1!.Should().HaveCount(PageSize, "first batch should have requested page size");

        batch2.Should().NotBeNull();

        // Verify no overlap
        var batch1Slugs = batch1.Select(i => i.Slug).ToHashSet();
        var batch2Slugs = batch2!.Select(i => i.Slug).ToHashSet();
        batch1Slugs.Overlaps(batch2Slugs).Should().BeFalse("batches should not contain duplicate items");
    }

    [Fact]
    public async Task GetCollectionItems_FromDateTakesPrecedenceOverLastDays()
    {
        // Arrange - from/to should take precedence over lastDays
        var fromDate = DateTimeOffset.UtcNow.AddYears(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Act - Provide both from/to and lastDays
        var responseWithFromTo = await _client.GetAsync($"/api/sections/all/collections/all/items?from={fromDate}&to={toDate}&lastDays=7", TestContext.Current.CancellationToken);
        var responseWithLastDays = await _client.GetAsync("/api/sections/all/collections/all/items?lastDays=7", TestContext.Current.CancellationToken);

        // Assert
        responseWithFromTo.StatusCode.Should().Be(HttpStatusCode.OK);
        responseWithLastDays.StatusCode.Should().Be(HttpStatusCode.OK);

        var itemsWithFromTo = (await responseWithFromTo.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        var itemsWithLastDays = (await responseWithLastDays.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();

        // from/to with 2 years should return more (or equal) items than lastDays=7
        itemsWithFromTo!.Count.Should().BeGreaterThanOrEqualTo(itemsWithLastDays!.Count,
            "from/to with 2 years range should include at least as many items as lastDays=7");
    }

    [Fact]
    public async Task GetCollectionItems_WithTagsAndSearch_ReturnsItemsMatchingBoth()
    {
        // Arrange - The fts-test blog post has AI tag and contains "TechHubSpecialKeyword"
        // Multiple newer posts also have the AI tag but do NOT contain "TechHubSpecialKeyword"
        // Bug scenario: tag subquery LIMIT may exclude the older fts-test post before FTS filter runs
        // lastDays=0 bypasses the default 90-day date filter to include older test data
        const string Tag = "ai";
        const string SearchQuery = "TechHubSpecialKeyword";

        // Use a small take to ensure the FTS-matching item (date 2024-01-11) falls outside
        // the first N AI-tagged items sorted by date desc (there are 15+ newer AI-tagged items)
        const int SmallTake = 5;

        // First verify: search without tags finds the item
        var searchOnlyResponse = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?q={SearchQuery}&lastDays=0",
            TestContext.Current.CancellationToken);
        searchOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var searchOnlyItems = (await searchOnlyResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        searchOnlyItems.Should().NotBeNull();
        searchOnlyItems!.Should().Contain(
            item => item.Slug == "fts-test",
            "search-only query should find the FTS test post");

        // Verify: tag filter without search finds AI-tagged items including fts-test
        var tagOnlyResponse = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?tags={Tag}&take=50&lastDays=0",
            TestContext.Current.CancellationToken);
        tagOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var tagOnlyItems = (await tagOnlyResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        tagOnlyItems.Should().NotBeNull();
        tagOnlyItems!.Should().Contain(
            item => item.Slug == "fts-test",
            "tag-only query should find the FTS test post with AI tag");

        // Act - Combined query with tags AND search using small take
        // The tag subquery returns the top N newest AI-tagged items — fts-test is older
        // and falls outside this window, so FTS finds nothing among the returned items
        var combinedResponse = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?tags={Tag}&q={SearchQuery}&take={SmallTake}&lastDays=0",
            TestContext.Current.CancellationToken);

        // Assert - Combined query should find items matching BOTH tag AND search
        combinedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var combinedItems = (await combinedResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken))?.Items?.ToList();
        combinedItems.Should().NotBeNull();
        combinedItems!.Should().NotBeEmpty(
            "items matching both tag filter AND search query should be returned, " +
            "regardless of pagination — the tag subquery LIMIT must not exclude FTS matches");
        combinedItems.Should().Contain(
            item => item.Slug == "fts-test",
            "the FTS test post has AI tag AND contains TechHubSpecialKeyword");
    }

    #endregion

    #region Input Validation Tests

    [Theory]
    [InlineData("/api/sections/%23skiptohere/collections/all/tags")]
    [InlineData("/api/sections/pp.php/collections/all/tags")]
    [InlineData("/api/sections/admin%2Fpasswd/collections/all/tags")]
    [InlineData("/api/sections/ai/collections/pp.php/tags")]
    [InlineData("/api/sections/ai/collections/%23anchor/tags")]
    public async Task GetCollectionTags_WithMaliciousPathParameters_ReturnsBadRequest(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert - Should be rejected before hitting the repository
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/sections/%23skiptohere")]
    [InlineData("/api/sections/pp.php")]
    [InlineData("/api/sections/has space")]
    [InlineData("/api/sections/has_underscore")]
    public async Task GetSectionByName_WithInvalidFormat_ReturnsBadRequest(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/sections/ai/collections/pp.php")]
    [InlineData("/api/sections/ai/collections/has space")]
    public async Task GetSectionCollection_WithInvalidCollectionFormat_ReturnsBadRequest(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/sections/ai/collections/news/items")]
    [InlineData("/api/sections/github-copilot/collections/all/tags")]
    [InlineData("/api/sections/all/collections/all/items")]
    [InlineData("/api/sections/UPPER")]                                // uppercase is valid format
    [InlineData("/api/sections/ai/collections/HAS-UPPER")]            // uppercase is valid format
    public async Task Endpoints_WithValidPathParameters_AcceptsRequest(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert - Should NOT be rejected by validation (may be 200 or 404 depending on data)
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/sections/AI")]
    [InlineData("/api/sections/Ai")]
    public async Task GetSectionByName_WithUppercaseName_ReturnsSameAsLowercase(string url)
    {
        // Act
        var uppercaseResponse = await _client.GetAsync(url, TestContext.Current.CancellationToken);
        var lowercaseResponse = await _client.GetAsync("/api/sections/ai", TestContext.Current.CancellationToken);

        // Assert - case-insensitive: uppercase and lowercase resolve to the same section
        uppercaseResponse.StatusCode.Should().Be(lowercaseResponse.StatusCode);
    }

    [Theory]
    [InlineData("/api/sections/AI/collections/news")]
    [InlineData("/api/sections/ai/collections/NEWS")]
    [InlineData("/api/sections/AI/collections/NEWS")]
    public async Task GetSectionCollection_WithUppercaseName_ReturnsSameAsLowercase(string url)
    {
        // Act
        var uppercaseResponse = await _client.GetAsync(url, TestContext.Current.CancellationToken);
        var lowercaseResponse = await _client.GetAsync("/api/sections/ai/collections/news", TestContext.Current.CancellationToken);

        // Assert - case-insensitive: uppercase and lowercase resolve to the same collection
        uppercaseResponse.StatusCode.Should().Be(lowercaseResponse.StatusCode);
    }

    [Theory]
    [InlineData("/api/sections/ai/collections/news/script%3Calert%3E")]
    [InlineData("/api/sections/ai/collections/news/file.php")]
    public async Task GetContentDetail_WithMaliciousSlug_ReturnsBadRequest(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/sections/../etc/collections/all/tags")]
    [InlineData("/api/sections/ai/collections/../evil")]
    [InlineData("/api/sections/ai/collections/news/../../etc/passwd")]
    public async Task Endpoints_WithPathTraversal_DoNotSucceed(string url)
    {
        // Act
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);

        // Assert - Path traversal resolved by HTTP framework before routing; 400 or 404 both acceptable
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    #endregion

    #region Cross-Section Item Exclusion Tests

    [Fact]
    public async Task GetCollectionTags_TagCloudCount_ExcludesCrossSectionItems_WhenSectionSpecified()
    {
        // This test verifies the fix for the tag count mismatch bug:
        // A cross-section item (primary_section_name='all') appears in ALL section tag clouds
        // via the sections_bitmask, but is excluded from section-specific content results
        // by the primary_section_name != 'all' filter. Without the fix, clicking a tag
        // that shows count N would show fewer than N items on the filtered page.
        //
        // After the fix, BuildTagCountFilters excludes cross-section items when a specific
        // section is requested, making tag counts consistent with filtered content results.

        const string CrossSectionSlug = "tc-cross-section-ghc-tag-count";
        const string GhcOnlySlug = "tc-ghc-only-tag-count";
        const string CrossSectionUrl = "https://example.com/tc-cross-section-ghc-tag-count";
        const string GhcOnlyUrl = "https://example.com/tc-ghc-only-tag-count";
        // Unique tag word unlikely to exist in any real test data
        const string UniqueTagWord = "ghcxsectagexclusiontest";
        const long TestDateEpoch = 1700000000L; // 2023-11-14, well within any date range with lastDays=0

        // Arrange — seed one cross-section item (primary_section_name='all', bitmask=127)
        // and one GHC-specific item (primary_section_name='github-copilot', bitmask=16)
        // Both tagged with the unique test tag.
        using (var scope = _factory.Services.CreateScope())
        {
            var connection = scope.ServiceProvider.GetRequiredService<IDbConnection>();

            await connection.ExecuteAsync(
                @"INSERT INTO content_items
                    (slug, collection_name, title, content, excerpt, date_epoch,
                     primary_section_name, external_url, author, feed_name,
                     tags_csv, is_ai, is_azure, is_dotnet, is_devops, is_github_copilot,
                     is_ml, is_security, sections_bitmask, content_hash)
                  VALUES
                    (@CrossSlug, 'blogs', 'TC Cross Section Item', '# Cross', 'Cross excerpt',
                     @Epoch, 'all', @CrossUrl, 'Author', 'Test Feed',
                     @TagsCsv, TRUE, TRUE, TRUE, TRUE, TRUE, TRUE, TRUE, 127, 'tccrossxsechash'),
                    (@GhcSlug, 'blogs', 'TC GHC Only Item', '# GHC', 'GHC excerpt',
                     @Epoch, 'github-copilot', @GhcUrl, 'Author', 'Test Feed',
                     @TagsCsv, FALSE, FALSE, FALSE, FALSE, TRUE, FALSE, FALSE, 16, 'tcghconlyhash')
                  ON CONFLICT (collection_name, slug) DO NOTHING",
                new
                {
                    CrossSlug = CrossSectionSlug,
                    GhcSlug = GhcOnlySlug,
                    CrossUrl = CrossSectionUrl,
                    GhcUrl = GhcOnlyUrl,
                    TagsCsv = $",{UniqueTagWord},",
                    Epoch = TestDateEpoch
                });

            // Seed content_tags_expanded rows for both items
            await connection.ExecuteAsync(
                @"INSERT INTO content_tags_expanded
                    (collection_name, slug, tag_word, tag_display, is_full_tag,
                     date_epoch, is_ai, is_azure, is_dotnet, is_devops, is_github_copilot,
                     is_ml, is_security, sections_bitmask)
                  VALUES
                    ('blogs', @CrossSlug, @TagWord, @TagDisplay, TRUE,
                     @Epoch, TRUE, TRUE, TRUE, TRUE, TRUE, TRUE, TRUE, 127),
                    ('blogs', @GhcSlug, @TagWord, @TagDisplay, TRUE,
                     @Epoch, FALSE, FALSE, FALSE, FALSE, TRUE, FALSE, FALSE, 16)
                  ON CONFLICT DO NOTHING",
                new
                {
                    CrossSlug = CrossSectionSlug,
                    GhcSlug = GhcOnlySlug,
                    TagWord = UniqueTagWord,
                    TagDisplay = UniqueTagWord,
                    Epoch = TestDateEpoch
                });
        }

        // Act 1 — get the tag cloud count for the unique tag in the github-copilot section
        // lastDays=0 disables date filtering so both seeded items are in scope
        var tagCloudResponse = await _client.GetAsync(
            $"/api/sections/github-copilot/collections/all/tags?tagsToCount={Uri.EscapeDataString(UniqueTagWord)}&lastDays=0",
            TestContext.Current.CancellationToken);
        tagCloudResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var tagCloud = await tagCloudResponse.Content.ReadFromJsonAsync<List<TagCloudItem>>(
            TestContext.Current.CancellationToken);
        tagCloud.Should().NotBeNull();

        var testTagEntry = tagCloud!.FirstOrDefault(t =>
            t.Tag.Equals(UniqueTagWord, StringComparison.OrdinalIgnoreCase));
        testTagEntry.Should().NotBeNull(
            $"tag '{UniqueTagWord}' should appear in the tag cloud for github-copilot section");

        // Assert 1 — tag cloud count should be 1 (cross-section item excluded)
        testTagEntry!.Count.Should().Be(1,
            "cross-section items (primary_section_name='all') should be excluded from " +
            "section-specific tag cloud counts, matching what the items endpoint returns");

        // Act 2 — get content items filtered by the unique tag in the github-copilot section
        var itemsResponse = await _client.GetAsync(
            $"/api/sections/github-copilot/collections/all/items?tags={Uri.EscapeDataString(UniqueTagWord)}&lastDays=0",
            TestContext.Current.CancellationToken);
        itemsResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var items = await itemsResponse.Content.ReadFromJsonAsync<CollectionItemsResponse>(
            TestContext.Current.CancellationToken);
        items.Should().NotBeNull();

        // Assert 2 — items count matches tag cloud count (both = 1)
        items!.TotalCount.Should().Be(1,
            "content items query excludes primary_section_name='all' items; " +
            "tag cloud count must match this to avoid misleading counts in the UI");
        items.Items.Should().Contain(i => i.Slug == GhcOnlySlug,
            "the GHC-specific item should be returned");
        items.Items.Should().NotContain(i => i.Slug == CrossSectionSlug,
            "the cross-section item should be excluded");
    }

    #endregion

    #region Query Parameter Validation Tests

    [Fact]
    public async Task GetCollectionItems_WithExcessiveSearchQuery_ReturnsBadRequest()
    {
        // Arrange - Search query exceeding 200 characters
        var longQuery = new string('a', 201);

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/items?q={longQuery}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithMaxLengthSearchQuery_Succeeds()
    {
        // Arrange - Search query at exactly 200 characters (the limit)
        var maxQuery = new string('a', 200);

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/items?q={maxQuery}", TestContext.Current.CancellationToken);

        // Assert - Should not be rejected by validation
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionTags_WithExcessiveSearchQuery_ReturnsBadRequest()
    {
        // Arrange - Search query exceeding 200 characters on the tags endpoint
        var longQuery = new string('a', 201);

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/tags?q={longQuery}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithTooManyTags_ReturnsBadRequest()
    {
        // Arrange - More than 20 tags
        var tags = string.Join(",", Enumerable.Range(1, 21).Select(i => $"tag{i}"));

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/items?tags={tags}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithExactly20Tags_DoesNotReturnBadRequest()
    {
        // Arrange - Exactly 20 tags (the limit)
        var tags = string.Join(",", Enumerable.Range(1, 20).Select(i => $"tag{i}"));

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/items?tags={tags}", TestContext.Current.CancellationToken);

        // Assert - Should not be rejected by validation
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithTagExceeding100Chars_ReturnsBadRequest()
    {
        // Arrange - A single tag exceeding 100 characters
        var longTag = new string('a', 101);

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/items?tags={longTag}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionTags_WithTooManyTags_ReturnsBadRequest()
    {
        // Arrange - More than 20 tags on the tags endpoint
        var tags = string.Join(",", Enumerable.Range(1, 21).Select(i => $"tag{i}"));

        // Act
        var response = await _client.GetAsync($"/api/sections/ai/collections/all/tags?tags={tags}", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithNegativeLastDays_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/items?lastDays=-1", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithZeroLastDays_DisablesDateFiltering()
    {
        // Act - lastDays=0 is valid: it disables date filtering
        var response = await _client.GetAsync("/api/sections/ai/collections/all/items?lastDays=0", TestContext.Current.CancellationToken);

        // Assert - Should NOT be rejected
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithExcessiveLastDays_ReturnsBadRequest()
    {
        // Act - lastDays > 3650 (10 years)
        var response = await _client.GetAsync("/api/sections/ai/collections/all/items?lastDays=3651", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionItems_WithValidLastDays_DoesNotReturnBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/items?lastDays=30", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionTags_WithNegativeLastDays_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/tags?lastDays=-1", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetCollectionTags_WithExcessiveLastDays_ReturnsBadRequest()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/ai/collections/all/tags?lastDays=3651", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Exact Title Match Tests

    [Fact]
    public async Task GetCollectionItems_WithExactTrue_MatchesExactTitle()
    {
        // Arrange - Use a known title from test data
        const string ExactTitle = "Specific News Item for Collection Test";

        // Act
        var response = await _client.GetAsync(
            $"/api/sections/ai/collections/all/items?q={Uri.EscapeDataString(ExactTitle)}&exact=true",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().NotBeEmpty("exact phrase match should find the item");
        result.Items.Should().AllSatisfy(item =>
        {
            item.Title.Should().ContainEquivalentOf(ExactTitle, "all returned items must contain the exact phrase");
        });
    }

    [Fact]
    public async Task GetCollectionItems_WithExactTrue_MatchesByPhrase()
    {
        // Arrange - Use part of a known title: "Specific News Item" is contained in
        // "Specific News Item for Collection Test", so it SHOULD match (phrase containment).
        const string Phrase = "Specific News Item";

        // Act
        var response = await _client.GetAsync(
            $"/api/sections/ai/collections/all/items?q={Uri.EscapeDataString(Phrase)}&exact=true",
            TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();

        // The full-title item must appear because it contains the phrase
        result!.Items.Should().Contain(
            item => item.Title.Contains(Phrase, StringComparison.OrdinalIgnoreCase),
            "exact phrase match should return items whose title contains the search phrase");

        // Every returned item must contain the phrase in its title
        result.Items.Should().AllSatisfy(item =>
        {
            item.Title.Should().ContainEquivalentOf(Phrase,
                "exact phrase mode only returns items whose title contains the entire query phrase");
        });
    }

    [Fact]
    public async Task GetCollectionItems_WithExactTrueAndNoQuery_BehavesLikeNormalRequest()
    {
        // Arrange - exact=true without q should NOT bypass normal date/tag filters
        // Normal requests apply a default date range (lastDays filter), so they typically return
        // fewer items than an unrestricted query. Verify items are returned (endpoint works)
        // and that the request succeeds without treating it as an exact search.

        // Act - exact=true but no q parameter
        var response = await _client.GetAsync(
            "/api/sections/ai/collections/all/items?exact=true",
            TestContext.Current.CancellationToken);

        // Assert - should succeed with normal filtering applied
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        // TotalCount reflects filtered results (default date range), not an unfiltered dump
        result!.TotalCount.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task GetCollectionItems_WithExactTrueAndNoQuery_RespectsDateFilter()
    {
        // exact=true without q must NOT bypass the date range filter.
        // Request with a very old date range should return 0 items when exact mode is inactive.
        var response = await _client.GetAsync(
            "/api/sections/ai/collections/all/items?exact=true&from=2000-01-01&to=2000-01-02",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().BeEmpty("no items existed in year 2000, so the date filter must be active");
    }

    [Fact]
    public async Task GetCollectionItems_WithExactTrue_IgnoresDateAndTagFilters()
    {
        // When exact=true with a valid query, date and tag filters should be ignored so
        // the exact-title match returns results regardless of date or tag constraints.
        const string ExactTitle = "Specific News Item for Collection Test";

        // Use a date range that excludes the item (it is dated 2025-01-01)
        var response = await _client.GetAsync(
            $"/api/sections/ai/collections/all/items?q={Uri.EscapeDataString(ExactTitle)}&exact=true&from=2026-01-01&to=2026-12-31&tags=nonexistent-tag",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Items.Should().NotBeEmpty(
            "exact title match ignores date and tag filters, so the item should still be returned");
        result.Items.Should().AllSatisfy(item =>
        {
            item.Title.Should().Be(ExactTitle);
        });
    }

    #endregion
}

public class ContentEndpointsEmptyQueryTests : IClassFixture<TechHubIntegrationTestApiFactory>
{
    private readonly HttpClient _client;

    public ContentEndpointsEmptyQueryTests(TechHubIntegrationTestApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _client = factory.CreateClient();
    }

    [Theory]
    [InlineData("C%23", "")]
    [InlineData("%21", "&tags=AI")]
    public async Task GetCollectionItems_QueryWithoutUsableTerms_MatchesUnfilteredRequest(string query, string tags)
    {
        var baseline = await _client.GetFromJsonAsync<CollectionItemsResponse>(
            $"/api/sections/all/collections/all/items?lastDays=0{tags}",
            TestContext.Current.CancellationToken);

        var response = await _client.GetAsync(
            $"/api/sections/all/collections/all/items?lastDays=0&q={query}{tags}",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<CollectionItemsResponse>(TestContext.Current.CancellationToken);
        baseline.Should().NotBeNull();
        baseline!.Items.Should().NotBeEmpty();
        result.Should().NotBeNull();
        result!.TotalCount.Should().Be(baseline.TotalCount);
        result.Items.Select(item => item.Slug).Should().Equal(baseline.Items.Select(item => item.Slug));
    }
}
