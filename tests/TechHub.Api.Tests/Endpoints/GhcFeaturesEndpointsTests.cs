using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using TechHub.Api.Tests.TestSupport;
using TechHub.Core.Interfaces;
using TechHub.Core.Models;
using TechHub.Core.Models.Admin;
using TechHub.Core.Models.ContentProcessing;

namespace TechHub.Api.Tests.Endpoints;

/// <summary>
/// Integration tests for GET /api/sections/{sectionName}/features: catalog features with content and a timeline event.
/// The test collections hold the ghc-features videos, which the test seeding turns into GitHub Copilot features with a thumbnail video.
/// </summary>
public class GhcFeaturesEndpointsTests : IClassFixture<TechHubIntegrationTestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TechHubIntegrationTestApiFactory _factory;

    public GhcFeaturesEndpointsTests(TechHubIntegrationTestApiFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task GetSectionFeatures_ForGitHubCopilot_ReturnsFeaturesThatAllHaveContent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var products = await _client.GetFromJsonAsync<List<ProductSummary>>("/api/admin/products", ct);
        var productId = products!.Single(p => p.Name == "GitHub Copilot").Id;
        var overview = await _client.GetFromJsonAsync<ProductFeatureOverview>($"/api/admin/products/{productId}/features", ct);
        var fixture = overview!.Features.Single(f => f.Name == "Free Feature Without GHES");
        var item = fixture.Content.Single();
        await AddTimelineEventAsync(fixture.Name, item.CollectionName, item.ItemSlug);

        // Act
        var response = await _client.GetAsync("/api/sections/github-copilot/features", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var features = await response.Content.ReadFromJsonAsync<List<SectionFeature>>(TestContext.Current.CancellationToken);
        features.Should().NotBeNullOrEmpty();
        features!.Should().OnlyContain(f => f.Content.Count > 0, "a feature without content is not shown");

        var feature = features.Single(f => f.Name == "Free Feature Without GHES");
        feature.ProductName.Should().Be("GitHub Copilot");
        feature.Content.Should().ContainSingle();
        feature.Content[0].IsThumbnail.Should().BeTrue();
        feature.Content[0].ExternalUrl.Should().Be("https://youtu.be/abc123test1");
        feature.Content[0].GetYouTubeVideoId().Should().Be("abc123test1");
    }

    [Fact]
    public async Task GetSectionFeatures_NewFeatureWithContentAndAnExplicitDate_IsHiddenUntilItHasATimelineEvent()
    {
        // Arrange: the first call fills the cache of the features page
        var ct = TestContext.Current.CancellationToken;
        await _client.GetFromJsonAsync<List<SectionFeature>>("/api/sections/github-copilot/features", ct);
        var slug = $"feature-timeline-{Guid.NewGuid():N}";
        await ContentItemSeeder.InsertAsync(_factory.Services, "news", slug, $"https://example.com/{slug}");
        var products = await _client.GetFromJsonAsync<List<ProductSummary>>("/api/admin/products", ct);
        var productId = products!.Single(p => p.Name == "GitHub Copilot").Id;
        var name = $"Cache test feature {Guid.NewGuid():N}";
        var created = await _client.PostAsJsonAsync($"/api/admin/products/{productId}/features", new { name }, ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var featureId = (await created.Content.ReadFromJsonAsync<ProductFeatureOverview>(ct))!.Features.Single(f => f.Name == name).Id;
        var details = await _client.PutAsJsonAsync($"/api/admin/products/{productId}/features/{featureId}/details",
            new { description = "Feature awaiting a timeline event", releaseDate = "2026-03-10" }, ct);
        details.StatusCode.Should().Be(HttpStatusCode.OK);

        // Act
        var link = await _client.PostAsJsonAsync(
            $"/api/admin/products/{productId}/features/{featureId}/content",
            new { collectionName = "news", itemSlug = slug, isThumbnail = false }, ct);
        var after = await _client.GetFromJsonAsync<List<SectionFeature>>("/api/sections/github-copilot/features", ct);

        // Assert
        link.StatusCode.Should().Be(HttpStatusCode.OK);
        after!.Should().NotContain(f => f.Name == name, "content and an explicit date do not replace a timeline event");
        var admin = await _client.GetFromJsonAsync<ProductFeatureOverview>($"/api/admin/products/{productId}/features", ct);
        admin!.Features.Should().Contain(f => f.Id == featureId, "hidden public cards remain editable in the catalog");

        await AddTimelineEventAsync(name, "news", slug);
        var dated = await _client.GetFromJsonAsync<List<SectionFeature>>("/api/sections/github-copilot/features", ct);
        dated!.Should().Contain(f => f.Name == name && f.Content.Any(c => c.ItemSlug == slug));
    }

    [Fact]
    public async Task GetSectionFeatures_ForUnknownSection_ReturnsNotFound()
    {
        // Act
        var response = await _client.GetAsync("/api/sections/does-not-exist/features", TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task AddTimelineEventAsync(string feature, string collectionName, string slug)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ITimelineEventRepository>().ReplaceEventsAsync(
            collectionName, slug,
            [new TimelineEvent
            {
                Kind = "ga",
                Product = "GitHub Copilot",
                Feature = feature,
                Description = $"{feature} is generally available.",
                Date = new DateOnly(2026, 3, 10),
                DatePrecision = "day",
                DateSource = "explicit"
            }],
            ITimelineEventRepository.ExtractedFromSource, ITimelineEventRepository.CurrentPromptVersion,
            TestContext.Current.CancellationToken);
        scope.ServiceProvider.GetRequiredService<IContentRepository>().InvalidateCachedData();
    }
}
