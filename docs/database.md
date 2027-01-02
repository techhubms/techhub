# Database Configuration

Tech Hub uses PostgreSQL as its exclusive content storage backend, configured via `appsettings.json`.

**Related Documentation**:

- [Content Processing](content-processing.md) - How content syncs to the database
- [Filtering](filtering.md) - Tag filtering that leverages database indexes
- [Running & Testing](running-and-testing.md) - How to run during development
- [Query Logging](query-logging.md) - Debug and performance monitoring with query logging

## Provider

> **Default provider**: Tech Hub.Api defaults to **PostgreSQL** with connection string `Host=localhost;Port=5432;Database=techhub;Username=techhub;Password=localdev`.

### PostgreSQL

Uses PostgreSQL with tsvector full-text search and GIN indexes.

**Configuration**:

```json
{
  "Database": {
    "Provider": "PostgreSQL",
    "ConnectionString": "Host=localhost;Port=5432;Database=techhub;Username=techhub;Password=localdev"
  }
}
```

**Pros**: Production-ready, best performance at scale, full-text search with tsvector, semantic search ready  
**Cons**: Requires Docker (`docker compose up -d postgres`) or cloud PostgreSQL instance

**Usage**:

- See [running-and-testing.md](running-and-testing.md) for instructions on running with Docker.

### Local query performance

The local PostgreSQL container uses 512 MB of shared buffers so restored content, full-text vectors and tag data can stay warm between queries. The default 128 MB can evict search pages during tag aggregation, causing repeated disk reads even after a warmup. Local database performance tests retain their existing latency thresholds; increasing the cache does not bypass queries or enable application caching.

The container also uses 32 MB of working memory for aggregation and an SSD-oriented random-page cost of 1.1. These settings apply only to local Docker PostgreSQL, not Azure PostgreSQL. After changing container settings, recreate only the database service with `docker compose up -d --no-deps postgres`; its existing bind-mounted data is retained. Application startup remains responsible for pending migrations.

## Production Transport and Administrative Access

The API uses managed-identity tokens and `VerifyFull` TLS against the PostgreSQL server's canonical hostname. Certificate-chain and hostname validation remain enabled over the private endpoint; a DNS change must not silently redirect database credentials to an untrusted server.

Production has password authentication disabled. `Restore-Database.ps1 -Target disk` signs in as `techhub-db-admins` with your Azure CLI token; `-ProductionEntraUser <database-role>` or `TECHHUB_PROD_DB_ENTRA_USER` selects another role. The role must already map to the signed-in Azure CLI user or one of their Entra groups and have database dump permissions. This requires PostgreSQL client tools 17 or newer, uses the system certificate store and never falls back to password authentication on failure. The production firewall and temporary caller-IP rules are unchanged.

Conflicting `TECHHUB_PROD_DB_ENTRA_USER` and `TECHHUB_PROD_DB_CONNECTION_STRING` defaults fail before contacting production, rather than silently selecting password authentication. An explicit `ProductionConnectionString` overrides both environment defaults.

For password-based dumps, the caller's `PGSSLROOTCERT` is preserved when the connection string omits `Root Certificate`. Explicit certificate settings override it only for the dump; the original value is restored even if dumping fails.

### Emergency Password Access

An Azure Owner can enable password authentication again without a database login. Enable it first: a password reset while it is disabled reports no error and changes nothing.

```bash
az postgres flexible-server update -g rg-techhub-prod -n psql-techhub-prod --password-auth Enabled
az postgres flexible-server update -g rg-techhub-prod -n psql-techhub-prod --admin-password '<new password>'
```

The server administrator login is `techhubadmin`. The next infrastructure deployment disables password authentication again.

## Database Roles

| Role | Used by | Rights |
|------|---------|--------|
| `id-techhub-prod` | The API, with managed-identity tokens | Not an administrator. Owns the application schema, so startup migrations can create and change objects |
| `techhub-db-admins` (Entra group) | Operators, with their own Entra tokens | Server administrator: dumps, role management |
| `techhubadmin` (password) | Emergencies only; cannot sign in while password authentication is disabled | Server administrator |

[Set-DatabaseLeastPrivilege.ps1](../scripts/Set-DatabaseLeastPrivilege.ps1) puts the API role in that state and checks it. Run it as a member of `techhub-db-admins`:

```powershell
./scripts/Set-DatabaseLeastPrivilege.ps1 -EntraUser techhub-db-admins                   # report only
./scripts/Set-DatabaseLeastPrivilege.ps1 -EntraUser techhub-db-admins -Mode apply
./scripts/Set-DatabaseLeastPrivilege.ps1 -EntraUser techhub-db-admins -Mode rollback    # give admin rights back
```

A newly deployed server has no role for the API yet, so the API cannot sign in until `apply` has run once. Objects restored or created by the password administrator belong to that administrator; run `apply` again to hand them to the API.

The Bicep templates declare only the operations group as Entra administrator. Never delete an application's Entra administrator entry in Azure while it is listed, because Azure implements that as `DROP ROLE`. `apply` removes the API from the list by clearing its administrator flag.

## Database Schema

### Main Tables

| Table | Purpose |
|-------|--------|
| `content_items` | All content with denormalized section flags and bitmask. Also holds the generated `search_vector` column used for full-text search and the optional `ai_metadata` JSON (roundup metadata, `schema_version` 3: key facts, significance, section roles, product-feature mentions, ...) |
| `content_tags_expanded` | Word-level tag matching (denormalized for fast filtering) |
| `rss_feed_configs` | RSS feed configuration (URL, name, collection, enabled flag, positive polling interval in minutes and last check result) |
| `processed_urls` | Tracks processed/skipped/failed URLs for the content pipeline |
| `content_processing_jobs` | Audit log of background job runs (content processing, content fixer, roundup generation, timeline backfill) |
| `content_timeline_events` | Dated lifecycle events (preview, GA, deprecation, ...) that articles state, one row per event with a cascading foreign key to the source article and a link to the catalog product (see [content-processing.md](content-processing.md#timeline-events)) |
| `content_timeline_extractions` | Which articles have been scanned for timeline events, with the prompt version, so the backfill job is resumable |
| `products` | Curated product catalog: canonical product names, with an optional parent product (see [product-catalog.md](product-catalog.md)) |
| `product_aliases` | Other names for a product; a name the AI returns that matches an alias is linked to the product |
| `ignored_product_names` | Names the AI returns that are not products, kept out of the review queue |
| `product_features` | Curated features of a product, with `product_feature_aliases` for other names. Timeline events link to one through `feature_id`, see [content-processing.md](product-catalog.md#features). A feature also has a `slug`, a `description` and a `release_date` |
| `product_feature_content` | Manually curated feature-to-content links (many-to-many) with a thumbnail flag and sort order. AI-detected article links come from `ai_metadata` and timeline events; the timeline lists the items of an event as its sources |
| `content_item_products` | The product names an article lists, linked to the catalog (`product_id` is empty for names that are not in the catalog), with a cascading foreign key to the article. A name that came with a feature (a detected feature mention or a dated event) is stored with that feature in `feature_name` and resolves like an event, so a feature of a child product links the article to the child |
| `content_reviews` | Review queue for content fixer changes (tags, markdown, author) awaiting approval |
| `custom_page_data` | JSON data for custom pages (editable from admin UI) |
| `background_job_settings` | Per-job enabled flag that gates scheduled runs (see [content-processing.md](content-processing.md#scheduling)) |
| `feature_toggles` | Per-feature mode (`disabled`, `admins`, `everyone`) that decides who can use a feature (see [feature-toggles.md](feature-toggles.md)) |
| `vscode_update_items` | Membership set of content items shown on the VS Code Updates page |
| `newsletter_subscribers` | Newsletter subscribers with confirmation state and section preferences |
| `newsletter_send_log` | One row per newsletter send, used to prevent duplicate sends |
| `sync_metadata` | Key/value store written only by the test-only `ContentSyncService` (not used by the running application) |
| `_migrations` | Names of executed migration scripts (see [Migrations](#migrations)) |

See [content-schema.md](content-schema.md) for the content and GitHub Copilot feature columns.

### Design Decisions

1. **Denormalized section flags**: Each content item has `is_ai`, `is_azure`, `is_github_copilot`, etc. boolean columns for fast filtering without JOINs
2. **Section bitmask**: Single integer column for multi-section filtering with bitwise operations
3. **Expanded tags table**: Multi-word tags split into separate rows for word-level matching
4. **Generated tsvector column**: `content_items.search_vector` is a `GENERATED ALWAYS ... STORED` column indexed by the GIN index `idx_content_search`. The database keeps it current on every write, so there are no triggers or separate search tables. It covers title, excerpt, content, feed name, collection name and primary section name. Tags are not part of it and filter through `content_tags_expanded` instead
5. **Prefix matching**: Search queries append `:*` to each term, so partial words match (e.g., "cop" matches "copilot"). See [filtering.md](filtering.md#search-implementation)

### Query Patterns

**Section filtering with bitmask** (very fast):

```sql
WHERE sections_bitmask & 17 > 0  -- AI (1) + GitHub Copilot (16)
```

**Tag filtering with pre-filter** (reduces FTS search scope):

```sql
WHERE (collection_name, slug) IN (
    SELECT collection_name, slug FROM content_tags_expanded
    WHERE tag_word IN ('copilot', 'ai')
)
```

### Schema Location

See [src/TechHub.Infrastructure/Data/Migrations/postgres/](../src/TechHub.Infrastructure/Data/Migrations/postgres/) for complete schema.

## Migrations

The schema is managed by numbered SQL scripts (`001_`, `002_`, ...) that are embedded in the Infrastructure assembly.

- **Runner**: `MigrationRunner` executes the scripts in ordinal filename order, independent of the current culture, and records each executed filename in the `_migrations` table, so every script runs once. Legacy rows containing full embedded resource names are also recognized and left unchanged; only new executions use filenames.
- **When**: The API runs pending migrations on startup through `StartupBackgroundService`. Migrations are never applied by hand.
- **Catalog seeds**: `050_product_catalog.sql` builds the catalog schema and starting data. Later reviewed backfills can add numbered, insert-only seed migrations, such as `056_backfill_catalog_seed.sql`. Existing catalog entries are preserved. Validate seeds in isolated test databases before restoring production data and letting the application apply pending migrations on startup.
- **Catalog corrections**: `057_catalog_classification_corrections.sql` inserts reviewed products and aliases, removes their obsolete ignored-name entries and retires three mistakenly seeded features. It preserves existing product parents and feature metadata, copies legacy feature aliases to the promoted products, and fails explicitly if retiring a feature would discard a description, release date, curated content or catalog-authored event. It does not change extracted article text.
- **Catalog matching performance**: `062_catalog_matching_evaluation.sql` stores normalized names in generated `match_key` columns on products, features and their aliases, with indexes for normalized and global feature-name lookups. PostgreSQL updates these keys when names change. Matching reuses normalized candidates and evaluates input normalization once instead of repeating regular expressions for every comparison. The matching tiers, ambiguity rules and catalog names stay unchanged. If normalization rules change, the stored keys must be regenerated in the same migration.
- **November catalog review**: `063_reviewed_catalog_entries.sql` and `064_catalog_review_follow_up.sql` seed reviewed products, features and aliases. They refresh article and extracted timeline links without changing source text or manually curated timeline links. [Issue #637](https://github.com/techhubms/techhub/issues/637) tracks the remaining decisions.
- **Locking**: A process-wide lock prevents concurrent runs.
- **Fail-fast**: A failing script is logged and the exception stops the application, so a half-migrated database never serves traffic. The API `/health` endpoint reports unhealthy until startup completes (see [health-checks.md](health-checks.md)).

## Database Statistics

The admin UI includes a **Statistics** page (`/admin/statistics`) powered by `DatabaseStatisticsService`. It queries PostgreSQL system views to surface:

- **Content counts** — total items, broken down by collection and by section
- **Tag statistics** — unique tag count and total tag words
- **Table sizes** — disk usage for each table (`pg_total_relation_size`)
- **Processing stats** — recent content processing job history
- **Slow queries** — the 10 statements with the highest mean execution time among those run more than once (from `pg_stat_statements`)
- **Latest items** — most recently synced content items

All timestamps are reported in `Europe/Brussels` timezone.
