using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using TechHub.Core.Interfaces;
using TechHub.Core.Models;
using TechHub.Core.Models.Admin;
using TechHub.Infrastructure.Repositories;

namespace TechHub.Infrastructure.Tests.Repositories;

/// <summary>
/// Integration tests for the part of the catalog migration (050_product_catalog.sql) that turns the features of the old GitHub Copilot features page
/// into events of the timeline and into features of the catalog. The fixture runs the migration on an empty database, so the old features are
/// created here and the script runs again (it is repeatable).
/// </summary>
public class GitHubCopilotFeaturesMigrationTests : IClassFixture<DatabaseFixture<GitHubCopilotFeaturesMigrationTests>>
{
    private static readonly int _gitHubCopilotBit = SectionBitmasks.For("github-copilot");

    private readonly DatabaseFixture<GitHubCopilotFeaturesMigrationTests> _fixture;
    private readonly TimelineEventRepository _timeline;
    private readonly ProductFeatureRepository _features;
    private readonly ProductRepository _products;

    public GitHubCopilotFeaturesMigrationTests(DatabaseFixture<GitHubCopilotFeaturesMigrationTests> fixture)
    {
        _fixture = fixture;
        _timeline = new TimelineEventRepository(fixture.Connection);
        _features = new ProductFeatureRepository(fixture.Connection, NullLogger<ProductFeatureRepository>.Instance);
        _products = new ProductRepository(fixture.Connection, NullLogger<ProductRepository>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Epoch(int year, int month, int day) => new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private async Task<long> SeedFeatureAsync(string name, string description = "", long? releaseDate = null, params string[] contentTitles)
    {
        // The migration seeds the features of the catalog, so a feature of an old name replaces the seeded one.
        await _fixture.Connection.ExecuteAsync(
            "DELETE FROM product_features f USING products p WHERE p.id = f.product_id AND lower(p.name) = 'github copilot' AND lower(f.name) = lower(@Name)",
            new { Name = name });

        var id = await _fixture.Connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO product_features (product_id, name, description, release_date)
            SELECT id, @Name, @Description, @ReleaseDate FROM products WHERE lower(name) = 'github copilot'
            RETURNING id
            """,
            new { Name = name, Description = description, ReleaseDate = releaseDate });

        foreach (var title in contentTitles)
        {
            var slug = $"ghc-feature-video-{Guid.NewGuid():N}";
            await _fixture.Connection.ExecuteAsync(
                """
                INSERT INTO content_items
                    (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                     external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
                VALUES (@Slug, 'videos', @Title, '', '', 1743278400, 'github-copilot', @Url, 'Author', 'Feed', '', @Bitmask, 'hash');
                INSERT INTO product_feature_content (feature_id, collection_name, item_slug, sort_order)
                VALUES (@Id, 'videos', @Slug, 0);
                """,
                new { Slug = slug, Title = title, Url = $"https://example.com/{slug}", Bitmask = _gitHubCopilotBit, Id = id });
        }

        return id;
    }

    private async Task RunMigrationAsync() => await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync());

    private async Task<IReadOnlyList<TimelineEntry>> TimelineAsync() =>
        await _timeline.GetTimelineAsync(new TimelineRequest("github-copilot"), Ct);

    private async Task<long> CopilotIdAsync() =>
        (await _products.GetProductsAsync("GitHub Copilot", Ct)).Single(p => p.Name == "GitHub Copilot").Id;

    private async Task<IReadOnlyList<ProductFeature>> CopilotFeaturesAsync() =>
        (await _features.GetOverviewAsync(await CopilotIdAsync(), Ct)).Features;

    [Fact]
    public async Task ADatedFeatureWithContent_BecomesAnEventWithEveryLinkedItemAsASource()
    {
        await SeedFeatureAsync("Fetch Webpage", "Include a web page as context.", Epoch(2025, 4, 4), "Fetch video one", "Fetch video two");

        await RunMigrationAsync();

        var entry = (await TimelineAsync()).Single(e => e.Feature == "Fetch webpage");
        entry.Kind.Should().Be("launch");
        entry.Date.Should().Be(new DateOnly(2025, 4, 4));
        entry.DatePrecision.Should().Be("day");
        entry.Description.Should().Be("Include a web page as context.");
        entry.Product.Should().Be("GitHub Copilot");
        entry.Sources.Select(s => s.Title).Should().BeEquivalentTo("Fetch video one", "Fetch video two");
        (await CopilotFeaturesAsync()).Select(f => f.Name).Should().Contain("Fetch webpage").And.NotContain("Fetch Webpage");
    }

    [Fact]
    public async Task AReleaseDateOnTheFirstOfAMonth_IsAMonth()
    {
        await SeedFeatureAsync("Code Referencing", "Shows when a suggestion matches public code.", Epoch(2024, 3, 1), "Referencing video");

        await RunMigrationAsync();

        (await TimelineAsync()).Single(e => e.Feature == "Code referencing").DatePrecision.Should().Be("month");
    }

    [Fact]
    public async Task AFeatureWithoutContentOrReleaseDate_GivesNoEventAndStaysAFeature()
    {
        await SeedFeatureAsync("Security Advisory Summaries", "Summaries of advisories.", Epoch(2024, 6, 1));

        await RunMigrationAsync();

        (await TimelineAsync()).Should().NotContain(e => e.Feature == "Security Advisory Summaries");
        (await CopilotFeaturesAsync()).Select(f => f.Name).Should().Contain("Security Advisory Summaries");
    }

    [Fact]
    public async Task FeaturesThatDescribeTheSameCapability_AreMergedAndTheEventsKeepTheirOwnName()
    {
        await SeedFeatureAsync("Chat in IDE", "Chat in the editor.", Epoch(2025, 1, 2), "Chat video");
        await SeedFeatureAsync("Chat on Mobile", "Brings Copilot Chat to the mobile app.", Epoch(2024, 12, 24), "Mobile video");

        await RunMigrationAsync();

        var features = await CopilotFeaturesAsync();
        features.Select(f => f.Name).Should().Contain("Copilot Chat").And.NotContain(["Chat in IDE", "Chat on Mobile"]);
        features.Single(f => f.Name == "Copilot Chat").Aliases.Select(a => a.Alias).Should().Contain(["Chat in IDE", "Chat on Mobile"]);

        var mobile = (await TimelineAsync()).Single(e => e.Feature == "Copilot Chat" && e.Description.StartsWith("Chat on Mobile:", StringComparison.Ordinal));
        mobile.Description.Should().Be("Chat on Mobile: Brings Copilot Chat to the mobile app.");
        mobile.Date.Should().Be(new DateOnly(2024, 12, 24));
    }

    [Fact]
    public async Task AFeatureThatIsAProduct_BecomesAnEventOfThatProductAndLosesItsFeature()
    {
        await SeedFeatureAsync("GitHub Spark", "Build apps from a prompt.", Epoch(2025, 10, 1), "Spark video");

        await RunMigrationAsync();

        var entry = (await TimelineAsync()).Single(e => e.Product == "GitHub Spark");
        entry.Feature.Should().BeNull();
        entry.Description.Should().Be("GitHub Spark: Build apps from a prompt.");
        (await CopilotFeaturesAsync()).Select(f => f.Name).Should().NotContain("GitHub Spark");
        (await _products.GetProductsAsync("GitHub Spark", Ct)).Single(p => p.Name == "GitHub Spark").ParentName.Should().Be("GitHub");
    }

    [Fact]
    public async Task APreviewOfAProduct_KeepsItsKind()
    {
        await SeedFeatureAsync("Preview for Copilot Workspace", "A task-centric environment.", Epoch(2024, 5, 9), "Workspace video");

        await RunMigrationAsync();

        var entry = (await TimelineAsync()).Single(e => e.Product == "GitHub Copilot Workspace");
        entry.Kind.Should().Be("preview");
        (await _products.GetProductsAsync("GitHub Copilot Workspace", Ct)).Single(p => p.Name == "GitHub Copilot Workspace").ParentName.Should().Be("GitHub Copilot");
    }

    [Fact]
    public async Task WhatIsNoFeature_IsRemoved()
    {
        await SeedFeatureAsync("User Management", "Manage seats.");
        await SeedFeatureAsync("Data Excluded From Training by Default", "A policy.");

        await RunMigrationAsync();

        (await CopilotFeaturesAsync()).Select(f => f.Name).Should().NotContain(["User Management", "Data Excluded From Training by Default"]);
    }

    [Fact]
    public async Task TokenBasedBilling_AliasesAiCreditsAndKeepsPremiumRequestsSeparate()
    {
        const string Combined = "Token-based billing: from premium request units to AI credits and tokens";
        await SeedFeatureAsync(Combined, "Billing changes.", Epoch(2026, 6, 1), "Billing video");

        await RunMigrationAsync();
        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("066_merge_copilot_ai_credits.sql"));

        var features = await CopilotFeaturesAsync();
        features.Select(f => f.Name).Should().Contain(["Token-based billing", "Premium requests"]).And.NotContain("AI credits");
        features.Single(f => f.Name == "Token-based billing").Aliases.Select(a => a.Alias).Should().Contain([Combined, "AI credits"]);

        var billing = (await TimelineAsync()).Single(e => e.Sources.Any(s => s.Title == "Billing video"));
        billing.Feature.Should().Be("Token-based billing");
        billing.Kind.Should().Be("pricing-change");
        billing.Date.Should().Be(new DateOnly(2026, 6, 1));
    }

    [Fact]
    public async Task AnEventOfTheAiThatNamesAiCredits_LinksToTokenBasedBilling()
    {
        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("066_merge_copilot_ai_credits.sql"));

        var slug = $"ghc-ai-credits-{Guid.NewGuid():N}";
        await _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items
                (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                 external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', 'Credits', '', '', 1743278400, 'github-copilot', @Url, 'Author', 'Feed', '', @Bitmask, 'hash')
            """,
            new { Slug = slug, Url = $"https://example.com/{slug}", Bitmask = _gitHubCopilotBit });
        await _timeline.ReplaceEventsAsync(
            "news",
            slug,
            [new() { Kind = "pricing-change", Product = "GitHub Copilot", Feature = "AI credits", Description = "Usage moves to credits", Date = new DateOnly(2026, 6, 1), DatePrecision = "day", DateSource = "explicit" }],
            ITimelineEventRepository.ExtractedFromSource,
            ITimelineEventRepository.CurrentPromptVersion,
            Ct);

        var featureId = await _fixture.Connection.ExecuteScalarAsync<long?>(
            "SELECT feature_id FROM content_timeline_events WHERE collection_name = 'news' AND item_slug = @Slug", new { Slug = slug });

        featureId.Should().NotBeNull();
        (await _fixture.Connection.ExecuteScalarAsync<string>("SELECT name FROM product_features WHERE id = @Id", new { Id = featureId })).Should().Be("Token-based billing");
    }

    [Fact]
    public async Task MilestoneBackfill_AddsEventProductLinkAfterExistingMetadataLinks()
    {
        const string AnnouncementUrl = "https://github.blog/changelog/2026-06-02-cloud-and-local-sandboxes-for-github-copilot-now-in-public-preview";
        var slug = $"ghc-cloud-sandboxes-{Guid.NewGuid():N}";
        var githubId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT id FROM products WHERE name = 'GitHub'");
        var copilotId = await CopilotIdAsync();
        await _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items
                (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                 external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', 'Cloud sandboxes enter public preview', '', '', 1780358400, 'github-copilot',
                    @Url, 'Author', 'Feed', '', @Bitmask, @Hash);
            INSERT INTO content_item_products
                (collection_name, item_slug, product_name, feature_name, position, product_id)
            VALUES ('news', @Slug, 'GitHub', '', 0, @GitHubId)
            """,
            new
            {
                Slug = slug,
                Url = AnnouncementUrl,
                Bitmask = _gitHubCopilotBit,
                Hash = Guid.NewGuid().ToString(),
                GitHubId = githubId
            });

        var migration = await ReadMigrationAsync("068_backfill_copilot_feature_milestones.sql");
        await _fixture.Connection.ExecuteAsync(migration);
        await _fixture.Connection.ExecuteAsync(migration);

        var links = await _fixture.Connection.QueryAsync<(string ProductName, string FeatureName, int Position, long? ProductId)>(
            """
            SELECT product_name AS ProductName, feature_name AS FeatureName, position AS Position, product_id AS ProductId
            FROM content_item_products
            WHERE collection_name = 'news' AND item_slug = @Slug
            ORDER BY position
            """,
            new { Slug = slug });

        links.Should().Equal(
            ("GitHub", "", 0, (long?)githubId),
            ("GitHub Copilot", "Cloud sandboxes", 1, (long?)copilotId));
    }

    [Fact]
    public async Task FeatureNameMovedToAnotherProduct_RelinksArticleThatUsesFeatureAsProductName()
    {
        var sourceProductId = await CopilotIdAsync();
        var targetProductId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT id FROM products WHERE name = 'GitHub Copilot app'");
        var sourceFeatureId = await _fixture.Connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO product_features (product_id, name)
            VALUES (@ProductId, 'GitHub security extension')
            ON CONFLICT (product_id, lower(name)) DO UPDATE SET name = EXCLUDED.name
            RETURNING id
            """,
            new { ProductId = sourceProductId });
        var slug = $"ghc-security-extension-{Guid.NewGuid():N}";
        await _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items
                (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                 external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', 'GitHub security extension', '', '', 1780358400, 'github-copilot',
                    @Url, 'Author', 'Feed', '', @Bitmask, @Hash);
            INSERT INTO content_item_products
                (collection_name, item_slug, product_name, feature_name, position, product_id)
            VALUES ('news', @Slug, 'GitHub security extension', '', 0, @ProductId)
            """,
            new
            {
                Slug = slug,
                Url = $"https://example.com/{slug}",
                Bitmask = _gitHubCopilotBit,
                Hash = Guid.NewGuid().ToString(),
                ProductId = sourceProductId
            });

        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("067_correct_undated_copilot_features.sql"));

        (await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT product_id FROM content_item_products WHERE collection_name = 'news' AND item_slug = @Slug",
            new { Slug = slug })).Should().Be(targetProductId);
        (await _fixture.Connection.ExecuteScalarAsync<string>(
            "SELECT product_name FROM content_item_products WHERE collection_name = 'news' AND item_slug = @Slug",
            new { Slug = slug })).Should().Be("GitHub security extension");
        (await _fixture.Connection.ExecuteScalarAsync<string>(
            "SELECT feature_name FROM content_item_products WHERE collection_name = 'news' AND item_slug = @Slug",
            new { Slug = slug })).Should().BeEmpty();
        (await _fixture.Connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM product_features WHERE id = @Id)", new { Id = sourceFeatureId })).Should().BeFalse();
    }

    [Fact]
    public async Task CorrectedCatalogEvent_KeepsItsExplicitFeatureLinkAfterRelinking()
    {
        var sourceProductId = await CopilotIdAsync();
        var targetProductId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT id FROM products WHERE name = 'GitHub Copilot app'");
        var sourceFeatureId = await _fixture.Connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO product_features (product_id, name)
            VALUES (@ProductId, 'GitHub security extension')
            ON CONFLICT (product_id, lower(name)) DO UPDATE SET name = EXCLUDED.name
            RETURNING id
            """,
            new { ProductId = sourceProductId });
        var targetFeatureId = await _fixture.Connection.ExecuteScalarAsync<long>(
            """
            SELECT f.id FROM product_features f
            JOIN products p ON p.id = f.product_id
            WHERE p.id = @ProductId AND f.name = 'Copilot app Security canvas'
            """,
            new { ProductId = targetProductId });
        var slug = $"ghc-security-extension-event-{Guid.NewGuid():N}";
        await _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items
                (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                 external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', 'GitHub security extension', '', '', 1780358400, 'github-copilot',
                    @Url, 'Author', 'Feed', '', @Bitmask, @Hash);
            INSERT INTO content_timeline_events
                (collection_name, item_slug, kind, product, feature, description, event_date, date_precision,
                 date_source, extracted_from, product_id, feature_id)
            VALUES ('news', @Slug, 'release', 'GitHub Copilot', 'GitHub security extension', 'Curated feature event',
                    DATE '2026-07-01', 'day', 'explicit', 'catalog', @ProductId, @FeatureId)
            """,
            new
            {
                Slug = slug,
                Url = $"https://example.com/{slug}",
                Bitmask = _gitHubCopilotBit,
                Hash = Guid.NewGuid().ToString(),
                ProductId = sourceProductId,
                FeatureId = sourceFeatureId
            });

        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("067_correct_undated_copilot_features.sql"));
        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("069_preserve_curated_timeline_links.sql"));
        await _fixture.Connection.ExecuteAsync("SELECT relink_timeline_events()");

        var linkedEvent = await _fixture.Connection.QuerySingleAsync<(long ProductId, long FeatureId)>(
            """
            SELECT product_id AS ProductId, feature_id AS FeatureId
            FROM content_timeline_events
            WHERE collection_name = 'news' AND item_slug = @Slug
            """,
            new { Slug = slug });
        linkedEvent.Should().Be((targetProductId, targetFeatureId));
    }

    [Fact]
    public async Task CuratedEventWithDeletedSourceProduct_RestoresProductFromItsFeature()
    {
        const string TargetProductName = "GitHub Copilot app";
        const string TargetFeatureName = "Copilot app Security canvas";
        var targetProductId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT id FROM products WHERE name = @Name",
            new { Name = TargetProductName });
        var targetFeatureId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "SELECT id FROM product_features WHERE product_id = @ProductId AND name = @Name",
            new { ProductId = targetProductId, Name = TargetFeatureName });
        var sourceProductName = $"Curated event source {Guid.NewGuid():N}";
        var sourceProductId = await _fixture.Connection.ExecuteScalarAsync<long>(
            "INSERT INTO products (name) VALUES (@Name) RETURNING id",
            new { Name = sourceProductName });
        var slug = $"ghc-curated-source-product-{Guid.NewGuid():N}";

        await _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO content_items
                (slug, collection_name, title, content, excerpt, date_epoch, primary_section_name,
                 external_url, author, feed_name, tags_csv, sections_bitmask, content_hash)
            VALUES (@Slug, 'news', 'Curated feature event', '', '', 1780358400, 'github-copilot',
                    @Url, 'Author', 'Feed', '', @Bitmask, @Hash);
            INSERT INTO content_timeline_events
                (collection_name, item_slug, kind, product, feature, description, event_date, date_precision,
                 date_source, extracted_from, product_id, feature_id)
            VALUES ('news', @Slug, 'release', @Product, @Feature, 'Curated feature event',
                    DATE '2026-07-01', 'day', 'explicit', 'catalog', @ProductId, @FeatureId)
            """,
            new
            {
                Slug = slug,
                Url = $"https://example.com/{slug}",
                Bitmask = _gitHubCopilotBit,
                Hash = Guid.NewGuid().ToString(),
                Product = sourceProductName,
                Feature = TargetFeatureName,
                ProductId = sourceProductId,
                FeatureId = targetFeatureId
            });

        await _fixture.Connection.ExecuteAsync("DELETE FROM products WHERE id = @Id", new { Id = sourceProductId });
        (await _fixture.Connection.ExecuteScalarAsync<long?>(
            "SELECT product_id FROM content_timeline_events WHERE collection_name = 'news' AND item_slug = @Slug",
            new { Slug = slug })).Should().BeNull();

        await _fixture.Connection.ExecuteAsync(await ReadMigrationAsync("069_preserve_curated_timeline_links.sql"));
        await _fixture.Connection.ExecuteAsync("SELECT relink_timeline_events()");

        var linkedEvent = await _fixture.Connection.QuerySingleAsync<(long? ProductId, long? FeatureId)>(
            """
            SELECT product_id AS ProductId, feature_id AS FeatureId
            FROM content_timeline_events
            WHERE collection_name = 'news' AND item_slug = @Slug
            """,
            new { Slug = slug });
        linkedEvent.Should().Be((targetProductId, targetFeatureId));
    }

    [Fact]
    public async Task RunningTheMigrationAgain_DoesNotAddTheEventsTwice()
    {
        await SeedFeatureAsync("Fine Tuned Models", "Models trained on your code.", Epoch(2024, 10, 1), "Fine tuned video");
        await RunMigrationAsync();
        var first = await _fixture.Connection.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM content_timeline_events WHERE extracted_from = 'catalog'");

        await RunMigrationAsync();

        (await _fixture.Connection.ExecuteScalarAsync<int>("SELECT COUNT(*)::int FROM content_timeline_events WHERE extracted_from = 'catalog'")).Should().Be(first);
    }

    private static async Task<string> ReadMigrationAsync(string migration = "050_product_catalog.sql")
    {
        var assembly = typeof(ProductRepository).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(migration, StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
