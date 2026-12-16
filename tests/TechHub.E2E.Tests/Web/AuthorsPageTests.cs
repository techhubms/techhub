using FluentAssertions;
using Microsoft.Playwright;
using TechHub.E2E.Tests.Helpers;

namespace TechHub.E2E.Tests.Web;

public class AuthorsPageTests : PlaywrightTestBase
{
    private readonly PlaywrightCollectionFixture _fixture;

    public AuthorsPageTests(PlaywrightCollectionFixture fixture) : base(fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AuthorsPage_WithoutJavaScript_CanBrowseAndSearchLaterAuthors()
    {
        var browser = _fixture.Browser ?? throw new InvalidOperationException("Browser not initialized");
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            JavaScriptEnabled = false,
            IgnoreHTTPSErrors = true,
            TimezoneId = "Europe/Brussels",
            ViewportSize = new ViewportSize { Width = 1920, Height = 1080 }
        });
        await RateLimitGuard.ApplyAsync(context);
        var page = await context.NewPageAsync();

        var response = await page.GotoAsync($"{BlazorHelpers.BaseUrl}/all/authors");
        response.Should().NotBeNull();
        var html = await response!.BodyAsync();
        html.Length.Should().BeLessThan(250_000, "the rendered page and persisted state should remain bounded");
        var authorLinks = page.Locator(".author-sidebar-link");
        await Assertions.Expect(authorLinks).ToHaveCountAsync(50);
        var pagination = page.Locator(".author-pagination");
        await Assertions.Expect(pagination).ToHaveCountAsync(2);
        await pagination.First.GetByRole(AriaRole.Link, new() { Name = "Next author page" }).ClickAsync();
        await Assertions.Expect(pagination.First).ToContainTextAsync("Page 2");
        await Assertions.Expect(pagination.Last).ToContainTextAsync("Page 2");
        var authorName = await authorLinks.First.GetAttributeAsync("aria-label");
        authorName.Should().NotBeNull();
        var name = authorName![..authorName.LastIndexOf(" - ", StringComparison.Ordinal)];

        await page.GetByRole(AriaRole.Searchbox, new() { Name = "Filter authors by name" }).FillAsync(name);
        await page.GetByRole(AriaRole.Button, new() { Name = "Search", Exact = true }).ClickAsync();

        var match = page.GetByRole(AriaRole.Link, new() { Name = authorName, Exact = true });
        await Assertions.Expect(match).ToBeVisibleAsync();
        await match.ClickAsync();
        await Assertions.Expect(page.Locator(".author-sidebar-link.active")).ToContainTextAsync(name);
    }

    [Fact]
    public async Task AuthorsPage_NextPage_NavigatesToDifferentAuthors()
    {
        await Page.GotoRelativeAsync("/all/authors");
        var authorLinks = Page.Locator(".author-sidebar-link");
        await Assertions.Expect(authorLinks).ToHaveCountAsync(50);
        var firstAuthor = await authorLinks.First.TextContentAsync();
        var pagination = Page.Locator(".author-pagination");

        await pagination.Last.GetByRole(AriaRole.Link, new() { Name = "Next author page" }).ClickAndExpectAsync(async () =>
            await Assertions.Expect(pagination.First).ToContainTextAsync("Page 2"));

        var nextFirstAuthor = await authorLinks.First.TextContentAsync();
        nextFirstAuthor.Should().NotBe(firstAuthor);
        await pagination.First.GetByRole(AriaRole.Link, new() { Name = "Previous author page" }).ClickAndExpectAsync(async () =>
            await Assertions.Expect(pagination.Last).ToContainTextAsync("Page 1"));
    }

    [Fact]
    public async Task AuthorsPage_SearchButton_IsBesideInput()
    {
        await Page.GotoRelativeAsync("/all/authors");
        var input = await Page.Locator(".author-filter-input").BoundingBoxAsync();
        var button = await Page.Locator(".author-filter-box button[type='submit']").BoundingBoxAsync();

        input.Should().NotBeNull();
        button.Should().NotBeNull();
        (input!.X + input.Width).Should().BeLessThanOrEqualTo(button!.X);
        input.Y.Should().BeLessThan(button.Y + button.Height);
        button.Y.Should().BeLessThan(input.Y + input.Height);
    }

    [Fact]
    public async Task AuthorsPage_AuthorNameWithDot_LoadsDirectly()
    {
        var response = await Page.GotoAsync($"{BlazorHelpers.BaseUrl}/all/authors/.NET%20Team");

        response.Should().NotBeNull();
        response!.Status.Should().Be(200);
        await Assertions.Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Content by .NET Team" }))
            .ToBeVisibleAsync();
        await Assertions.Expect(Page.Locator(".author-sidebar-link.active")).ToContainTextAsync(".NET Team");
    }

    [Fact]
    public async Task AuthorsPage_ShouldLoad_WithSidebarLayout()
    {
        // Act
        await Page.GotoRelativeAsync("/all/authors");

        // Assert
        await Assertions.Expect(Page).ToHaveTitleAsync("Content by Author - Tech Hub");
        await Assertions.Expect(Page.Locator("main.page-with-sidebar")).ToBeVisibleAsync();
        await Assertions.Expect(Page.Locator("aside.sidebar")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task AuthorsPage_ShouldDisplay_AuthorListInSidebar()
    {
        // Act
        await Page.GotoRelativeAsync("/all/authors");

        // Assert - Sidebar should contain author links
        var authorLinks = Page.Locator(".author-sidebar-link");
        await Assertions.Expect(authorLinks.First).ToBeVisibleAsync();

        var count = await authorLinks.CountAsync();
        count.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task AuthorsPage_NoAuthorSelected_ShowsSelectPrompt()
    {
        // Act
        await Page.GotoRelativeAsync("/all/authors");

        // Assert
        await Assertions.Expect(Page.Locator(".authors-select-prompt")).ToBeVisibleAsync();
        await Assertions.Expect(Page.Locator(".authors-select-prompt")).ToContainTextAsync("Select an author");
    }

    [Fact]
    public async Task AuthorsPage_ClickAuthor_ShowsContentGrid()
    {
        // Arrange
        await Page.GotoRelativeAsync("/all/authors");

        // Get the first author link
        var firstAuthor = Page.Locator(".author-sidebar-link").First;
        await Assertions.Expect(firstAuthor).ToBeVisibleAsync();

        // Act + Assert — retry [click + grid/no-content visible] to cover hydration race
        var contentGrid = Page.Locator(".content-grid");
        var noContent = Page.Locator(".no-content");
        var endOfContent = Page.Locator(".end-of-content");
        await firstAuthor.ClickAndExpectAsync(async () =>
            await Assertions.Expect(contentGrid.Or(noContent).Or(endOfContent).First)
                .ToBeVisibleAsync());

        // Select prompt should no longer be visible
        await Assertions.Expect(Page.Locator(".authors-select-prompt")).Not.ToBeVisibleAsync();
    }

    [Fact]
    public async Task AuthorsPage_ClickAuthor_HighlightsActiveAuthor()
    {
        // Arrange
        await Page.GotoRelativeAsync("/all/authors");
        var firstAuthor = Page.Locator(".author-sidebar-link").First;
        await Assertions.Expect(firstAuthor).ToBeVisibleAsync();

        // Act + Assert — retry [click + active link visible] to cover hydration race
        var activeLink = Page.Locator(".author-sidebar-link.active");
        await firstAuthor.ClickAndExpectAsync(async () =>
            await Assertions.Expect(activeLink).ToBeVisibleAsync());
    }

    [Fact]
    public async Task AuthorsPage_AuthorLinksShowPostCounts()
    {
        // Act
        await Page.GotoRelativeAsync("/all/authors");

        // Assert - Author links should contain post counts in parentheses
        var firstAuthor = Page.Locator(".author-sidebar-link").First;
        await Assertions.Expect(firstAuthor).ToBeVisibleAsync();

        var text = await firstAuthor.TextContentAsync();
        text.Should().NotBeNull();
        text.Should().MatchRegex(@"\(\d+\)");
    }
}
