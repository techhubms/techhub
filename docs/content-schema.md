# Content Entity Schema

This document defines the schema for `ContentItem` records stored in the PostgreSQL `content_items` table.

## Source of Truth

The PostgreSQL database is the **single source of truth** for all content. There are no content files checked into the repository. Content enters the database through two paths:

1. **RSS pipeline** — `ContentProcessingBackgroundService` fetches feeds when their individual polling interval is due (default 60 minutes), runs AI categorization via Azure OpenAI, and upserts into `content_items`. See [content-processing.md](content-processing.md).
2. **Admin UI / ad-hoc processing** — Admins can submit individual URLs (including YouTube videos and GitHub Copilot Feature items) through the admin panel for immediate AI processing and insertion.

> **Note**: `ContentSyncService` (in `tests/TechHub.TestUtilities/`) exists only for **integration tests**. It reads markdown fixture files under `tests/TechHub.TestUtilities/TestCollections/` and seeds the test database. It is never used in production or staging.

## Database Table: `content_items`

See the full DDL in [src/TechHub.Infrastructure/Data/Migrations/postgres/001_initial_schema.sql](../src/TechHub.Infrastructure/Data/Migrations/postgres/001_initial_schema.sql).

### Core Columns

| Column | Type | Required | Description |
|--------|------|----------|-------------|
| `slug` | TEXT | Yes | URL-safe identifier. Primary key with `collection_name`. |
| `collection_name` | TEXT | Yes | `news`, `blogs`, `videos`, `community`, `roundups` |
| `title` | TEXT | Yes | Plain text title (no HTML/markdown) |
| `author` | TEXT | Yes | Author or presenter name |
| `date_epoch` | BIGINT | Yes | Unix timestamp (seconds). For RSS items this is the feed publication date. |
| `primary_section_name` | TEXT | Yes | Primary section: `ai`, `azure`, `github-copilot`, `dotnet`, `devops`, `security`, `ml` |
| `external_url` | TEXT | Yes | Source URL. For YouTube videos this is the YouTube URL. Roundups store their internal path, `/{section}/roundups/{slug}`. |
| `feed_name` | TEXT | Yes | Display name of the originating RSS feed (or `"TechHub"` for admin-added items). |
| `excerpt` | TEXT | Yes | Plain-text summary, max ~200 words. Used in cards, meta descriptions, RSS. |
| `content` | TEXT | Yes | Full body content in markdown format. |
| `tags_csv` | TEXT | Yes | Comma-delimited normalized tags, e.g. `,AI,GitHub Copilot,`. |
| `content_hash` | TEXT | Yes | SHA-256 hex digest for change detection. For feed items it covers title, content and excerpt. For roundups it covers the content only. |
| `ai_metadata` | JSONB | No | AI-extracted roundup metadata (summary, topics, relevance). See [content-processing.md](content-processing.md#roundup-metadata). |
| `created_at` / `updated_at` | TIMESTAMPTZ | Yes | Row audit timestamps. `created_at` decides which week an item belongs to in the weekly roundup. |
| `search_vector` | TSVECTOR | Generated | Full-text search vector built by the database from title, excerpt, content, feed name, collection name and primary section name. Never written by the application. See [filtering.md](filtering.md#search-implementation). |

Earlier versions of the table also had `subcollection_name`, `plans`, `ghes_support` and `draft`. Migration 016 moved them into the dedicated tables described below and dropped them.

### Section Flags (denormalized for fast filtering)

| Column | Type | Description |
|--------|------|-------------|
| `is_ai` | BOOLEAN | Content belongs to the `ai` section |
| `is_azure` | BOOLEAN | Content belongs to the `azure` section |
| `is_dotnet` | BOOLEAN | Content belongs to the `dotnet` section |
| `is_devops` | BOOLEAN | Content belongs to the `devops` section |
| `is_github_copilot` | BOOLEAN | Content belongs to the `github-copilot` section |
| `is_ml` | BOOLEAN | Content belongs to the `ml` section |
| `is_security` | BOOLEAN | Content belongs to the `security` section |
| `sections_bitmask` | INTEGER | Bitwise combination of section flags for fast multi-section queries |

## Domain Model Mapping

How `content_items` columns map to C# properties in `TechHub.Core.Models.ContentItem`:

| DB Column | C# Property | Type | Notes |
|-----------|-------------|------|-------|
| `slug` | `Slug` | `string` | |
| `title` | `Title` | `string` | |
| `author` | `Author` | `string` | |
| `date_epoch` | `DateEpoch` | `long` | Unix timestamp (seconds) |
| `collection_name` | `CollectionName` | `string` | |
| `primary_section_name` | `PrimarySectionName` | `string` | |
| `external_url` | `ExternalUrl` | `string` | |
| `feed_name` | `FeedName` | `string` | |
| `excerpt` | `Excerpt` | `string` | |
| `tags_csv` | `Tags` | `IReadOnlyList<string>` | Parsed from CSV |
| Section booleans | `Sections` | `IReadOnlyList<string>` | Reconstructed from booleans |

`ContentItem` is the list model and carries no body. `content` and the rendered HTML live on `ContentItemDetail`, which is returned only by the detail endpoint.

## Section Names

Valid `primary_section_name` values (also used in `section_names` multi-value context):

- `ai` — Artificial Intelligence
- `azure` — Microsoft Azure
- `github-copilot` — GitHub Copilot
- `dotnet` — .NET
- `devops` — DevOps
- `security` — Security
- `ml` — Machine Learning

If content is tagged `github-copilot` it should also include `ai` (unless it's purely about Copilot administration/configuration).

## Collection Names

| `collection_name` | Description |
|-------------------|-------------|
| `news` | News articles (links externally) |
| `blogs` | Blog posts (links externally) |
| `community` | Community posts (links externally) |
| `videos` | YouTube videos (internal pages at `/section/videos/slug`) |
| `roundups` | TechHub-authored section roundups (internal at `/{section}/roundups/{slug}`) |

External-linking collections (`news`, `blogs`, `community`) use `external_url` for navigation. Internal collections (`videos`, `roundups`) show content on TechHub pages.

## GitHub Copilot Features

The features of GitHub Copilot are features of the GitHub Copilot product in the product catalog (see [Product Catalog](product-catalog.md)), not content items. A feature is a row in `product_features` and can link to any number of content items (typically videos) through `product_feature_content`. They are shown in two places: as cards on the features page `/github-copilot/features` (see [Features page](custom-pages.md#github-copilot-features-page)), when they have content, and through their dated events on the timeline of the GitHub Copilot section (see [Timeline Events](content-processing.md#timeline-events)). The consolidated migration `050_product_catalog.sql` imports the legacy `ghc_features` and `ghc_feature_content` data into the catalog and timeline events, then drops the legacy tables.

### `product_features` table

The features of a product:

| Column | Type | Description |
|---|---|---|
| `id` | `bigint` PK | Identifier |
| `product_id` | `bigint` FK → `products.id` | The product the feature belongs to |
| `name` | `text` | Feature name, unique per product ignoring case |
| `slug` | `text` | Unique slug. Generated from the name when not given |
| `description` | `text` | Short description of the feature |
| `release_date` | `bigint` | Unix epoch timestamp of midnight UTC of the release date (nullable) |
| `created_at` / `updated_at` | `timestamptz` | Audit timestamps |

The subscription plans of a feature and whether GitHub Enterprise Server supports it are not stored.

### `product_feature_content` table

Links a feature to one or more content items (videos, blogs). The links are edited in the admin; the features page also counts the items of the feature's dated events and the articles that list it (see [Features page](custom-pages.md#github-copilot-features-page)), and the timeline lists the items of an event as its sources:

| Column | Type | Description |
|---|---|---|
| `feature_id` | `bigint` FK → `product_features.id` | The feature this link belongs to |
| `collection_name` | `text` | Collection of the linked content item |
| `item_slug` | `text` | Slug of the linked content item |
| `is_thumbnail` | `boolean` | Whether this item is the feature's thumbnail (at most one per feature) |
| `sort_order` | `int` | Display order |

### `vscode_update_items` table

Tracks which `videos` items are VS Code monthly update videos:

| Column | Type | Description |
|---|---|---|
| `collection_name` | `text` | Always `videos` |
| `slug` | `text` | The content item slug |

This table is populated automatically by:

- `ContentItemWriteRepository` when the item matches a `vscode-updates` rule in `ContentProcessor.SubcollectionRules`
- `ContentSyncService` when seeding items from `_videos/vscode-updates/` fixture directories (test-only)
- `IGhcFeatureRepository.AddVscodeUpdateItemAsync` for manual admin operations

### API

The timeline of the section is read through `GET /api/sections/github-copilot/timeline` (see [content-api.md](content-api.md#timeline-api)). The features are edited through the admin API (see [admin.md](admin.md#product-catalog)).

## Test Fixture Format

For integration tests only, `ContentSyncService` can parse markdown files from `tests/TechHub.TestUtilities/TestCollections/`. These fixture files use YAML frontmatter with the same field names as the database columns:

```yaml
---
title: Video in Videos Root
date: 2025-01-15
primary_section: github-copilot
section_names:
  - github-copilot
tags:
  - Video
  - GitHub Copilot
external_url: https://example.com/videos/root-video
author: Test Author
feed_name: Test Feed
---
Excerpt text here.
```

This format is **not used in production**. Production content comes exclusively from the RSS pipeline and admin UI.

## Implementation Reference

- **Content model**: [src/TechHub.Core/Models/Core/ContentItem.cs](../src/TechHub.Core/Models/Core/ContentItem.cs)
- **DB schema**: [src/TechHub.Infrastructure/Data/Migrations/postgres/](../src/TechHub.Infrastructure/Data/Migrations/postgres/)
- **Content processing**: [content-processing.md](content-processing.md)
- **Test seeder**: [tests/TechHub.TestUtilities/TestCollectionsSeeder.cs](../tests/TechHub.TestUtilities/TestCollectionsSeeder.cs)
