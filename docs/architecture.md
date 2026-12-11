# Architecture & Data Model

## High-Level Architecture

MeetMesh runs as a single deployable ASP.NET Core process (`MeetMesh.Api`) that serves the compiled React SPA (`wwwroot/`), handles HTTP APIs and Google push webhooks, and hosts an embedded Hangfire background worker server backed by PostgreSQL.

```mermaid
flowchart LR
    KC["Keycloak (OIDC)\nRealm: meetmesh"]
    SPA["MeetMesh.Web\n(React + Vite + Tailwind v4)"]

    subgraph Process["MeetMesh.Api (.NET 10 Container)"]
        Auth["OIDC + Cookie Auth\n& Google OAuth Connect"]
        API["Minimal APIs\n(/api/*)"]
        WH["Google Push Webhook\n(/api/webhooks/google)"]
        HF["Hangfire Server + Dashboard\n(/hangfire)"]
    end

    subgraph Core["MeetMesh.Core"]
        DB[("PostgreSQL 17\nEF Core + NodaTime\n+ DataProtectionKeys\n+ Hangfire Schema")]
        Avail["NodaTime AvailabilityEngine"]
    end

    subgraph Worker["MeetMesh.SyncWorker"]
        LM["LettuceMeetConnector\n(HttpClient + GraphQL)"]
        DP["DatumprikkerConnector\n(Playwright Chromium Pool)"]
        TF["TimefulConnector\n(HttpClient + REST)"]
        Alert["FailureWebhookNotifier"]
    end

    SPA --> Auth
    Auth <--> KC
    SPA --> API
    API --> DB
    API --> HF
    WH --> HF
    HF --> Avail
    Avail --> DB
    HF --> LM
    HF --> DP
    HF --> TF
    HF --> Alert
```

---

## Solution Structure

| Project | Responsibility |
| --- | --- |
| `src/MeetMesh.Core` | EF Core `MeetMeshDbContext`, PostgreSQL migrations, `NodaTime` `AvailabilityEngine`, `ITokenProtector` (ASP.NET Core Data Protection), `OutboundUrlValidator`, `PollUrlParser`, `GoogleCalendarProvider`, `IcsCalendarParser`, `SubscribedCalendarService`, and `BusyIntervalService`. |
| `src/MeetMesh.SyncWorker` | Hangfire configuration (`Hangfire.PostgreSql`), `PollSyncJob`, `WebhookRenewalJob`, `PeriodicPollSyncJob`, `LettuceMeetConnector`, `DatumprikkerConnector`, `TimefulConnector`, `PlaywrightBrowserPool`, and SSRF-safe `FailureWebhookNotifier`. |
| `src/MeetMesh.Api` | ASP.NET Core Minimal APIs, Keycloak OIDC + Cookie auth, Google Calendar OAuth callbacks, `/api/webhooks/google`, Hangfire dashboard (`/hangfire`), `/health`, and SPA static file hosting. |
| `src/MeetMesh.Web` | React 19 + TypeScript + Vite + Tailwind CSS v4 host dashboard. |
| `tests/MeetMesh.Core.Tests` | Unit tests for `AvailabilityEngine`, DST handling, URL parsing, SSRF IP filtering, `LettuceMeetConnector`, and `TimefulConnector`. |
| `tests/MeetMesh.Api.Tests` | End-to-end integration tests running against a real `postgres:17-alpine` container via Testcontainers. |

---

## Database Schema (PostgreSQL 17 + EF Core 10)

All domain tables use snake_case naming and `NodaTime` temporal mappings (`Instant` → `timestamptz`, `Interval` → `tstzrange`).

### Core Tables
- **`users`**: Multi-user host identity keyed by `keycloak_subject` (`sub` claim) and `email`.
- **`user_connections`**: One-to-one Google OAuth connection per user storing Data-Protection-encrypted `encrypted_refresh_token` and `encrypted_access_token`.
- **`monitored_calendars`**: Per-calendar rows synced from Google's `CalendarList` (`google_calendar_id`, `summary`, `is_primary`, `is_enabled`) alongside per-calendar Google push notification watch metadata (`webhook_channel_id`, `webhook_resource_id`, `webhook_channel_token`, `webhook_expires_at`).
- **`user_settings`**: Per-user `time_zone_id` (IANA TZDB), `buffer_before_minutes`, `buffer_after_minutes`, `weekly_windows` (`jsonb`), and optional `failure_webhook_url`.
- **`synced_polls`**: Tracked LettuceMeet, Datumprikker, and Timeful polls (`provider`, `poll_url`, `external_poll_id`, `participant_name`, `external_response_id`, `encrypted_provider_token`, `respect_working_hours`, `mark_buffer_overlap_as_maybe`, `sync_status`, `last_error_code`, `last_error_message`, `latest_candidate_end_at`, `consecutive_failures`).
- **`poll_sync_attempts`**: Audit history of each sync execution (timestamps, status, slots evaluated/available/maybe, error diagnostics).
- **`booking_links` & `bookings`** *(Phase 3 foundation)*: Stores shareable link rules (`slug`, `allowed_durations`, buffers, `expires_at`, `max_uses`, `current_uses`) and booked `tstzrange` intervals.
- **`data_protection_keys`**: Persists the ASP.NET Core Data Protection key ring in PostgreSQL so encrypted OAuth and poll tokens remain readable across container restarts.
- **`subscribed_calendars`**: User-subscribed iCalendar URL feeds (`name`, `feed_url`, `is_enabled`, `etag`, `last_modified_header`, `last_synced_at`, `last_event_count`, `last_error`) parsed via `Ical.Net` and merged into busy checks alongside Google Calendar.
- **`hangfire.*`**: Separate schema automatically provisioned by `Hangfire.PostgreSql`.

### Double-Booking Prevention (`tstzrange` Exclusion Constraint)
The initial migration enables PostgreSQL's `btree_gist` extension and applies a partial GiST exclusion constraint on `bookings`:

```sql
CREATE EXTENSION IF NOT EXISTS btree_gist;

ALTER TABLE bookings
ADD CONSTRAINT ex_bookings_user_interval_no_overlap
EXCLUDE USING gist (user_id WITH =, time_slot WITH &&)
WHERE (status <> 'Cancelled');
```

This guarantees at the database level that two confirmed bookings for the same host (`user_id`) can never overlap (PostgreSQL rejects conflicts with `23P01`), while allowing overlapping bookings across different hosts or alongside cancelled bookings.

### Safe Startup Migrations
On startup, `DatabaseMigrationExtensions.ApplyMigrationsWithAdvisoryLockAsync()` acquires a PostgreSQL session advisory lock (`pg_advisory_lock(738291045)`) before running `MigrateAsync()` and releases it in a `finally` block. This prevents race conditions during rolling deploys or rapid container restarts.

---

## NodaTime Availability Engine

`MeetMesh.Core.Availability.AvailabilityEngine` performs all interval math in UTC `NodaTime.Instant` / `Interval` values and projects into the host's IANA `DateTimeZone` for working-hours evaluation:

1. Aggregates raw busy intervals via `IBusyIntervalService` across:
   - Google Calendar `FreeBusy` API (all enabled `MonitoredCalendars`),
   - Enabled `SubscribedCalendars` (RFC 5545 `.ics` / `webcal://` feeds parsed with `Ical.Net`, skipping `STATUS:CANCELLED` and `TRANSP:TRANSPARENT`), and
   - Confirmed local MeetMesh `Bookings`.
2. Expands busy intervals by `[-BufferBeforeMinutes, +BufferAfterMinutes]` and merges overlaps.
3. Classifies every candidate slot into one of four states:
   - `BusyConflict` — directly overlaps a busy calendar interval.
   - `BufferConflict` — clear of the event itself, but overlaps a before/after buffer.
   - `OutsideWorkingHours` — outside the host's configured `WeeklyWindows` in their IANA timezone (skipped when the poll's `RespectWorkingHours` is `false`).
   - `Available` — clear and eligible.
4. Also provides `ComputeBookableStartTimes(...)` (ready for Phase 3) to subtract expanded busy intervals from working hours and slice remaining open time into bookable start instants.

---

## Background Queue & Rate Limiting

- **Concurrency Guard:** `PollSyncJob.SyncPollAsync` uses `[DisableConcurrentExecution(120)]` to prevent overlapping sync runs on the same poll.
- **Retries:** `[AutomaticRetry(Attempts = 3, DelaysInSeconds = [30, 120, 300])]` retries only transient network/5xx/429 failures (via `TransientPollSyncException`). Permanent failures (`PollNotFound`, `SelectorMismatch`, `ActionRequired`, `Archived`) stop immediately and alert the user.
- **Per-Provider Throttling:** `ProviderRateLimiterRegistry` applies a `TokenBucketRateLimiter` per provider (`Datumprikker`: 2 tokens/5s, `LettuceMeet`: 5 tokens/5s, `Timeful`: 5 tokens/5s).
- **Recurring Maintenance Jobs:**
  - `meetmesh-webhook-renewal` (every 12 hours): renews Google Calendar watch channels expiring within 24 hours.
  - `meetmesh-periodic-poll-sync` (default every 30 minutes, configurable via `MeetMesh:PeriodicSyncIntervalMinutes`): auto-archives past polls and acts as a safety-net sync for active polls.
