# Custom Pages API

This document describes the API endpoints for retrieving structured data for specific, highly customized pages in Tech Hub.

**Related Documentation**:

- [Content API](content-api.md) - Standard content endpoints
- [Terminology](terminology.md) - Collection and section definitions

## Overview

While most content in Tech Hub is standard markdown served via generic item endpoints, certain high-value pages require bespoke layouts and structured data that doesn't fit the standard content model. These are "Custom Pages".

**Characteristics**:

- **Hardcoded Endpoints**: Each custom page has a dedicated API endpoint returning structured JSON.
- **Structured Data**: Returns a JSON object specifically shaped for that page's UI requirements (e.g., `LevelsPageData`, `FeaturesPageData`).
- **Composite Content**: Often aggregates data from multiple sources or specific content items.
- **Hybrid Pages**: Some custom pages (like VS Code Updates) use the standard content collection pipeline instead of a dedicated custom pages endpoint, but are still configured as `Custom: true` in section settings.

**Common Use Case**: Landing pages, interactive guides (like "Levels of Enlightenment"), or feature matrices that need specific data structures for frontend rendering.

**Sections with custom pages**:

| Section | Custom Pages |
|---|---|
| `all` | Content by Author (`/all/authors`) |
| `github-copilot` | VS Code Updates, Getting Started, Levels of Enlightenment, The GitHub Copilot Handbook, Tool Tips, Discord, Timeline |
| `ai` | GenAI Basics, GenAI Advanced, GenAI Applied, AI SDLC, Timeline |
| `devops` | DX, SPACE & DORA, Timeline |
| `ml`, `azure`, `dotnet`, `security` | Timeline |

This is 20 custom page collections across 8 sections. Not every one has an endpoint below. The authors page uses the [authors API](content-api.md#authors), VS Code Updates uses its own public endpoint (see [Implementation](#implementation)), Discord is a static page, and the section timelines use the [timeline API](content-api.md#timeline-api) (see [Section Timelines](content-processing.md#section-timelines)).

## Endpoints

Retrieves the structured data required to render the corresponding custom page.

### Developer Experience Space

**Endpoint**: `GET /api/custom-pages/dx-space`
**Data Model**: `DXSpacePageData`
**Description**: Data for the landing page of the Developer Experience Space.

### Getting Started

**Endpoint**: `GET /api/custom-pages/getting-started`
**Data Model**: `GettingStartedPageData`
**Description**: A step-by-step onboarding guide for GitHub Copilot covering license acquisition, VS Code setup, custom instructions, MCP servers, model selection, context management, and prompting tips. Markdown content in each section is rendered to HTML.

### GitHub Copilot Handbook

**Endpoint**: `GET /api/custom-pages/handbook`
**Data Model**: `HandbookPageData`
**Description**: Structured data for the GitHub Copilot Handbook.

### Levels of Enlightenment

**Endpoint**: `GET /api/custom-pages/levels`
**Data Model**: `LevelsPageData`
**Description**: Interactive guide data for the "Levels of Enlightenment" capability model.

### GitHub Copilot Features

**Endpoint**: `GET /api/custom-pages/features`
**Data Model**: `FeaturesPageData`
**Description**: Subscription tier definitions, introductory text and pricing links shown on the GitHub Copilot features page. The features themselves come from the [features API](content-api.md#features-api); this response does not contain them.

### GenAI Basics

**Endpoint**: `GET /api/custom-pages/genai-basics`
**Data Model**: `GenAIPageData`
**Description**: Educational content structural data for the GenAI Basics module.

### GenAI Advanced

**Endpoint**: `GET /api/custom-pages/genai-advanced`
**Data Model**: `GenAIPageData`
**Description**: Educational content structural data for the GenAI Advanced module.

### GenAI Applied

**Endpoint**: `GET /api/custom-pages/genai-applied`
**Data Model**: `GenAIPageData`
**Description**: Real-world application examples and case study data.

### GitHub Copilot Tool Tips

**Endpoint**: `GET /api/custom-pages/tool-tips`
**Data Model**: `ToolTipsPageData`
**Description**: A curated collection of tools, extensions, and resources that enhance the GitHub Copilot experience.

### SDLC (Software Development Life Cycle)

**Endpoint**: `GET /api/custom-pages/sdlc`
**Data Model**: `SDLCPageData`
**Description**: Data mapping GenAI tools and practices to SDLC phases.

### Hero Banner

**Endpoint**: `GET /api/custom-pages/hero-banner`
**Data Model**: `HeroBannerData`
**Description**: Cards for the collapsible announcement banner shown above section content for sections that enable `ShowHeroBanner` (no section enables it in the shipped configuration). All cards are returned regardless of date. Clients filter by `startDate`/`endDate` using the Europe/Brussels timezone. When no active cards remain, the banner is hidden automatically. The Web app keeps this data in `HeroBannerCache` (see [caching.md](caching.md#web-caches)).

## Response Format

**Success Response**: `200 OK`
Returns the specific data object (JSON) for the requested page.

**Error Response**: `404 Not Found`
If the data cannot be constructed or the page definition is missing.

## Implementation

Custom pages content is hydrated from:

1. **Database** (`custom_page_data` table) — JSON objects representing the structured data are stored directly in the database. Admin users can edit the JSON from the admin UI. This is the **only** source of truth for custom page data (database-first).
2. **Aggregation of items** from standard collections (e.g., the timeline pages aggregate the dated events of collection items)

### Admin Management

Custom page JSON data can be viewed and edited from the admin dashboard at `/admin/custom-pages`. Each entry shows:

- **Key** — Unique identifier of the `custom_page_data` row. It matches the endpoint name for most pages (e.g., `dx-space`, `levels`), with one exception: `GET /api/custom-pages/features` reads the key `githubcopilot-features`
- **Description** — Human-readable label
- **Last Updated** — Timestamp of the most recent edit
- **Edit** — Opens a JSON editor modal (`JsonEditorModal`) for in-place editing

Changes made via the admin UI are immediately persisted to the `custom_page_data` database table and reflected on the next page load (no seeding or restart required).

See [src/TechHub.Api/Endpoints/AdminEndpoints.cs](../src/TechHub.Api/Endpoints/AdminEndpoints.cs) for the admin API endpoints and [src/TechHub.Infrastructure/Repositories/CustomPageDataRepository.cs](../src/TechHub.Infrastructure/Repositories/CustomPageDataRepository.cs) for the repository.

The three GenAI endpoints use a special handler that processes markdown content within the JSON and replaces `{{mermaid:id}}` placeholders with actual mermaid diagram code blocks. Other endpoints deserialize JSON directly.

All three GenAI pages (`genai-basics`, `genai-advanced`, `genai-applied`) share a single Razor component (`GenAI.razor`) with three `@page` routes.

The VS Code Updates page (`GitHubCopilotVSCodeUpdates.razor`) is configured as `Custom: true` but does **not** use a custom pages API endpoint. It fetches content via the dedicated public endpoint `GET /api/vscode-updates` (called by `GetPublicVscodeUpdatesAsync` in the Web API client and handled by `GetVscodeUpdatesPublicAsync` in the API), which returns items tracked in the `vscode_update_items` lookup table. See [content-api.md](content-api.md#vs-code-updates-api).

See [src/TechHub.Api/Endpoints/CustomPagesEndpoints.cs](../src/TechHub.Api/Endpoints/CustomPagesEndpoints.cs) for endpoint implementation.

## Content Sources for Custom Pages

Some custom pages are populated by specialized video content tracked in dedicated database tables.

### GitHub Copilot Features Page

The features page (`/github-copilot/features`, `GitHubCopilotFeatures.razor`) is a grid of cards, not a timeline. It shows:

- **The subscriptions** (Free, Student, Pro, Pro+, Max, Business, Enterprise) as cards in the sidebar, at full height (no scroll area of their own). The titles link to the official plans page (the `links.pricing` of the custom page data, <https://github.com/features/copilot/plans>). They come from the custom page data `githubcopilot-features` (`GET /api/custom-pages/features`, edited in the admin like the other custom page data) and were last refreshed from the official plans page and plan documentation by migration `060_github_copilot_plans_update.sql` (usage-based billing with GitHub AI Credits, and the Max plan). The cards describe the plans: they do not filter the features. The timeline of the section does not show them.
- **The intro and the pricing links**, from the same custom page data. (The billing notice that migration 027 added was removed again by migration `059_remove_features_billing_notice.sql`.)
- **The features of the catalog with content and a linked timeline event**, from `GET /api/sections/github-copilot/features`. A feature without a non-roundup timeline event is not shown, even if an admin set its release date or linked content. Content includes curated videos and articles, event sources, and articles that mention the feature (see [Features API](content-api.md#features-api)). Plans and GitHub Enterprise Server support are not catalogued, so the cards neither group by plan nor filter on it.

The cards are in a grid of two columns (one on a phone). A card shows the name at the top (plain text: a card can hold several articles, so a title linking to one of them would be confusing), then the thumbnail of the first YouTube video of the feature (linking to the video page), the description (at most four lines), the content, and badges for the video, the product (only for a child product of GitHub Copilot, like GitHub Copilot CLI) and the release month (the date an admin set, else the earliest GA event date, then launch/release, then preview, and finally the earliest dated event). The content is every item of the feature except the video that is the thumbnail, so a feature with a single article lists that article instead of looking empty. Three items show at first; **+ N more** shows the rest and **Show less** hides them again. Links to videos and articles open in a new tab on a desktop (mouse or trackpad) and keep their normal behaviour on a phone or tablet (see [content-api.md](content-api.md#contentitem-navigation-methods) and [javascript.md](javascript.md#content-links)), so closing the tab brings the reader back to the features page. Only the links and buttons in a card have the hand cursor. A feature without a description of its own is described by its newest dated event, and failing that by the excerpt of its first item, so a card is never just a title. The **With videos** filter keeps the cards that have a YouTube video. Next to the buttons a text field (`text-filter.js`, see [javascript.md](javascript.md#text-filter)) hides the cards whose text (name, description, content, badges) does not contain every typed word; it works together with the buttons.

A feature appears on the page once it has content and a linked timeline event, so a new feature of the catalog needs no page change. Features without events remain editable in the admin catalog (see [admin.md](admin.md)). Missing milestones can be added as source-backed timeline events, not guessed release-date overrides. The test-only `ContentSyncService` can seed features from fixture files, but production never does.

### VS Code Updates

**Location**: Videos stored under `collection_name = 'videos'` and tracked in the `vscode_update_items` lookup table.

Items are automatically identified based on feed name and title pattern rules configured in `appsettings.json` under `ContentProcessor.SubcollectionRules`. When a rule matches, the item is written to `vscode_update_items` in addition to `content_items`.

**Requirements**:

- Feed name and title must match a configured rule (e.g. feed `"Fokko at Work YouTube"`, title starting with `"Visual Studio Code and GitHub Copilot"`)
- `youtube_id` should be available for embedding

**Features**:

- Tracked in the `vscode_update_items` lookup table
- Populates the updates page at `/github-copilot/vscode-updates`
- Latest video is featured prominently
- Fetched via `GET /api/vscode-updates`, which returns the items without a date filter, capped at 100 items

## Custom Page Ordering

Custom pages (non-collection pages like Levels of Enlightenment, Handbook, etc.) support explicit ordering that controls their display in:

- Homepage section card badges
- Horizontal sub-navigation bar

### Configuration

Add the `Order` property to custom page collections in `appsettings.json`:

```json
{
  "Sections": {
    "github-copilot": {
      "Collections": {
        "timeline": {
          "Title": "Timeline",
          "Url": "/github-copilot/timeline",
          "Description": "The dates that articles state",
          "Custom": true,
          "Order": 1
        },
        "levels-of-enlightenment": {
          "Title": "Levels of Enlightenment",
          "Url": "/github-copilot/levels-of-enlightenment",
          "Description": "Progressive learning path",
          "Custom": true,
          "Order": 2
        }
      }
    }
  }
}
```

All 20 custom page collections across 8 sections use this pattern.

### Ordering Rules

1. Custom pages are sorted by `Order` value (lower numbers appear first)
2. If `Order` values are equal, pages are sorted alphabetically by `Title`
3. Regular collections (non-custom) don't use ordering

### Homepage Badge Display

On the homepage section cards:

- All regular collections are shown as badges
- First custom page (lowest `Order`) is always visible
- Additional custom pages are hidden behind a "+X more" button
- Clicking "+X more" permanently reveals remaining custom pages inline
