using System.Data;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using TechHub.Core.Models;
using TechHub.Infrastructure.Repositories;

namespace TechHub.Infrastructure.Tests.Repositories;

/// <summary>
/// Integration tests for 071_getting_started_token_billing.sql, which replaces premium requests with token-based billing in the
/// getting started guide and the features catalog, and brings the guide's chat modes up to date.
/// Each test puts the old text back inside a transaction that is rolled back.
/// </summary>
public class GettingStartedBillingMigrationTests : IClassFixture<DatabaseFixture<GettingStartedBillingMigrationTests>>
{
    private const string OldStep1 = """
        ### Free Tier

        GitHub offers a **free tier** of GitHub Copilot for individual developers. It includes a limited number of completions and chat messages per month, which is a good way to try things out before committing to a paid plan.

        ### Paid Plans

        If you need unlimited usage or enterprise features, GitHub offers several paid tiers:

        - **Pro** - Unlimited completions and chat for individual developers
        - **Business** - Organization-level management, policy controls, and IP indemnity
        """;

    private const string OldStep3 = """
        ![Mode picker in VS Code](/images/github-copilot/modes-picker.png)

        ### Plan Mode
        """;

    private const string OldStep4 = """
        ### Premium Requests

        ![Premium requests usage in VS Code](/images/github-copilot/premium-requests.png)

        | Model | Multiplier |
        |---|---|
        | **GPT-4.1** | 0x (free) |
        """;

    private const string OldFeature = "A monthly allowance of requests that unlock the most capable frontier models.";

    private const string Step1Title = "Step 1: Getting a GitHub Copilot License";
    private const string Step3Title = "Step 3: Choosing the Chat Mode";
    private const string Step4Title = "Step 4: Choosing the Right Model";

    private static readonly JsonSerializerOptions _webJson = new(JsonSerializerDefaults.Web);

    private readonly DatabaseFixture<GettingStartedBillingMigrationTests> _fixture;

    public GettingStartedBillingMigrationTests(DatabaseFixture<GettingStartedBillingMigrationTests> fixture) => _fixture = fixture;

    [Fact]
    public async Task Migration_OldGuide_DescribesTokenBillingAndKeepsTheOtherSections()
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await SeedGuideAsync(OldStep1, OldStep3, OldStep4, transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var guide = await ReadGuideAsync(transaction);
        guide.Sections.Select(s => s.Title).Should().Equal(Step1Title, Step3Title, Step4Title, "Step 5: Writing Effective Prompts");

        guide.Sections[0].Content.Should()
            .Contain("1,500 AI credits").And.Contain("IP indemnity")
            .And.NotContain("Unlimited completions and chat").And.NotContain("completions and chat messages");

        guide.Sections[1].Content.Should()
            .Contain("(/images/github-copilot/agents.png)").And.Contain("(/images/github-copilot/modes-and-permissions.png)")
            .And.Contain("**Autopilot**").And.NotContain("modes-picker.png");

        guide.Sections[2].Content.Should()
            .Contain("### Tokens and AI Credits").And.Contain("### Tracking Your AI Credit Usage").And.Contain("Relative cost")
            .And.Contain("(/images/github-copilot/models.png)").And.Contain("(/images/github-copilot/credit-usage.png)")
            .And.NotContain("Premium Requests").And.NotContain("Multiplier").And.NotContain("premium-requests.png");
        guide.Sections[2].MoreInfo!.Select(l => l.Url).Should()
            .Contain("https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing")
            .And.NotContain(url => url.Contains("multipliers", StringComparison.Ordinal));

        guide.Sections[3].Content.Should().Be("Be specific.");
        transaction.Rollback();
    }

    [Fact]
    public async Task Migration_GuideEditedByAnAdmin_IsKept()
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await SeedGuideAsync("Our own introduction.", "Our own modes.", "Our own advice about models.", transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var guide = await ReadGuideAsync(transaction);
        guide.Sections.Select(s => s.Content).Should()
            .Equal("Our own introduction.", "Our own modes.", "Our own advice about models.", "Be specific.");
        transaction.Rollback();
    }

    [Theory]
    [InlineData(OldFeature, true)]
    [InlineData("Described by an admin.", false)]
    public async Task Migration_PremiumRequestsFeature_IsPutInThePastTenseUnlessEdited(string description, bool replaced)
    {
        // Arrange
        using var transaction = _fixture.Connection.BeginTransaction();
        await _fixture.Connection.ExecuteAsync(
            """
            DELETE FROM product_features f USING products p
            WHERE p.id = f.product_id AND lower(p.name) = 'github copilot' AND lower(f.name) = 'premium requests';
            INSERT INTO product_features (product_id, name, description)
            SELECT id, 'Premium requests', @description FROM products WHERE lower(name) = 'github copilot';
            """,
            new { description }, transaction);

        // Act
        await RunMigrationAsync(transaction);

        // Assert
        var stored = await _fixture.Connection.ExecuteScalarAsync<string>(
            "SELECT description FROM product_features WHERE lower(name) = 'premium requests'", transaction: transaction);
        if (replaced)
        {
            stored.Should().Contain("replaced").And.Contain("GitHub AI Credits");
        }
        else
        {
            stored.Should().Be(description);
        }

        transaction.Rollback();
    }

    private Task<int> SeedGuideAsync(string step1, string step3, string step4, IDbTransaction transaction)
    {
        var guide = new GettingStartedPageData
        {
            Title = "Getting Started",
            Description = "Guide",
            Sections =
            [
                new GettingStartedSection { Title = Step1Title, Content = step1 },
                new GettingStartedSection { Title = Step3Title, Content = step3 },
                new GettingStartedSection
                {
                    Title = Step4Title,
                    Content = step4,
                    MoreInfo = [new MoreInfoLink { Text = "Multipliers", Url = "https://docs.github.com/supported-models#model-multipliers" }]
                },
                new GettingStartedSection { Title = "Step 5: Writing Effective Prompts", Content = "Be specific." }
            ]
        };

        return _fixture.Connection.ExecuteAsync(
            """
            INSERT INTO custom_page_data (key, description, json_data) VALUES ('getting-started', 'Guide', @Json)
            ON CONFLICT (key) DO UPDATE SET json_data = EXCLUDED.json_data
            """,
            new { Json = JsonSerializer.Serialize(guide, _webJson) }, transaction);
    }

    private async Task<GettingStartedPageData> ReadGuideAsync(IDbTransaction transaction)
    {
        var json = await _fixture.Connection.ExecuteScalarAsync<string>(
            "SELECT json_data::text FROM custom_page_data WHERE key = 'getting-started'", transaction: transaction);
        return JsonSerializer.Deserialize<GettingStartedPageData>(json!, _webJson)!;
    }

    private async Task RunMigrationAsync(IDbTransaction transaction)
    {
        var assembly = typeof(RssFeedConfigRepository).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("071_getting_started_token_billing.sql", StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync();

        // Running it twice proves that it gives the same result
        await _fixture.Connection.ExecuteAsync(sql, transaction: transaction);
        await _fixture.Connection.ExecuteAsync(sql, transaction: transaction);
    }
}
