using Bunit;
using Bunit.TestDoubles;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using TechHub.Core.Models;
using TechHub.TestUtilities.Builders;
using TechHub.Web.Components;
using TechHub.Web.Components.Pages;
using TechHub.Web.Services;
using ContentItemModel = TechHub.Core.Models.ContentItem;

namespace TechHub.Web.Tests.Components.Pages;

/// <summary>
/// Tests for Authors.razor component - sidebar with author list and main content grid.
/// </summary>
public class AuthorsTests : BunitContext
{
    private readonly Mock<ITechHubApiClient> _mockApiClient;
    private readonly AuthorCache _authorCache = new(TimeProvider.System);
    private readonly BunitPersistentComponentState _persistentState;

    public AuthorsTests()
    {
        // SidebarToggle requires IHttpContextAccessor to read cookie during SSR
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        Services.AddSingleton<IHttpContextAccessor>(httpContextAccessor);

        // SeoMetaTags requires BrandingService
        var config = new ConfigurationBuilder().Build();
        Services.AddScoped<BrandingService>(_ => new BrandingService(httpContextAccessor, config));

        _mockApiClient = new Mock<ITechHubApiClient>();

        // Default: return authors list
        _mockApiClient
            .Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AuthorSummary>
            {
                new() { Name = "Alice Smith", ItemCount = 5 },
                new() { Name = "Bob Jones", ItemCount = 3 },
                new() { Name = "Charlie Brown", ItemCount = 1 }
            });

        // Default: return empty items for any author
        _mockApiClient
            .Setup(x => x.GetAuthorItemsAsync(
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectionItemsResponse([], 0));

        Services.AddSingleton(_mockApiClient.Object);
        Services.AddSingleton(_authorCache);

        // ContentItemsGrid (child component) requires SectionCache and logger
        var sectionCache = new SectionCache();
        sectionCache.Initialize([]);
        Services.AddSingleton(sectionCache);
        Services.AddSingleton<ILogger<ContentItemsGrid>>(Mock.Of<ILogger<ContentItemsGrid>>());
        Services.AddScoped<ContentGridStateCache>();

        _persistentState = AddBunitPersistentComponentState();
        SetRendererInfo(new RendererInfo("Server", true));

        JSInterop.SetupVoid("markScriptsReady");
    }

    [Fact]
    public void Authors_UsesPageWithSidebarLayout()
    {
        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => cut.Find(".page-with-sidebar") != null);

        // Assert
        var main = cut.Find("main");
        main.ClassList.Should().Contain("page-with-sidebar");
    }

    [Fact]
    public void Authors_RendersSidebar_WithAuthorList()
    {
        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        // Assert
        var sidebar = cut.Find("aside.sidebar");
        sidebar.Should().NotBeNull();

        var authorLinks = cut.FindAll(".author-sidebar-link");
        authorLinks.Should().HaveCount(3);
    }

    [Fact]
    public void Authors_SidebarShowsAuthorNamesWithCounts()
    {
        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        // Assert
        var authorLinks = cut.FindAll(".author-sidebar-link");
        authorLinks[0].TextContent.Should().Contain("Alice Smith");
        authorLinks[0].TextContent.Should().Contain("(5)");
        authorLinks[1].TextContent.Should().Contain("Bob Jones");
        authorLinks[1].TextContent.Should().Contain("(3)");
        authorLinks[2].TextContent.Should().Contain("Charlie Brown");
        authorLinks[2].TextContent.Should().Contain("(1)");
    }

    [Fact]
    public void Authors_NoAuthorSelected_ShowsSelectPrompt()
    {
        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        // Assert
        var prompt = cut.Find(".authors-select-prompt");
        prompt.Should().NotBeNull();
        prompt.TextContent.Should().Contain("Select an author");
    }

    [Fact]
    public void Authors_WithAuthorSelected_ShowsContentGrid()
    {
        // Arrange
        IReadOnlyList<ContentItemModel> items =
        [
            A.ContentItem
                .WithTitle("Test Post 1")
                .WithAuthor("Alice Smith")
                .Build(),
            A.ContentItem
                .WithTitle("Test Post 2")
                .WithAuthor("Alice Smith")
                .Build()
        ];

        _mockApiClient
            .Setup(x => x.GetAuthorItemsAsync(
                "Alice Smith",
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectionItemsResponse(items, 2));

        // Act
        var cut = Render<Authors>(parameters => parameters
            .Add(p => p.AuthorName, "Alice Smith"));
        cut.WaitForState(() => cut.FindAll(".content-grid").Count > 0);

        // Assert
        var grid = cut.Find(".content-grid");
        grid.Should().NotBeNull();
    }

    [Fact]
    public void Authors_WithAuthorSelected_HighlightsActiveAuthor()
    {
        // Arrange
        _mockApiClient
            .Setup(x => x.GetAuthorItemsAsync(
                "Alice Smith",
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectionItemsResponse([], 0));

        // Act
        var cut = Render<Authors>(parameters => parameters
            .Add(p => p.AuthorName, "Alice Smith"));
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        // Assert
        var activeLink = cut.Find(".author-sidebar-link.active");
        activeLink.TextContent.Should().Contain("Alice Smith");
    }

    [Fact]
    public void Authors_WithAuthorSelected_ShowsAuthorNameInHeading()
    {
        // Arrange
        IReadOnlyList<ContentItemModel> items =
        [
            A.ContentItem
                .WithTitle("Test Post 1")
                .WithAuthor("Alice Smith")
                .Build()
        ];

        _mockApiClient
            .Setup(x => x.GetAuthorItemsAsync(
                "Alice Smith",
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectionItemsResponse(items, 1));

        // Act
        var cut = Render<Authors>(parameters => parameters
            .Add(p => p.AuthorName, "Alice Smith"));
        cut.WaitForState(() => cut.FindAll(".content-grid").Count > 0);

        // Assert
        var h1 = cut.Find("h1");
        h1.TextContent.Should().Contain("Content by Alice Smith");
    }

    [Fact]
    public void Authors_EmptyAuthorList_ShowsNoAuthorsMessage()
    {
        // Arrange
        _mockApiClient
            .Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AuthorSummary>());

        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => !cut.Markup.Contains("aria-busy", StringComparison.Ordinal));

        // Assert
        var noContent = cut.Find(".no-content");
        noContent.Should().NotBeNull();
    }

    [Fact]
    public void Authors_SidebarLinksPointToAuthorRoutes()
    {
        // Act
        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        // Assert
        var links = cut.FindAll(".author-sidebar-link");
        links[0].GetAttribute("href").Should().Be("/all/authors/Alice%20Smith");
        links[1].GetAttribute("href").Should().Be("/all/authors/Bob%20Jones");
        links[2].GetAttribute("href").Should().Be("/all/authors/Charlie%20Brown");
    }

    [Fact]
    public void Authors_LargeList_RendersOnlyOnePageAndOffersNextPage()
    {
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 125)
                .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
                .ToArray());

        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        cut.FindAll(".author-sidebar-link").Should().HaveCount(50);
        var pagination = cut.FindAll(".author-pagination");
        pagination.Should().HaveCount(2);
        pagination[0].NextElementSibling!.Matches(".author-sidebar-list").Should().BeTrue();
        pagination[1].PreviousElementSibling!.Matches(".author-sidebar-list").Should().BeTrue();
        foreach (var control in pagination)
        {
            control.QuerySelector("a[aria-label='Next author page']")!
                .GetAttribute("href").Should().Contain("authorPage=2");
        }
    }

    [Fact]
    public void Authors_FilterMatchesAuthorBeyondFirstPage()
    {
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 125)
                .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
                .ToArray());

        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);
        cut.Find(".author-filter-input").Input("Author 125");

        // Input() does not wait for the renderer when it is still busy, so wait for the filtered list
        cut.WaitForAssertion(() => cut.FindAll(".author-sidebar-link").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Author 125"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Authors_MultiplePages_ReuseAuthorData()
    {
        var first = Render<Authors>();
        first.WaitForState(() => first.FindAll(".author-sidebar-link").Count > 0);
        var second = Render<Authors>();
        second.WaitForState(() => second.FindAll(".author-sidebar-link").Count > 0);

        _mockApiClient.Verify(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Authors_SelectedAuthorBeyondFirstPage_IsVisibleAndHighlighted()
    {
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 125)
                .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
                .ToArray());

        var cut = Render<Authors>(parameters => parameters.Add(p => p.AuthorName, "Author 125"));
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        cut.Find(".author-sidebar-link.active").TextContent.Should().Contain("Author 125");
        cut.Find(".author-pagination").TextContent.Should().Contain("Page 3 of 3");
    }

    [Theory]
    [InlineData("2", "Author 051", "Page 2 of 3")]
    [InlineData("999", "Author 101", "Page 3 of 3")]
    [InlineData("invalid", "Author 001", "Page 1 of 3")]
    public void Authors_PageQuery_ShowsRequestedOrClampedPage(string pageNumber, string firstAuthor, string pageLabel)
    {
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 125)
                .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
                .ToArray());
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/all/authors?authorPage={pageNumber}");

        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        cut.FindAll(".author-sidebar-link")[0].TextContent.Should().Contain(firstAuthor);
        cut.Find(".author-pagination").TextContent.Should().Contain(pageLabel);
    }

    [Fact]
    public void Authors_SearchQuery_FiltersAcrossAllPages()
    {
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 125)
                .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
                .ToArray());
        Services.GetRequiredService<NavigationManager>().NavigateTo("/all/authors?authorSearch=Author%20125");

        var cut = Render<Authors>();
        cut.WaitForState(() => cut.FindAll(".author-sidebar-link").Count > 0);

        cut.FindAll(".author-sidebar-link").Should().ContainSingle().Which.TextContent.Should().Contain("Author 125");
    }

    [Fact]
    public void Authors_RestoredPage_RendersBoundedSnapshotWhileCacheReloads()
    {
        IReadOnlyList<AuthorSummary> authors = Enumerable.Range(1, 125)
            .Select(i => new AuthorSummary { Name = $"Author {i:D3}", ItemCount = 1 })
            .ToArray();
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(authors);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/all/authors?authorSearch=Author&authorPage=2");
        var prerender = Render<Authors>();
        prerender.WaitForState(() => prerender.FindAll(".author-sidebar-link").Count == 50);
        _persistentState.TriggerOnPersisting();
        _authorCache.Invalidate();
        var response = new TaskCompletionSource<IReadOnlyList<AuthorSummary>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockApiClient.Setup(x => x.GetAuthorsAsync(It.IsAny<CancellationToken>())).Returns(response.Task);

        var restored = Render<Authors>();

        restored.FindAll(".author-sidebar-link").Should().HaveCount(50);
        restored.FindAll(".author-sidebar-link")[0].TextContent.Should().Contain("Author 051");
        restored.Find(".author-pagination").TextContent.Should().Contain("Page 2 of 3");
        restored.Find(".author-filter-input").GetAttribute("value").Should().Be("Author");
        restored.Find(".author-pagination a[aria-label='Next author page']")
            .GetAttribute("href").Should().Contain("authorSearch=Author");
        restored.Find(".authors-select-prompt").TextContent.Should().Contain("Select an author");
        response.SetResult(authors);
        restored.WaitForState(() => restored.FindAll(".author-sidebar-link").Count == 50);
    }
}
