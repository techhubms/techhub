# SEO (Search Engine Optimization)

Tech Hub implements SEO best practices to ensure content is discoverable and properly indexed by search engines.

## Server-Side Rendering (SSR)

All content is server-side rendered via Blazor's global InteractiveServer mode with prerendering enabled. This ensures:

- Search engines see complete HTML content
- Fast initial page load (prerendered HTML delivered before SignalR connects)
- Proper meta tags in initial response
- Social media previews work correctly

See [render-modes.md](render-modes.md) for the render mode architecture and PersistentComponentState pattern.

## SeoMetaTags Component

All SEO head tags are rendered by the `SeoMetaTags` shared component (`src/TechHub.Web/Components/SeoMetaTags.razor`). Pages use this component instead of writing `<HeadContent>` blocks directly.

The component emits:

- `<meta name="page-path">` — normalized current URL path (lowercased); used by E2E tests to detect when HeadContent has been updated after navigation
- `<meta name="description">` — truncated to 160 characters, HTML stripped
- Open Graph tags (`og:type`, `og:title`, `og:description`, `og:url`, `og:site_name`, `og:locale`)
- Article-specific Open Graph properties (`article:published_time`, `article:modified_time`, `article:author`, `article:section`, `article:tag`) for Article and Video content types. `article:modified_time` repeats the publication date, and `article:tag` is capped at 10 tags
- Twitter Card tags (`twitter:card`, `twitter:title`, `twitter:description`)
- JSON-LD structured data (schema type depends on `ContentType` parameter)
- A second `BreadcrumbList` JSON-LD block when the `Breadcrumbs` parameter contains at least two items
- `<link rel="canonical">` — normalized (lowercased, query-stripped) canonical URL
- `<link rel="alternate" type="application/rss+xml">` — RSS autodiscovery (when `RssFeedUrl` parameter is set)

**Important**: All SEO `<HeadContent>` MUST be rendered from page components, not from the layout. Blazor's `HeadOutlet @rendermode="InteractiveServer"` does not render layout `HeadContent` during SSR prerendering. Only `HeadContent` from page-level components (inside `@Body`) is included in the prerendered HTML that search engines see.

### Content Types

The `SeoContentType` enum controls which JSON-LD schema is generated and the Open Graph `og:type` value:

| Content type | JSON-LD schema | `og:type` | Used by |
|---|---|---|---|
| `Website` | `WebSite` | `website` | Homepage, custom pages (Features, Handbook, Levels, etc.), About |
| `Article` | `Article` | `article` | Content detail pages (non-video) |
| `Video` | `VideoObject` | `article` | Video content items, VS Code Updates (selected video detail) |
| `Collection` | `CollectionPage` | `website` | Section/collection listing pages, VS Code Updates (index view) |

### JSON-LD Schemas

**Article**: includes `headline`, `description`, `url`, `publisher`, `author` (when present), `datePublished`, `dateModified`, `keywords` (up to 20), and `articleSection` (when present).

**VideoObject**: includes `name`, `description`, `publisher`, `uploadDate`, `contentUrl` (external video URL), `embedUrl` (YouTube embed URL derived automatically from watch/youtu.be URLs) and `thumbnailUrl` (YouTube thumbnail, when the video is a YouTube URL).

**CollectionPage**: includes `name`, `description`, `url`, and `publisher`.

**WebSite**: includes `name`, `description`, and `url`.

**BreadcrumbList**: generated alongside the main schema when at least two `BreadcrumbItem` values are passed. Each item carries `position`, `name`, and an absolute `item` URL.

## Page Titles

Each page has a descriptive title using `<PageTitle>`. Title patterns:

- **Homepage**: `Tech Hub - Microsoft Technology News & Resources`
- **Section**: `Artificial Intelligence - Tech Hub` (the section title from configuration)
- **Collection**: `News - Artificial Intelligence - Tech Hub`
- **Content Item**: `Article Title - Tech Hub`
- **Custom pages and other pages**: `{Page title} - Tech Hub`
- **About and MCP pages**: `About Us - {site name}`, `MCP Server - {site name}`, where the site name follows the domain branding
- **Newsletter and admin pages**: `... - TechHub`, `... - TechHub Admin`

## Meta Description

The `SeoMetaTags` component generates the meta description from the `Description` parameter. Descriptions are automatically stripped of HTML tags, whitespace-normalized, and truncated to 160 characters at a word boundary with an ellipsis appended when truncated.

## Canonical URLs

Every page that uses `SeoMetaTags` automatically receives a canonical URL. The component computes the canonical URL by normalizing the current path (lowercased, query parameters stripped) and combining it with the base URI. Individual pages do not need to add their own canonical tags.

## Open Graph Tags

Open Graph tags are emitted by the `SeoMetaTags` component for every page. Always present: `og:type`, `og:title`, `og:description`, `og:url`, `og:site_name`, `og:locale`. Content items and videos additionally receive `article:published_time`, `article:author`, `article:section`, and per-tag `article:tag` properties.

`og:image` is emitted when the `ImageUrl` parameter is set. All non-content pages default to `/images/section-backgrounds/none-og.jpg` (1200×417). `og:image:width` and `og:image:height` are emitted alongside when known dimensions are provided via `ImageWidth`/`ImageHeight` parameters. Video detail pages use the YouTube `maxresdefault.jpg` thumbnail as `og:image` without width/height (dimensions vary); roundup pages use the default image. News, blog, and community content items suppress `og:image` entirely (externally-owned content).

## Twitter Cards

Twitter Card tags are emitted by the `SeoMetaTags` component. When an `og:image` is present, `twitter:card` is set to `summary_large_image` and `twitter:image` is also emitted; otherwise `twitter:card` is `summary`. Always present: `twitter:card`, `twitter:title`, `twitter:description`.

## robots.txt

The `robots.txt` file is served as a static file from `src/TechHub.Web/wwwroot/robots.txt`. It allows crawlers on all content while disallowing these paths:

- `/_blazor` — Blazor SignalR negotiation traffic
- `/_framework` — .NET framework assets
- `/api/` — Internal API (not meant for crawlers)
- `/swagger/` — API documentation UI
- `/health` and `/alive` — Health check endpoints
- `/version` — Deployment version probe
- `/not-found` — 404 error page (not a real content destination)
- `/Error` — ASP.NET error handler page
- `/all/authors` — Author pages: they only list content that the section pages list too, and crawling them caused most of the site's page traffic
- `/admin` — Admin section (not for public indexing)

Crawlers that the server refuses altogether are listed separately, see [url-routing.md](url-routing.md#crawler-blocking).

The file also points crawlers to `https://tech.hub.ms/sitemap.xml`.

## XML Sitemap

The sitemap is available at `GET /sitemap.xml` on the web domain (proxied from `GET /api/sitemap`). It returns `application/xml` and includes:

**Static entries:**

| URL | Priority |
|-----|----------|
| Homepage | 1.0 |
| Section pages (e.g. `/ai`, `/devops`) — "all" section excluded | 0.9 |
| Collection pages (e.g. `/ai/videos`) | 0.8 |

**Dynamic entries (priority 0.6):**

Content items from the database where `collection NOT IN ('news', 'blogs', 'community')`. These collections link externally and have no detail page on the site. Only collections with real detail pages (`videos`, `roundups`, custom collections) are included. Each entry includes a `<lastmod>` date derived from the item's `DateEpoch`.

URL routing for dynamic entries follows the same rules as the site navigation: internal content (including `roundups`) routes to `/{primarySection}/{collection}/{slug}`.

The dynamic items are cached in memory under the key `"sitemap:items"` for 30 minutes, and the cache is cleared whenever content changes (see [caching.md](caching.md#server-side-caching)).

**Implementation files:**

- `src/TechHub.Api/Endpoints/SitemapEndpoints.cs` — XML generation
- `src/TechHub.Infrastructure/Repositories/ContentRepository.cs` — `GetSitemapItemsAsync()`
- `src/TechHub.Core/Models/Core/SitemapItem.cs` — Lightweight record
- `src/TechHub.Web/Program.cs` — `/sitemap.xml` proxy route

## RSS Feeds

RSS feeds enable content syndication and feed readers. RSS autodiscovery `<link>` tags are rendered by `SeoMetaTags` when the `RssFeedUrl` parameter is provided. The homepage uses `/all/feed.xml` and section pages use `/{sectionName}/feed.xml`. Content detail pages do not have an RSS feed link.

See [rss-feeds.md](rss-feeds.md) for RSS endpoint documentation.

## Semantic HTML

Proper semantic HTML structure improves SEO by helping search engines understand content hierarchy.

See [page-structure.md](page-structure.md) for semantic HTML requirements:

- Use `<main>` for primary content
- Use `<article>` for self-contained content
- Use `<section>` for thematic groupings
- Use `<nav>` for navigation
- Use `<aside>` for sidebars
- Use proper heading hierarchy (`<h1>` → `<h2>` → `<h3>`)

## URL Structure

URLs follow a hierarchical pattern:

- **Sections**: `/{sectionName}` (e.g., `/ai`, `/github-copilot`)
- **Collections**: `/{sectionName}/{collectionName}` (e.g., `/ai/news`)
- **Content**: `/{sectionName}/{collectionName}/{slug}` (e.g., `/ai/news/example-article`). Date prefixes from old URLs (`2025-01-15-example-article`) are stripped and redirected, see [url-routing.md](url-routing.md#url-normalization)

This structure:

- Reflects content hierarchy
- Uses human-readable slugs
- Includes keywords relevant to content
- Enables breadcrumb navigation

For the full request processing pipeline — subdomain redirects, URL normalization, static files, probe filtering, and Blazor routing — see [url-routing.md](url-routing.md).

## SEO Coverage

These page types have full `SeoMetaTags` coverage. The newsletter, not-found and error pages don't use it:

| Page type | Content type | Description source |
|---|---|---|
| Homepage | `Website` | Static (configured in component) |
| Section/collection listing | `Collection` | Section/collection metadata from API |
| Content detail (article) | `Article` | Content item summary from API |
| Content detail (video) | `Video` | Content item summary from API |
| Custom pages | `Website` | `description` field in Custom Page database entry |
| VS Code Updates (index) | `Collection` | Static description |
| VS Code Updates (selected video) | `Video` | Video title and summary from page data |
| About | `Website` | Static description |

Custom page data objects stored in the database each contain a top-level `description` field used for the meta description and Open Graph tags. This field is required in the corresponding `PageData` C# model.

## Implementation Reference

- SEO meta tags: [src/TechHub.Web/Components/SeoMetaTags.razor](../src/TechHub.Web/Components/SeoMetaTags.razor)
- Homepage: [src/TechHub.Web/Components/Pages/Home.razor](../src/TechHub.Web/Components/Pages/Home.razor)
- Content detail pages: [src/TechHub.Web/Components/Pages/ContentItem.razor](../src/TechHub.Web/Components/Pages/ContentItem.razor)
- Section and collection listing pages: [src/TechHub.Web/Components/Pages/SectionCollection.razor](../src/TechHub.Web/Components/Pages/SectionCollection.razor)
- Custom pages: `src/TechHub.Web/Components/Pages/` (GitHubCopilotFeatures, GitHubCopilotHandbook, GitHubCopilotLevels, GitHubCopilotToolTips, GitHubCopilotGettingStarted, GitHubCopilotDiscord, GenAI, AISDLC, DXSpace)
- VS Code Updates: [src/TechHub.Web/Components/Pages/GitHubCopilotVSCodeUpdates.razor](../src/TechHub.Web/Components/Pages/GitHubCopilotVSCodeUpdates.razor)
- About page: [src/TechHub.Web/Components/Pages/About.razor](../src/TechHub.Web/Components/Pages/About.razor)
- RSS feeds: [rss-feeds.md](rss-feeds.md)
