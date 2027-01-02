using System.Globalization;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TechHub.Core.Models.ContentProcessing;
using TechHub.Infrastructure.Data;
using TechHub.Infrastructure.Repositories;

namespace TechHub.Infrastructure.Tests.Repositories;

/// <summary>
/// Integration tests for <see cref="GhcFeatureRepository"/>: the vscode_update_items table and the features of the catalog
/// that have content and a timeline event (the features page). The curation of features is tested through <see cref="ProductFeatureRepository"/>
/// (see ProductFeatureTests). Each test uses unique slugs and product names to avoid cross-test contamination in the shared database.
/// </summary>
public class GhcFeatureRepositoryTests : IClassFixture<DatabaseFixture<GhcFeatureRepositoryTests>>
{
    private readonly DatabaseFixture<GhcFeatureRepositoryTests> _fixture;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly GhcFeatureRepository _repository;
    private readonly ProductRepository _products;
    private readonly ProductFeatureRepository _features;
    private readonly TimelineEventRepository _timeline;

    public GhcFeatureRepositoryTests(DatabaseFixture<GhcFeatureRepositoryTests> fixture)
    {
        _fixture = fixture;
        _repository = new GhcFeatureRepository(fixture.Connection, _cache);
        _products = new ProductRepository(fixture.Connection, NullLogger<ProductRepository>.Instance);
        _features = new ProductFeatureRepository(fixture.Connection, NullLogger<ProductFeatureRepository>.Instance);
        _timeline = new TimelineEventRepository(fixture.Connection);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Schema_HasNoLegacyGhcTablesOrGhesColumn()
    {
        // Act
        var legacy = (await _fixture.Connection.QueryAsync<string>(
            @"SELECT table_name || '.' || column_name FROM information_schema.columns
              WHERE table_schema = current_schema()
                AND (table_name IN ('ghc_features', 'ghc_feature_content')
                     OR (table_name = 'product_features' AND column_name = 'ghes_support'))")).ToList();

        // Assert
        legacy.Should().BeEmpty("the catalog migration drops the ghc_ tables and the GHES flag");
    }

    [Fact]
    public async Task AddVscodeUpdateItemAsync_InsertsRow()
    {
        // Arrange — need a content item so FK is satisfied
        var slug = await SeedVideoAsync("VsCode Update Item");

        // Act
        await _repository.AddVscodeUpdateItemAsync("videos", slug, CancellationToken.None);

        // Assert
        var exists = await _fixture.Connection.QueryFirstAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM vscode_update_items WHERE collection_name = 'videos' AND slug = @Slug)",
            new { Slug = slug });
        exists.Should().BeTrue("AddVscodeUpdateItemAsync should insert into vscode_update_items");
    }

    [Fact]
    public async Task AddVscodeUpdateItemAsync_CalledTwice_DoesNotThrow()
    {
        // Arrange
        var slug = await SeedVideoAsync("Idempotent Item");

        // Act — idempotent: calling twice should not throw
        await _repository.AddVscodeUpdateItemAsync("videos", slug, CancellationToken.None);
        var act = () => _repository.AddVscodeUpdateItemAsync("videos", slug, CancellationToken.None);

        // Assert
        await act.Should().NotThrowAsync("ON CONFLICT DO NOTHING should make the call idempotent");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_ReturnsOnlyFeaturesWithContent_ThumbnailFirst()
    {
        var product = await CreateProductAsync();
        var withVideo = await CreateFeatureAsync(product.Id, "Agent mode", "Works on its own.", new DateOnly(2025, 2, 6));
        await CreateFeatureAsync(product.Id, "Feature without content");
        var article = await SeedItemAsync("news", "Agent mode article", "https://example.com/agent-mode");
        var video = await SeedItemAsync("videos", "Agent mode video", "https://youtu.be/abc123test1");
        (await _features.AddContentAsync(product.Id, withVideo, "news", article, false, Ct)).Succeeded.Should().BeTrue();
        (await _features.AddContentAsync(product.Id, withVideo, "videos", video, true, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("news", article, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        var feature = result.Should().ContainSingle().Subject;
        feature.Name.Should().Be("Agent mode");
        feature.ProductName.Should().Be(product.Name);
        feature.Description.Should().Be("Works on its own.");
        feature.ReleaseDate.Should().Be(new DateOnly(2025, 2, 6));
        feature.Content.Select(c => c.ItemSlug).Should().Equal(video, article);
        feature.Content[0].IsThumbnail.Should().BeTrue();
        feature.Content[0].ExternalUrl.Should().StartWith("https://youtu.be/abc123test1");
        feature.Content.Should().OnlyContain(c => !c.IsDetected, "an admin linked both items");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureNamedByADatedEvent_HasThatArticleAsDetectedContent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("news", "Agent mode is GA", "https://example.com/ga");
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        var content = result.Should().ContainSingle().Subject.Content;
        content.Should().ContainSingle(c => c.ItemSlug == slug && c.IsDetected);
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_TimelineBackedFeature_AlsoIncludesArticlesWithoutDates()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Plan mode");
        var slug = await SeedItemAsync("news", "Plan mode in practice", "https://example.com/plan");
        await _fixture.Connection.ExecuteAsync(
            """
            UPDATE content_items
            SET ai_metadata = jsonb_build_object(
                'product_features', jsonb_build_array(jsonb_build_object('product', @Product, 'feature', 'plan  MODE')))
            WHERE collection_name = 'news' AND slug = @Slug
            """,
            new { Product = product.Name, Slug = slug });
        using (var transaction = _fixture.Connection.BeginTransaction())
        {
            await ProductLinkWriter.ReplaceItemLinksAsync(_fixture.Connection, transaction, "news", slug, Ct);
            transaction.Commit();
        }

        await AddTimelineEventAsync(product.Name, "Plan mode", "preview", new DateOnly(2026, 3, 10));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Content.Should().Contain(c => c.ItemSlug == slug);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutTimelineEvent_IsHiddenEvenWithContentAndAnExplicitDate(bool hasReleaseDate)
    {
        // Arrange
        var product = await CreateProductAsync();
        var feature = await CreateFeatureAsync(product.Id, "Agent mode",
            releaseDate: hasReleaseDate ? new DateOnly(2026, 3, 10) : null);
        var slug = await SeedItemAsync("news", "Agent mode guide", "https://example.com/undated-guide");
        (await _features.AddContentAsync(product.Id, feature, "news", slug, false, Ct)).Succeeded.Should().BeTrue();

        // Act
        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        // Assert
        result.Should().BeEmpty("a feature card requires a timeline event, not just content or an explicit date");
        (await _fixture.Connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM product_features WHERE id = @Id)", new { Id = feature })).Should().BeTrue();
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithOnlyARoundupEvent_IsHiddenEvenWithOtherContent()
    {
        // Arrange
        var product = await CreateProductAsync();
        var feature = await CreateFeatureAsync(product.Id, "Agent mode");
        var article = await SeedItemAsync("news", "Agent mode guide", "https://example.com/guide");
        var roundup = await SeedItemAsync("roundups", "Weekly roundup", "https://example.com/roundup-only-event");
        (await _features.AddContentAsync(product.Id, feature, "news", article, false, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("roundups", roundup, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        // Act
        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        // Assert
        result.Should().BeEmpty("roundups are not source evidence for feature cards");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_ArticleNamingAFeatureWithWordsAround_HasThatArticleAsContent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Smart Chat");
        var slug = await SeedItemAsync("news", "Smart chat in practice", "https://example.com/smart-chat");
        await _fixture.Connection.ExecuteAsync(
            """
            UPDATE content_items
            SET ai_metadata = jsonb_build_object(
                'product_features', jsonb_build_array(jsonb_build_object('product', @Product, 'feature', 'Smart Chat experience')))
            WHERE collection_name = 'news' AND slug = @Slug
            """,
            new { Product = product.Name, Slug = slug });
        using (var transaction = _fixture.Connection.BeginTransaction())
        {
            await ProductLinkWriter.ReplaceItemLinksAsync(_fixture.Connection, transaction, "news", slug, Ct);
            transaction.Commit();
        }

        await AddTimelineEventAsync(product.Name, "Smart Chat", "preview", new DateOnly(2026, 3, 10));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Content.Should().Contain(c => c.ItemSlug == slug);
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutReleaseDate_PrefersTheEarliestGaEvent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        await AddTimelineEventAsync(product.Name, "Agent mode", "preview", new DateOnly(2024, 1, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "ga", new DateOnly(2026, 3, 10));
        await AddTimelineEventAsync(product.Name, "Agent mode", "ga", new DateOnly(2025, 1, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "pricing-change", new DateOnly(2026, 11, 20));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2025, 1, 1));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_RoundupGaDoesNotOverridePreviewDate()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        await AddTimelineEventAsync(product.Name, "Agent mode", "preview", new DateOnly(2024, 1, 1));
        var roundup = await SeedItemAsync("roundups", "Weekly roundup", "https://example.com/roundup-ga");
        await _timeline.ReplaceEventsAsync(
            "roundups",
            roundup,
            [Event(product.Name, "Agent mode", "ga", new DateOnly(2023, 1, 1))],
            "source",
            3,
            Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2024, 1, 1));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutGaDate_PrefersEarliestLaunchOrReleaseOverPreview()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        await AddTimelineEventAsync(product.Name, "Agent mode", "preview", new DateOnly(2023, 1, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "launch", new DateOnly(2024, 3, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "release", new DateOnly(2024, 2, 1));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2024, 2, 1));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutGaLaunchOrReleaseDate_PrefersEarliestPreview()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        await AddTimelineEventAsync(product.Name, "Agent mode", "announced", new DateOnly(2023, 1, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "preview", new DateOnly(2024, 3, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "preview", new DateOnly(2024, 2, 1));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2024, 2, 1));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutReleaseMilestones_UsesItsEarliestEvent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        await AddTimelineEventAsync(product.Name, "Agent mode", "pricing-change", new DateOnly(2024, 3, 1));
        await AddTimelineEventAsync(product.Name, "Agent mode", "event", new DateOnly(2024, 2, 1));

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2024, 2, 1));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithAReleaseDate_KeepsItOverTheEventDate()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode", releaseDate: new DateOnly(2025, 2, 6));
        var slug = await SeedItemAsync("news", "Agent mode is GA", "https://example.com/ga");
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.ReleaseDate.Should().Be(new DateOnly(2025, 2, 6));
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutDescription_UsesTheDescriptionOfItsNewestEvent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("news", "Agent mode is GA", "https://example.com/ga", excerpt: "Excerpt of the article.");
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Description.Should().Be("ga of Agent mode");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithoutDescriptionOrEventDescription_UsesTheExcerptOfItsFirstItem()
    {
        var product = await CreateProductAsync();
        var feature = await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("news", "Agent mode article", "https://example.com/agent", excerpt: "Excerpt of the article.");
        (await _features.AddContentAsync(product.Id, feature, "news", slug, false, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("news", slug,
            [Event(product.Name, "Agent mode", "ga") with { Description = "" }], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Description.Should().Be("Excerpt of the article.");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_FeatureWithADescription_KeepsItOverTheFallbacks()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode", "Works on its own.");
        var slug = await SeedItemAsync("news", "Agent mode is GA", "https://example.com/ga", excerpt: "Excerpt of the article.");
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Description.Should().Be("Works on its own.");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_ItemThatIsLinkedAndDetected_IsListedOnceAsCurated()
    {
        var product = await CreateProductAsync();
        var feature = await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("news", "Agent mode is GA", "https://example.com/ga");
        (await _features.AddContentAsync(product.Id, feature, "news", slug, false, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Content.Should().ContainSingle().Which.IsDetected.Should().BeFalse();
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_RoundupsNeverCountAsContent()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("roundups", "Weekly roundup", "https://example.com/roundup");
        await _timeline.ReplaceEventsAsync("roundups", slug, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().BeEmpty("a roundup states dates about everything");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_RoundupLinkedByAnAdmin_DoesNotCountAsContent()
    {
        var product = await CreateProductAsync();
        var feature = await CreateFeatureAsync(product.Id, "Agent mode");
        var slug = await SeedItemAsync("roundups", "Weekly roundup", "https://example.com/admin-linked-roundup");
        (await _features.AddContentAsync(product.Id, feature, "roundups", slug, false, Ct)).Succeeded.Should().BeTrue();

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().BeEmpty("a feature with only a roundup has no video or article to show");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_ArticlesListingTheSameFeatureNameTwice_ListsEachArticleOnce()
    {
        var product = await CreateProductAsync();
        await CreateFeatureAsync(product.Id, "Agent mode");
        var first = await SeedItemAsync("news", "First article", "https://example.com/first");
        var second = await SeedItemAsync("news", "Second article", "https://example.com/second");
        foreach (var slug in new[] { first, second })
        {
            await _fixture.Connection.ExecuteAsync(
                """
                UPDATE content_items
                SET ai_metadata = jsonb_build_object(
                    'product_features', jsonb_build_array(jsonb_build_object('product', @Product, 'feature', 'Agent mode')))
                WHERE collection_name = 'news' AND slug = @Slug
                """,
                new { Product = product.Name, Slug = slug });
            using var transaction = _fixture.Connection.BeginTransaction();
            await ProductLinkWriter.ReplaceItemLinksAsync(_fixture.Connection, transaction, "news", slug, Ct);
            transaction.Commit();
        }

        await _timeline.ReplaceEventsAsync("news", first, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Should().ContainSingle().Which.Content.Select(c => c.ItemSlug).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_IncludesChildProductsAndNotUnrelatedOnes()
    {
        var parent = await CreateProductAsync();
        var child = await CreateProductAsync(parent.Id);
        var unrelated = await CreateProductAsync();
        foreach (var (product, featureName) in new[] { (parent, "Parent feature"), (child, "Child feature"), (unrelated, "Unrelated feature") })
        {
            var feature = await CreateFeatureAsync(product.Id, featureName);
            var slug = await SeedItemAsync("videos", featureName, $"https://example.com/{Guid.NewGuid():N}");
            (await _features.AddContentAsync(product.Id, feature, "videos", slug, false, Ct)).Succeeded.Should().BeTrue();
            await _timeline.ReplaceEventsAsync("videos", slug, [Event(product.Name, featureName, "ga")], "source", 3, Ct);
        }

        var result = await _repository.GetFeaturesWithContentAsync(parent.Name, Ct);

        result.Select(f => (f.Name, f.ProductName)).Should().BeEquivalentTo(
            new[] { ("Parent feature", parent.Name), ("Child feature", child.Name) });
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_OrdersNewestReleaseFirstAndOmitsFeaturesWithoutEvents()
    {
        var product = await CreateProductAsync();
        foreach (var (name, date) in new (string, DateOnly?)[] { ("Old", new DateOnly(2024, 1, 1)), ("Undated", null), ("New", new DateOnly(2025, 6, 1)) })
        {
            var feature = await CreateFeatureAsync(product.Id, name, releaseDate: date);
            var slug = await SeedItemAsync("news", name, $"https://example.com/{Guid.NewGuid():N}");
            (await _features.AddContentAsync(product.Id, feature, "news", slug, false, Ct)).Succeeded.Should().BeTrue();
            if (date is { } eventDate)
            {
                await _timeline.ReplaceEventsAsync("news", slug, [Event(product.Name, name, "ga", eventDate)], "source", 3, Ct);
            }
        }

        var result = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        result.Select(f => f.Name).Should().Equal("New", "Old");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_NameThatIsNoProduct_ReturnsNothing()
    {
        var result = await _repository.GetFeaturesWithContentAsync($"No product {Guid.NewGuid():N}", Ct);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_CalledAgain_ServesTheCachedResultUntilTheCacheIsInvalidated()
    {
        // Arrange
        var product = await CreateProductAsync();
        var featureId = await CreateFeatureAsync(product.Id, "Agent mode");
        var first = await SeedItemAsync("news", "Agent mode article", "https://example.com/agent-mode");
        (await _features.AddContentAsync(product.Id, featureId, "news", first, false, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("news", first, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);
        var before = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);
        var second = await SeedItemAsync("news", "Another agent mode article", "https://example.com/agent-mode-2");
        (await _features.AddContentAsync(product.Id, featureId, "news", second, false, Ct)).Succeeded.Should().BeTrue();

        // Act
        var cached = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);
        _cache.ClearSingleFlight();
        var reloaded = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);

        // Assert
        before.Single().Content.Should().HaveCount(1);
        cached.Should().BeSameAs(before, "the query is not run again while the result is cached");
        reloaded.Single().Content.Should().HaveCount(2, "invalidating the cache makes the next call read the database again");
    }

    [Fact]
    public async Task GetFeaturesWithContentAsync_ProductNameInADifferentCase_SharesTheCachedResult()
    {
        // Arrange
        var product = await CreateProductAsync();
        var featureId = await CreateFeatureAsync(product.Id, "Agent mode");
        var item = await SeedItemAsync("news", "Agent mode article", "https://example.com/agent-mode");
        (await _features.AddContentAsync(product.Id, featureId, "news", item, false, Ct)).Succeeded.Should().BeTrue();
        await _timeline.ReplaceEventsAsync("news", item, [Event(product.Name, "Agent mode", "ga")], "source", 3, Ct);

        // Act
        var first = await _repository.GetFeaturesWithContentAsync(product.Name, Ct);
        var second = await _repository.GetFeaturesWithContentAsync(product.Name.ToUpperInvariant(), Ct);

        // Assert
        second.Should().BeSameAs(first);
    }

    private async Task<(long Id, string Name)> CreateProductAsync(long? parentId = null)
    {
        var name = $"Product-{Guid.NewGuid():N}";
        var created = await _products.CreateAsync(name, Ct);
        created.Succeeded.Should().BeTrue(created.Message);
        var id = created.ProductId!.Value;
        if (parentId is { } parent)
        {
            (await _products.SetParentAsync(id, parent, Ct)).Succeeded.Should().BeTrue();
        }

        return (id, name);
    }

    private async Task<long> CreateFeatureAsync(long productId, string name, string? description = null, DateOnly? releaseDate = null)
    {
        var created = await _features.CreateAsync(productId, name, Ct);
        created.Succeeded.Should().BeTrue(created.Message);
        var id = created.ProductId!.Value;
        if (description is not null || releaseDate is not null)
        {
            (await _features.UpdateDetailsAsync(productId, id, description, releaseDate, Ct)).Succeeded.Should().BeTrue();
        }

        return id;
    }

    // The external url is unique per item, so every seeded item gets its own query string.
    private async Task<string> SeedItemAsync(string collection, string title, string url, string excerpt = "")
    {
        var slug = $"ghc-item-{Guid.NewGuid():N}";
        await _fixture.Connection.ExecuteAsync("""
            INSERT INTO content_items (slug, collection_name, title, excerpt, content, date_epoch,
                primary_section_name, external_url, author, feed_name, tags_csv, content_hash)
            VALUES (@Slug, @Collection, @Title, @Excerpt, '', 1743278400, 'github-copilot', @Url, '', 'Test Feed', '', @Hash)
            """,
            new { Slug = slug, Collection = collection, Title = title, Excerpt = excerpt, Url = $"{url}?u={slug}", Hash = Guid.NewGuid().ToString() });
        return slug;
    }

    private async Task AddTimelineEventAsync(string product, string feature, string kind, DateOnly date)
    {
        var slug = await SeedItemAsync("news", $"{feature} {kind}", $"https://example.com/{kind}");
        await _timeline.ReplaceEventsAsync("news", slug, [Event(product, feature, kind, date)], "source", 3, Ct);
    }

    private static TimelineEvent Event(string product, string? feature, string kind, DateOnly? date = null) => new()
    {
        Kind = kind,
        Product = product,
        Feature = feature,
        Description = $"{kind} of {feature ?? product}",
        Date = date ?? DateOnly.Parse("2026-03-10", CultureInfo.InvariantCulture),
        DatePrecision = "day",
        DateSource = "explicit",
        Quote = null
    };

    private async Task<string> SeedVideoAsync(string title)
    {
        var slug = $"ghc-video-{Guid.NewGuid():N}";
        await _fixture.Connection.ExecuteAsync(@"
            INSERT INTO content_items (slug, collection_name, title, excerpt, content, date_epoch,
                primary_section_name, external_url, author, feed_name, tags_csv, content_hash)
            VALUES (@Slug, 'videos', @Title, '', '', 0, 'ai', @Url, '', 'Test Feed', '', @Hash)",
            new { Slug = slug, Title = title, Url = $"https://example.com/{slug}", Hash = Guid.NewGuid().ToString() });
        return slug;
    }
}
