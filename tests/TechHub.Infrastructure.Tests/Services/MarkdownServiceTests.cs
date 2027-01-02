using FluentAssertions;
using TechHub.Infrastructure.Services;
using TechHub.Infrastructure.Services.RoundupGeneration;

namespace TechHub.Infrastructure.Tests.Services;

/// <summary>
/// Tests for markdown rendering and processing
/// Validates: HTML conversion, excerpt extraction, YouTube embeds
/// 
/// SINGLETON SERVICE: MarkdownService is registered as Singleton in Program.cs
/// Tests use shared instance to mirror production behavior - if someone adds
/// mutable state, parallel execution tests will fail (catching production bugs)
/// </summary>
public class MarkdownServiceTests
{
    // INTENTIONAL: Shared instance mirrors Singleton registration in production
    // This catches bugs if someone adds mutable state to the service
    // See: src/TechHub.Api/Program.cs line 50
    private readonly MarkdownService _service;

    public MarkdownServiceTests()
    {
        _service = new MarkdownService();
    }

    #region ToHtml Tests

    /// <summary>
    /// Test: Basic markdown should convert to HTML tags
    /// Why: Core functionality - markdown to HTML transformation
    /// </summary>
    [Fact]
    public void ToHtml_BasicMarkdown_ConvertsToHtml()
    {
        // Arrange: Simple markdown with headers, paragraphs, lists
        var markdown = """
            # Heading 1
            
            This is a paragraph.
            
            - List item 1
            - List item 2
            """;

        // Act: Convert to HTML
        var html = _service.RenderToHtml(markdown);

        // Assert: Markdown converted to proper HTML elements
        html.Should().Contain("<h1"); // Markdig adds id attributes
        html.Should().Contain(">Heading 1</h1>");
        html.Should().Contain("<p>This is a paragraph.</p>");
        html.Should().Contain("<ul>");
        html.Should().Contain("<li>List item 1</li>");
    }

    [Fact]
    public void ToHtml_RoundupDecimalVersionHeading_MatchesTableOfContentsAnchor()
    {
        const string Heading = "Multi-model Copilot gets real: GPT-6.1 Sol, Claude Sonnet 5.5, and HydraFusion routing";
        var markdown = $"## {Heading}";

        var toc = RoundupContentBuilder.BuildTableOfContents(markdown);
        var html = _service.RenderToHtml(markdown);

        toc.Should().Contain("(#multi-model-copilot-gets-real-gpt-6.1-sol-claude-sonnet-5.5-and-hydrafusion-routing)");
        html.Should().Contain("id=\"multi-model-copilot-gets-real-gpt-6.1-sol-claude-sonnet-5.5-and-hydrafusion-routing\"");
    }

    /// <summary>
    /// Test: GitHub Flavored Markdown features should work
    /// Why: We use GFM extensions (tables, task lists, strikethrough)
    /// </summary>
    [Fact]
    public void ToHtml_GitHubFlavoredMarkdown_SupportsGFMFeatures()
    {
        // Arrange: GFM-specific syntax (table and strikethrough)
        var markdown = """
            | Header 1 | Header 2 |
            |----------|----------|
            | Cell 1   | Cell 2   |
            
            ~~strikethrough~~
            """;

        // Act: Render GFM features
        var html = _service.RenderToHtml(markdown);

        // Assert: GFM features properly rendered
        // Note: Bootstrap extension adds class="table" to tables
        (html.Contains("<table>", StringComparison.Ordinal) || html.Contains("<table class=\"table\">", StringComparison.Ordinal)).Should().BeTrue(
            "Expected table element with or without Bootstrap class");
        html.Should().Contain("<th>Header 1</th>");
        html.Should().Contain("<td>Cell 1</td>");
        html.Should().Contain("<del>strikethrough</del>");
    }

    /// <summary>
    /// Test: Empty or whitespace input should return empty string
    /// Why: Defensive programming - handle edge cases gracefully
    /// Note: null is handled by ArgumentNullException.ThrowIfNull (tested separately)
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ToHtml_EmptyInput_ReturnsEmptyString(string? input)
    {
        // Act: Process empty/whitespace markdown
        var html = _service.RenderToHtml(input!);

        // Assert: Returns empty string (no exceptions)
        html.Should().BeEmpty();
    }

    /// <summary>
    /// Test: Auto-linking URLs should work
    /// Why: Convenience feature - bare URLs become clickable links
    /// </summary>
    [Fact]
    public void ToHtml_AutoLinks_ConvertsUrlsToLinks()
    {
        // Arrange: Bare URL in markdown
        var markdown = "Check out https://github.com/features/copilot";

        // Act: Convert with auto-linking enabled
        var html = _service.RenderToHtml(markdown);

        // Assert: URL wrapped in <a> tag with target="_blank" for external links
        html.Should().Contain("<a href=\"https://github.com/features/copilot\" target=\"_blank\" rel=\"noopener noreferrer\">");
    }

    #endregion

    #region ExtractExcerpt Tests

    /// <summary>
    /// Test: Excerpt marker should extract content before marker
    /// Why: Standard excerpt pattern in Tech Hub content files
    /// </summary>
    [Fact]
    public void ExtractExcerpt_WithMarker_ReturnsContentBeforeMarker()
    {
        // Arrange: Markdown with excerpt_end marker
        var markdown = """
            This is the excerpt.
            
            It can span multiple paragraphs.
            
            <!--excerpt_end-->
            
            This is the full article content.
            With more details here.
            """;

        // Act: Extract excerpt
        var excerpt = _service.ExtractExcerpt(markdown);

        // Assert: Only content before marker returned (plain text)
        excerpt.Should().Contain("This is the excerpt");
        excerpt.Should().Contain("multiple paragraphs");
        excerpt.Should().NotContain("full article content");
        excerpt.Should().NotContain("<!--excerpt_end-->");
    }

    /// <summary>
    /// Test: Without marker, should return first paragraph
    /// Why: Fallback behavior when no explicit excerpt defined
    /// </summary>
    [Fact]
    public void ExtractExcerpt_WithoutMarker_ReturnsFirstParagraph()
    {
        // Arrange: Markdown without excerpt marker
        var markdown = """
            First paragraph here.
            
            Second paragraph here.
            
            Third paragraph here.
            """;

        // Act: Extract excerpt (fallback mode)
        var excerpt = _service.ExtractExcerpt(markdown);

        // Assert: First paragraph returned, others excluded
        excerpt.Should().Contain("First paragraph");
        excerpt.Should().NotContain("Second paragraph");
        excerpt.Should().NotContain("Third paragraph");
    }

    /// <summary>
    /// Test: Long excerpt should be truncated to maxLength (default 1000)
    /// Why: Prevents excessively long excerpts in listings
    /// </summary>
    [Fact]
    public void ExtractExcerpt_LongContent_TruncatesToMaxLength()
    {
        // Arrange: Very long first paragraph (1500+ characters)
        var markdown = new string('A', 1500);

        // Act: Extract excerpt with default maxLength (1000)
        var excerpt = _service.ExtractExcerpt(markdown);

        // Assert: Truncated to ~1000 chars with ellipsis
        excerpt.Length.Should().BeLessThanOrEqualTo(1003); // 1000 + "..."
        excerpt.Should().EndWith("...");
    }

    /// <summary>
    /// Test: Markdown formatting should be stripped from excerpt
    /// Why: Excerpts are plain text (no HTML/markdown in summaries)
    /// </summary>
    [Fact]
    public void ExtractExcerpt_FormattedMarkdown_StripsFormatting()
    {
        // Arrange: Markdown with various formatting
        var markdown = """
            # Heading
            
            This has **bold** and *italic* and `code` and [a link](https://example.com).
            
            <!--excerpt_end-->
            """;

        // Act: Extract excerpt
        var excerpt = _service.ExtractExcerpt(markdown);

        // Assert: All formatting removed (plain text only)
        excerpt.Should().NotContain("#");
        excerpt.Should().NotContain("**");
        excerpt.Should().NotContain("*");
        excerpt.Should().NotContain("`");
        excerpt.Should().NotContain("[");
        excerpt.Should().NotContain("](");
        excerpt.Should().Contain("bold and italic and code and a link");
    }

    /// <summary>
    /// Test: Empty markdown should return empty excerpt
    /// Why: Defensive programming - handle edge cases
    /// </summary>
    [Fact]
    public void ExtractExcerpt_EmptyMarkdown_ReturnsEmpty()
    {
        // Act: Extract from empty content
        var excerpt = _service.ExtractExcerpt(string.Empty);

        // Assert: Empty string returned (no exceptions)
        excerpt.Should().BeEmpty();
    }

    #endregion

    #region ProcessYouTubeEmbeds Tests

    /// <summary>
    /// Test: YouTube shortcode should convert to iframe embed
    /// Why: Tech Hub uses [YouTube: ID] syntax for video embeds
    /// </summary>
    [Fact]
    public void ProcessYouTubeEmbeds_ValidShortcode_ConvertsToIframe()
    {
        // Arrange: Markdown with YouTube shortcode
        var markdown = "Watch this video: [YouTube: dQw4w9WgXcQ]";

        // Act: Process YouTube embeds
        var result = _service.ProcessYouTubeEmbeds(markdown);

        // Assert: Shortcode replaced with iframe HTML using privacy-enhanced mode
        result.Should().Contain("<iframe");
        result.Should().Contain("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ");
        result.Should().Contain("allowfullscreen");
        result.Should().Contain("class=\"video-container\"");
        result.Should().NotContain("[YouTube:");
        result.Should().NotContain("www.youtube.com"); // Ensure privacy-enhanced domain is used
    }

    /// <summary>
    /// Test: Multiple YouTube embeds should all be processed
    /// Why: Articles may contain multiple videos
    /// </summary>
    [Fact]
    public void ProcessYouTubeEmbeds_MultipleVideos_ConvertsAll()
    {
        // Arrange: Multiple YouTube shortcodes
        var markdown = """
            First video: [YouTube: video1]
            
            Second video: [YouTube: video2]
            """;

        // Act: Process all embeds
        var result = _service.ProcessYouTubeEmbeds(markdown);

        // Assert: Both converted to iframes
        result.Should().Contain("embed/video1");
        result.Should().Contain("embed/video2");
        System.Text.RegularExpressions.Regex.Count(result, "<iframe").Should().Be(2);
    }

    /// <summary>
    /// Test: Case-insensitive YouTube tag matching
    /// Why: Allow [youtube:] and [YouTube:] and [YOUTUBE:]
    /// </summary>
    [Theory]
    [InlineData("[YouTube: abc123]")]
    [InlineData("[youtube: abc123]")]
    [InlineData("[YOUTUBE: abc123]")]
    public void ProcessYouTubeEmbeds_CaseInsensitive_Converts(string shortcode)
    {
        // Act: Process with different casing
        var result = _service.ProcessYouTubeEmbeds(shortcode);

        // Assert: All cases converted to iframe
        result.Should().Contain("embed/abc123");
    }

    /// <summary>
    /// Test: Template youtube tag format should convert to iframe
    /// Why: Migrated content uses {% youtube VIDEO_ID %} syntax
    /// </summary>
    [Theory]
    [InlineData("{% youtube abc123 %}")]
    [InlineData("{%youtube abc123%}")]
    [InlineData("{% youtube  abc123  %}")]
    [InlineData("{% YOUTUBE abc123 %}")]
    public void ProcessYouTubeEmbeds_TemplateTagFormat_ConvertsToIframe(string tag)
    {
        // Act: Process template youtube tag
        var result = _service.ProcessYouTubeEmbeds(tag);

        // Assert: Converted to iframe embed
        result.Should().Contain("embed/abc123");
        result.Should().Contain("video-container");
        result.Should().NotContain("{%");
    }

    /// <summary>
    /// Test: Markdown without YouTube tags should remain unchanged
    /// Why: Only process content with video embeds
    /// </summary>
    [Fact]
    public void ProcessYouTubeEmbeds_NoEmbeds_ReturnsOriginal()
    {
        // Arrange: Regular markdown without YouTube tags
        var markdown = "Just regular text with no videos.";

        // Act: Process (no embeds to replace)
        var result = _service.ProcessYouTubeEmbeds(markdown);

        // Assert: Original markdown unchanged
        result.Should().Be(markdown);
    }

    /// <summary>
    /// Test: Empty input should return empty string
    /// Why: Defensive programming
    /// </summary>
    [Fact]
    public void ProcessYouTubeEmbeds_EmptyInput_ReturnsEmpty()
    {
        // Act: Process empty content
        var result = _service.ProcessYouTubeEmbeds(string.Empty);

        // Assert: Empty string returned
        result.Should().BeEmpty();
    }

    #endregion

    #region Integration Tests

    /// <summary>
    /// Test: Full processing pipeline (YouTube → HTML)
    /// Why: Real-world usage combines YouTube processing + HTML rendering
    /// </summary>
    [Fact]
    public void FullPipeline_YouTubeAndMarkdown_ProcessesBoth()
    {
        // Arrange: Markdown with YouTube embed and formatting
        var markdown = """
            # Video Tutorial
            
            Watch this tutorial:
            
            [YouTube: tutorial123]
            
            **Key points:**
            - Point 1
            - Point 2
            """;

        // Act: Process YouTube, then convert to HTML
        var withYouTube = _service.ProcessYouTubeEmbeds(markdown);
        var html = _service.RenderToHtml(withYouTube);

        // Assert: Both transformations applied
        html.Should().Contain("<h1"); // Markdig adds id attributes
        html.Should().Contain(">Video Tutorial</h1>");
        html.Should().Contain("embed/tutorial123");
        html.Should().Contain("<strong>Key points:</strong>");
        html.Should().Contain("<ul>");
    }

    #endregion

    #region Sanitization Tests

    [Fact]
    public void RenderToHtml_ScriptTag_IsRemoved()
    {
        // Arrange
        var markdown = "Hello\n\n<script>alert('xss')</script>\n\nWorld";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("<script");
        html.Should().NotContain("alert('xss')");
        html.Should().Contain("Hello").And.Contain("World");
    }

    [Fact]
    public void RenderToHtml_EventHandlerAttribute_IsRemoved()
    {
        // Arrange
        var markdown = "<img src=\"x\" onerror=\"alert(1)\" alt=\"pic\">";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("onerror");
        html.Should().Contain("<img");
    }

    [Theory]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>")]
    [InlineData("<a href=\"JaVaScRiPt:alert(1)\">click</a>")]
    [InlineData("<a href=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\">click</a>")]
    public void RenderToHtml_DangerousLinkScheme_IsRemoved(string markdown)
    {
        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("javascript:");
        html.Should().NotContainEquivalentOf("data:text/html");
    }

    [Fact]
    public void RenderToHtml_GenericAttributesOnclick_IsRemoved()
    {
        // Arrange: Markdig generic attributes syntax {onclick=...}
        var markdown = "A paragraph {onclick=\"alert(1)\"}";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("onclick");
    }

    [Fact]
    public void RenderToHtml_IframeFromUntrustedHost_IsRemoved()
    {
        // Arrange
        var markdown = "<iframe src=\"https://evil.example.com/phish\"></iframe>";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("<iframe");
        html.Should().NotContain("evil.example.com");
    }

    [Fact]
    public void RenderToHtml_IframeWithJavascriptSource_IsRemoved()
    {
        // Arrange
        var markdown = "<iframe src=\"javascript:alert(1)\"></iframe>";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("<iframe");
        html.Should().NotContainEquivalentOf("javascript:");
    }

    [Fact]
    public void RenderToHtml_YouTubeEmbed_IsPreserved()
    {
        // Arrange
        var markdown = _service.ProcessYouTubeEmbeds("[YouTube: dQw4w9WgXcQ]");

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().Contain("<iframe");
        html.Should().Contain("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ");
        html.Should().Contain("allowfullscreen");
        html.Should().Contain("video-container");
    }

    [Fact]
    public void RenderToHtml_TaskListCheckbox_IsPreserved()
    {
        // Arrange
        var markdown = "- [x] Done\n- [ ] Todo";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().Contain("type=\"checkbox\"");
        html.Should().Contain("checked");
    }

    [Fact]
    public void RenderToHtml_NonCheckboxInput_IsRemoved()
    {
        // Arrange
        var markdown = "<input type=\"text\" name=\"password\">";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().NotContainEquivalentOf("<input");
    }

    [Fact]
    public void RenderToHtml_ExternalLink_KeepsTargetBlankAndRel()
    {
        // Arrange
        var markdown = "[site](https://example.com/page)";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().Contain("href=\"https://example.com/page\"");
        html.Should().Contain("target=\"_blank\"");
        html.Should().Contain("rel=\"noopener noreferrer\"");
    }

    [Fact]
    public void RenderToHtml_HashLinkAndHeadingId_ArePreserved()
    {
        // Arrange
        var markdown = "# My Heading\n\n[jump](#my-heading)";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().Contain("id=\"my-heading\"");
        html.Should().Contain("href=\"#my-heading\"");
    }

    [Fact]
    public void RenderToHtml_MermaidDiagram_IsPreserved()
    {
        // Arrange
        var markdown = "```mermaid\ngraph TD; A-->B;\n```";

        // Act
        var html = _service.RenderToHtml(markdown);

        // Assert
        html.Should().Contain("class=\"mermaid\"");
        html.Should().Contain("graph TD;");
    }

    #endregion

    #region Singleton Stateless Verification

    /// <summary>
    /// CRITICAL: Verifies MarkdownService is stateless (required for Singleton)
    /// This test will FAIL if someone adds mutable state to the service
    /// Production uses Singleton registration, so this catches production-breaking bugs
    /// </summary>
    [Fact]
    public async Task RenderToHtml_ParallelExecution_ProducesConsistentResults()
    {
        // Arrange: Same markdown for all parallel calls
        var markdown = """
            # Test Heading
            
            This is a **test** paragraph with `code`.
            
            - Item 1
            - Item 2
            """;

        // Get expected result from first call
        var expectedHtml = _service.RenderToHtml(markdown);

        // Act: Execute 100 parallel calls to shared instance
        // If service has mutable state, results will differ
        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await Task.Yield(); // Force async execution on thread pool
            return _service.RenderToHtml(markdown);
        });

        var results = await Task.WhenAll(tasks);

        // Assert: ALL results must be identical (proves stateless)
        foreach (var html in results)
        {
            html.Should().Be(expectedHtml);
        }
    }

    /// <summary>
    /// CRITICAL: Verifies ExtractExcerpt is stateless
    /// </summary>
    [Fact]
    public async Task ExtractExcerpt_ParallelExecution_ProducesConsistentResults()
    {
        // Arrange
        var markdown = """
            First paragraph with lots of content.
            
            <!--excerpt_end-->
            
            Full article continues here.
            """;

        var expectedExcerpt = _service.ExtractExcerpt(markdown);

        // Act: 100 parallel calls
        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await Task.Yield();
            return _service.ExtractExcerpt(markdown);
        });

        var results = await Task.WhenAll(tasks);

        // Assert: All identical
        foreach (var excerpt in results)
        {
            excerpt.Should().Be(expectedExcerpt);
        }
    }

    /// <summary>
    /// CRITICAL: Verifies ProcessYouTubeEmbeds is stateless
    /// </summary>
    [Fact]
    public async Task ProcessYouTubeEmbeds_ParallelExecution_ProducesConsistentResults()
    {
        // Arrange
        var markdown = "Watch this: [YouTube: abc123]";
        var expected = _service.ProcessYouTubeEmbeds(markdown);

        // Act: 100 parallel calls
        var tasks = Enumerable.Range(0, 100).Select(async _ =>
        {
            await Task.Yield();
            return _service.ProcessYouTubeEmbeds(markdown);
        });

        var results = await Task.WhenAll(tasks);

        // Assert: All identical
        foreach (var result in results)
        {
            result.Should().Be(expected);
        }
    }

    #endregion
}
