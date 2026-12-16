using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using TechHub.Core.Models;
using TechHub.Core.Models.Admin;
using TechHub.TestUtilities.Builders;
using TechHub.Web.Components.Pages.Admin;
using TechHub.Web.Services;

namespace TechHub.Web.Tests.Components.Pages.Admin;

/// <summary>
/// bUnit tests for AdminSettings.razor — background job toggles and cache invalidation.
/// </summary>
public class AdminSettingsTests : AdminPageTestBase
{
    private readonly Mock<ITechHubApiClient> _api = new();
    private readonly SectionCache _sectionCache = A.SectionCache.WithSections("ai").Build();
    private readonly HeroBannerCache _heroBannerCache = new();
    private readonly AuthorCache _authorCache = new(TimeProvider.System);

    public AdminSettingsTests()
    {
        Services.AddSingleton(_api.Object);
        Services.AddSingleton(_sectionCache);
        Services.AddSingleton(_heroBannerCache);
        Services.AddSingleton(_authorCache);

        SetupSettings([CreateSetting("ContentProcessor", true), CreateSetting("Newsletter", false)]);
    }

    [Fact]
    public void Render_WithSettings_ShowsJobNameDescriptionAndState()
    {
        // Act
        var cut = Render<AdminSettings>();

        // Assert
        var rows = cut.FindAll("tbody tr");
        rows.Should().HaveCount(2);
        rows[0].TextContent.Should().Contain("ContentProcessor").And.Contain("Enabled");
        rows[1].TextContent.Should().Contain("Newsletter").And.Contain("Disabled");
        rows[0].QuerySelector("button")!.ClassList.Should().Contain("btn");
        rows[1].QuerySelector("button")!.ClassList.Should().Contain("btn-secondary");
    }

    [Fact]
    public void Render_NoSettings_ShowsEmptyMessage()
    {
        // Arrange
        SetupSettings([]);

        // Act
        var cut = Render<AdminSettings>();

        // Assert
        cut.Find(".admin-empty").TextContent.Should().Contain("No background job settings found.");
    }

    [Fact]
    public void Render_ApiFails_ShowsGenericErrorWithoutLeakingDetails()
    {
        // Arrange
        _api.Setup(x => x.GetJobSettingsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("secret internal detail"));

        // Act
        var cut = Render<AdminSettings>();

        // Assert
        var alert = cut.Find(".admin-alert-error");
        alert.TextContent.Should().Contain("Failed to load job settings.");
        alert.TextContent.Should().NotContain("secret internal detail");
    }

    [Fact]
    public void Toggle_EnabledJob_DisablesItAndReloads()
    {
        // Arrange
        var cut = Render<AdminSettings>();

        // Act
        cut.FindAll("tbody tr")[0].QuerySelector("button")!.Click();

        // Assert
        _api.Verify(x => x.UpdateJobSettingAsync("ContentProcessor", false, It.IsAny<CancellationToken>()), Times.Once);
        _api.Verify(x => x.GetJobSettingsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        cut.Find(".admin-alert-success").TextContent.Should().Contain("ContentProcessor has been disabled.");
    }

    [Fact]
    public void Toggle_DisabledJob_EnablesIt()
    {
        // Arrange
        var cut = Render<AdminSettings>();

        // Act
        cut.FindAll("tbody tr")[1].QuerySelector("button")!.Click();

        // Assert
        _api.Verify(x => x.UpdateJobSettingAsync("Newsletter", true, It.IsAny<CancellationToken>()), Times.Once);
        cut.Find(".admin-alert-success").TextContent.Should().Contain("Newsletter has been enabled.");
    }

    [Fact]
    public void Toggle_ApiFails_ShowsErrorMessage()
    {
        // Arrange
        _api.Setup(x => x.UpdateJobSettingAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var cut = Render<AdminSettings>();

        // Act
        cut.FindAll("tbody tr")[0].QuerySelector("button")!.Click();

        // Assert
        cut.Find(".admin-alert-error").TextContent.Should().Contain("Failed to update ContentProcessor.");
        _api.Verify(x => x.GetJobSettingsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void InvalidateCaches_Success_RefreshesSectionAndHeroBannerCaches()
    {
        // Arrange
        var newSections = new[] { A.Section.Build() };
        var heroData = new HeroBannerData { Cards = [], Label = "Events" };
        _api.Setup(x => x.GetAllSectionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(newSections);
        _api.Setup(x => x.GetHeroBannerDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(heroData);
        var cut = Render<AdminSettings>();

        // Act
        cut.Find("#invalidate-caches").Click();

        // Assert
        _api.Verify(x => x.InvalidateCachesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _sectionCache.GetSectionByName("github-copilot").Should().NotBeNull();
        _sectionCache.GetSectionByName("ai").Should().BeNull("the cache is replaced, not merged");
        _heroBannerCache.IsInitialized.Should().BeTrue();
        _heroBannerCache.Data.Should().BeSameAs(heroData);
        cut.Find(".admin-alert-success").TextContent.Should().Contain("All caches invalidated successfully.");
    }

    [Fact]
    public async Task InvalidateCaches_Success_ClearsAuthorCache()
    {
        _api.SetupSequence(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AuthorSummary { Name = "Old", ItemCount = 1 }])
            .ReturnsAsync([new AuthorSummary { Name = "Updated", ItemCount = 1 }]);
        _api.Setup(x => x.GetAllSectionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Section>());
        await _authorCache.GetAsync(_api.Object, CancellationToken.None);
        var cut = Render<AdminSettings>();

        cut.Find("#invalidate-caches").Click();
        var authors = await _authorCache.GetAsync(_api.Object, CancellationToken.None);

        authors.Should().ContainSingle().Which.Name.Should().Be("Updated");
        cut.Find(".admin-alert-success").TextContent.Should().Contain("All caches invalidated successfully.");
    }

    [Fact]
    public void InvalidateCaches_ApiReturnsNoSections_KeepsExistingSectionCache()
    {
        // Arrange
        _api.Setup(x => x.GetAllSectionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Section>());
        _api.Setup(x => x.GetHeroBannerDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync((HeroBannerData?)null);
        var cut = Render<AdminSettings>();

        // Act
        cut.Find("#invalidate-caches").Click();

        // Assert
        _sectionCache.IsReady.Should().BeTrue("an empty API answer must not wipe the cache");
        _sectionCache.GetSectionByName("ai").Should().NotBeNull();
        _heroBannerCache.IsInitialized.Should().BeTrue();
        _heroBannerCache.Data.Should().BeNull();
    }

    [Fact]
    public void InvalidateCaches_ApiFails_ShowsErrorAndLeavesCachesUntouched()
    {
        // Arrange
        _api.Setup(x => x.InvalidateCachesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("boom"));
        _heroBannerCache.Initialize(new HeroBannerData { Cards = [] });
        var cut = Render<AdminSettings>();

        // Act
        cut.Find("#invalidate-caches").Click();

        // Assert
        cut.Find(".admin-alert-error").TextContent.Should().Contain("Failed to invalidate caches.");
        _heroBannerCache.IsInitialized.Should().BeTrue();
        _api.Verify(x => x.GetAllSectionsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("#run-processing", "Content processing started.")]
    [InlineData("#run-roundup", "Roundup generation started.")]
    public void RunJob_Click_StartsTheJobAndPointsToTheDashboard(string buttonSelector, string expectedMessage)
    {
        // Arrange
        var cut = Render<AdminSettings>();

        // Act
        cut.Find(buttonSelector).Click();

        // Assert
        _api.Verify(x => x.TriggerContentProcessingAsync(It.IsAny<CancellationToken>()), buttonSelector == "#run-processing" ? Times.Once() : Times.Never());
        _api.Verify(x => x.TriggerRoundupGenerationAsync(It.IsAny<CancellationToken>()), buttonSelector == "#run-roundup" ? Times.Once() : Times.Never());
        var alert = cut.Find(".admin-alert-success");
        alert.TextContent.Should().Contain(expectedMessage);
        alert.QuerySelector("a")!.GetAttribute("href").Should().Be("/admin");
    }

    [Theory]
    [InlineData("#run-processing", "Failed to start the content processing.")]
    [InlineData("#run-roundup", "Failed to start the roundup generation.")]
    public void RunJob_ApiFails_ShowsErrorMessage(string buttonSelector, string expectedMessage)
    {
        // Arrange
        _api.Setup(x => x.TriggerContentProcessingAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("boom"));
        _api.Setup(x => x.TriggerRoundupGenerationAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("boom"));
        var cut = Render<AdminSettings>();

        // Act
        cut.Find(buttonSelector).Click();

        // Assert
        cut.Find(".admin-alert-error").TextContent.Should().Contain(expectedMessage);
    }

    [Fact]
    public void TimelineBackfill_Click_StartsTheBackfillAndPointsToTheDashboard()
    {
        // Arrange
        _api.Setup(x => x.TriggerTimelineBackfillAsync(false, null, null, null, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var cut = Render<AdminSettings>();

        // Act
        cut.Find("#backfill-timeline").Click();

        // Assert
        _api.Verify(x => x.TriggerTimelineBackfillAsync(false, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        var alert = cut.Find(".admin-alert-success");
        alert.TextContent.Should().Contain("Timeline backfill started");
        alert.QuerySelector("a")!.GetAttribute("href").Should().Be("/admin");
    }

    [Fact]
    public void TimelineBackfill_WithPublishedAfterAndScanAgain_PassesTheOptions()
    {
        // Arrange
        _api.Setup(x => x.TriggerTimelineBackfillAsync(true, "2026-10-28", null, null, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var cut = Render<AdminSettings>();
        cut.Find("#backfill-published-after").Change("2026-10-28");
        cut.Find("#backfill-force").Change(true);

        // Act
        cut.Find("#backfill-timeline").Click();

        // Assert
        _api.Verify(x => x.TriggerTimelineBackfillAsync(true, "2026-10-28", null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TimelineBackfill_ApiFails_ShowsErrorMessage()
    {
        // Arrange
        _api.Setup(x => x.TriggerTimelineBackfillAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var cut = Render<AdminSettings>();

        // Act
        cut.Find("#backfill-timeline").Click();

        // Assert
        cut.Find(".admin-alert-error").TextContent.Should().Contain("Failed to start the timeline backfill.");
    }
    private static BackgroundJobSetting CreateSetting(string name, bool enabled) =>
        new() { JobName = name, Enabled = enabled, Description = name + " job" };

    private void SetupSettings(IReadOnlyList<BackgroundJobSetting> settings) =>
        _api.Setup(x => x.GetJobSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(settings);
}
