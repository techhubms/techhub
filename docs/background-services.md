# Background Services

The API runs several hosted services for startup work, content ingestion, roundup generation, content cleanup, timeline backfill and newsletter delivery. The Web app runs three small services that keep its in-memory caches fresh. This document covers what each service does, when it runs, and how scheduled runs are enabled, disabled and triggered manually.

## Overview

| Service | Project | Schedule | Gated by | Records a job row |
|---------|---------|----------|----------|-------------------|
| `StartupBackgroundService` | API | Once at startup | - | No |
| `ContentProcessingBackgroundService` | API | Checks due feeds at startup (when enabled), then every `IntervalMinutes` (default 1) | `ContentProcessor:Enabled` and DB setting `ContentProcessor` | `content-processing` |
| `RoundupGeneratorBackgroundService` | API | Mondays at `RunHourUtc` (default 08:00 UTC) | `RoundupGenerator:Enabled` and DB setting `RoundupGenerator` | `roundup-generation` |
| `ContentFixerBackgroundService` | API | Manual trigger only | - | `content-cleanup` |
| `TimelineBackfillBackgroundService` | API | Manual trigger only | - | `timeline-backfill` |
| `NewsletterBackgroundService` | API | Every `CheckIntervalMinutes` (default 30) | `Newsletter:ScheduledSendEnabled` and DB setting `Newsletter` | No, uses `newsletter_send_log` |
| `SectionCacheRefreshService` | Web | At startup, then every 5 minutes | - | No |
| `HeroBannerCacheRefreshService` | Web | Every 5 minutes | - | No |
| `FeatureToggleCacheRefreshService` | Web | At startup, then every 30 seconds | - | No |

Ad-hoc URL processing from the admin UI (`/api/admin/urls/process`) runs inside the request and records an `ad-hoc-processing` job. Sources are in `src/TechHub.Api/Services/` and `src/TechHub.Web/Services/`.

## Startup Sequence

`StartupBackgroundService` runs after Kestrel starts, so health endpoints respond while it works:

1. Run database migrations (see [database.md](database.md)).
2. Mark any job still in `running` state as `aborted`. These are leftovers from a crash or restart of the previous instance.
3. Mark startup complete on `StartupStateService` and log table row counts.

The other API background services wait for `StartupStateService` before doing anything, and the startup health check reports unhealthy until it completes (see [health-checks.md](health-checks.md)). If a step fails, the service logs a critical error and stops the application. A failed migration never leaves the app running against an outdated schema. A cancellation caused by shutdown is not treated as a failure.

## Content Processing

Fetches due enabled RSS feeds, categorizes new items with AI and writes them to `content_items`. It checks right after startup when scheduled runs are enabled, then every `IntervalMinutes` (default 1) using a periodic timer. Each feed has its own polling interval (default 60 minutes), measured from its persisted last check, including failed downloads. Idle checks create no job. Manual triggers check all enabled feeds immediately. After each run it keeps the newest `PurgeJobKeepCount` (500) scheduled, completed content-processing jobs; other job types and statuses are retained. It also purges failed URL records older than `FailedUrlRetentionDays` (7) so they are retried. It clears the content cache only when the run added items, because clearing it after a run that found nothing new would force every page to rebuild its cached data from the database. The pipeline itself is described in [content-processing.md](content-processing.md).

## Roundup Generator

Generates the weekly roundup for every section for the previous Monday to Sunday week in Europe/Brussels and writes it to `content_items`. The service sleeps until the next Monday at `RunHourUtc` (UTC), and skips weeks whose roundup already exists. An admin can also regenerate one roundup: the API deletes the existing item and queues a run for that item's week, bypassing the "already exists" check. See [content-processing.md](content-processing.md) for the pipeline.

## Content Fixer

Applies bulk cleanup (tags, authors, markdown) to existing content. It has no schedule and no enable gate, and runs only when an admin triggers it. A triggered run records a job and proposes its changes as content reviews, which an admin approves or rejects before they are applied. The content cache is cleared when a run found something to fix. See [content-processing.md](content-processing.md) and [admin.md](admin.md#content-reviews). Content cleanup has no row in `background_job_settings`; startup migrations remove the unused setting from existing databases without affecting manual runs or job history.

## Timeline Backfill

Scans stored articles for timeline events. It has no schedule and no enable gate, and runs only when an admin triggers it. See [content-processing.md](content-processing.md#timeline-backfill).

## Newsletter

Every `CheckIntervalMinutes` the service checks whether the weekly digest is due and whether the local hour matches `DailyDigestHourLocal`. Deduplication and timing rules are in [newsletter.md](newsletter.md).

## Enabling and Disabling Scheduled Runs

Scheduled runs of the content processor, roundup generator and newsletter need two switches to be on:

1. **Configuration flag** (environment level). `ContentProcessor:Enabled`, `RoundupGenerator:Enabled` and `Newsletter:ScheduledSendEnabled` default to `false` and are set to `true` in production app settings. When a flag is off the database is not consulted.
2. **Database setting** (runtime level). The `background_job_settings` table has one row per scheduled job (`ContentProcessor`, `RoundupGenerator`, `Newsletter`) with an `enabled` column. Migrations seed every row as disabled, and a missing row counts as disabled. Admins toggle the rows at `/admin/settings`, and the services read the value on every scheduled run, so no restart is needed.

Disabled services stay alive and still react to manual triggers.

| Run type | Config flag | DB setting |
|----------|-------------|------------|
| Scheduled | Must be on | Must be on |
| Manual (admin trigger) | Ignored | Ignored |

## Manual Triggers, Cancel and Job Types

Admins start runs from the dashboard or the `/api/admin/*` endpoints (see [admin.md](admin.md#background-jobs)). Triggers return immediately with `202 Accepted` and the work happens on the service's own loop.

- Each service runs one job at a time. The newsletter service queues every manual trigger in arrival order, preserving each request's run kind, recipient and sections, including triggers received during an active send. Other services queue at most one follow-up run.
- Cancel stops the currently running content processing, roundup generation, content fixer or timeline backfill run. The job is recorded as `aborted`. The newsletter service has no cancel.
- Jobs are stored in `content_processing_jobs` with a type (`content-processing`, `roundup-generation`, `content-cleanup`, `ad-hoc-processing`, `timeline-backfill`), a trigger (`scheduled` or `manual`), a status (`running`, `completed`, `failed`, `aborted`), counters and a log shown on the dashboard.
- Newsletter manual triggers also exist (weekly or daily run, and test sends) and are recorded in the send log instead.

## Error Handling

Each service's loop catches everything except cancellation, logs it and carries on with the next tick, so one bad run never stops the host. Failures inside a run are recorded on the job row. Per-item failures (a single article or subscriber) are logged and skipped. See [src/AGENTS.md](../src/AGENTS.md#error-handling-philosophy) for the coding rules.

## Web Cache Refresh Services

The Web app caches data from the API in memory and refreshes it periodically, so navigation, the hero banner and feature toggles pick up API changes without a restart:

- `SectionCacheRefreshService` loads the sections at startup and refreshes them every 5 minutes. The Web `/health` check stays unhealthy until the first load succeeds (see [health-checks.md](health-checks.md)).
- `HeroBannerCacheRefreshService` refreshes the hero banner data every 5 minutes. The first load happens in `Program.cs` at startup, and a failed load is retried on the next tick.
- `FeatureToggleCacheRefreshService` loads the feature toggles at startup and refreshes them every 30 seconds (see [feature-toggles.md](feature-toggles.md)).

All three log a warning and keep the previous data when the API is unreachable. Admins can force an immediate refresh of the section and hero banner caches from `/admin/settings`.

## Related Documentation

- [content-processing.md](content-processing.md) - Ingestion, roundup and fixer pipelines
- [newsletter.md](newsletter.md) - Newsletter schedule and delivery
- [admin.md](admin.md) - Trigger, cancel and settings endpoints and pages
- [health-checks.md](health-checks.md) - Startup and readiness checks
- [caching.md](caching.md) - Browser caching
