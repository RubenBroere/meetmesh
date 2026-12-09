# Poll Connectors (LettuceMeet & Datumprikker)

MeetMesh uses **full-mirror sync semantics**: every time a poll sync runs, MeetMesh queries your Google Calendar busy intervals across your enabled calendars, evaluates every candidate slot using the `NodaTime` `AvailabilityEngine`, and updates your poll response to match your current availability (automatically freeing slots if a calendar event is cancelled).

---

## LettuceMeet Connector (`HttpClient` + GraphQL)

- **Supported URL formats:** `https://lettucemeet.com/l/<id>` and `https://lettucemeet.com/event/<id>`.
- **How it works:**
  1. Sends `EventQuery` to `https://api.lettucemeet.com/graphql` to retrieve `pollDates`, `pollStartTime`, `pollEndTime`, `timeZone`, `isScheduled`, and existing `pollResponses`.
  2. If `isScheduled` is `true` or all candidate slots are in the past, transitions the poll to `Archived`.
  3. Builds 30-minute candidate slots in the poll's timezone and evaluates them against your Google Calendar busy intervals, buffers, and (if enabled) working hours.
  4. Merges contiguous available slots and submits `createPollResponse` or `updatePollResponse` (reusing the persisted `ExternalResponseId` so repeated syncs update in place instead of creating duplicates).
- **Optional Session Token:** Because LettuceMeet's internal GraphQL API may require authentication for certain polls or response updates, you can optionally attach a Bearer session token per poll. It is encrypted at rest via ASP.NET Core Data Protection.
- **Error Classification:**
  - `401 / 403` or GraphQL unauthorized errors → `ActionRequired` (`AuthRequired`).
  - GraphQL schema/field changes → `Failed` (`SchemaChanged`).
  - `429` or `5xx` / timeouts → transient failure retried automatically by Hangfire with exponential backoff.

---

## Datumprikker Connector (`Microsoft.Playwright`)

- **Supported URL formats:** `https://datumprikker.nl/...` and `https://datumprikker.com/...`.
- **Browser Pool & Memory Safety:**
  - `PlaywrightBrowserPool` lazily launches a single shared headless Chromium process and creates a fresh, isolated `IBrowserContext` per sync job (preventing cookie or session leakage between multi-user hosts).
  - Concurrency is capped via `MeetMesh:MaxConcurrentBrowserJobs` (default **`2`**) to keep RAM usage predictable on small VPS or container plans.
- **3-State Availability Mapping:**
  - `Available` → **Yes / Beschikbaar**
  - `BufferConflict` → **If needed / Indien nodig (Maybe)** when the poll's **Mark buffer overlaps as "If needed"** option is enabled; otherwise **No / Niet beschikbaar**.
  - `BusyConflict` / `OutsideWorkingHours` → **No / Niet beschikbaar**
- **Closed Polls & Auto-Archiving:** Detects finalized/closed poll banners or all-past candidate dates and transitions the poll to `Archived`.
- **Anti-Bot / CAPTCHA Handling:** If Datumprikker presents a Cloudflare Turnstile, reCAPTCHA, hCaptcha, or verification challenge, MeetMesh **never attempts to bypass it**. Instead, the job stops immediately, marks the poll `ActionRequired` (`AntiBotChallenge`), dispatches your optional failure webhook, and surfaces an alert on the dashboard.
- **DOM Selector Drift:** If Datumprikker updates its frontend markup and candidate options or submit buttons cannot be located, MeetMesh marks the poll `Failed` (`SelectorMismatch`) with diagnostics and displays a one-click **Retry Sync** button.

---

## Per-Poll Behavior Options

| Option | Default | Effect |
| --- | --- | --- |
| `Respect working hours` | `true` | When `true`, slots outside your weekly working hours (in your IANA timezone) are marked unavailable. Turn `false` for evening/weekend social polls so only Google Calendar busy conflicts are checked. |
| `Mark buffer overlaps as "If needed"` *(Datumprikker only)* | `false` | Maps slots that are free of direct calendar conflicts—but overlap your before/after buffer—to Datumprikker's **"If needed" (Maybe)** option instead of Unavailable. |

---

## Dev / Mock Mode (`MeetMesh:UseMockProviders=true`)

When `MeetMesh__UseMockProviders=true`, `MockPollConnector` handles both LettuceMeet and Datumprikker URLs using realistic multi-day candidate grids evaluated through the **real** `NodaTime` `AvailabilityEngine` against your mock Google Calendar busy events.

Include any of these keywords in a pasted URL to deterministically test failure and lifecycle paths:

| URL Keyword | Simulated Outcome |
| --- | --- |
| *(normal URL)* | Evaluates 3 days of daytime + evening slots via `AvailabilityEngine` → `Synced` |
| `simulate-error` | Returns `Failed` (`SelectorMismatch` / `SchemaChanged`), triggers failure alert banner & webhook |
| `simulate-captcha` | Returns `ActionRequired` (`AntiBotChallenge`), skips Hangfire retry |
| `simulate-expired` | Returns `Archived` with past `LatestCandidateEndAt` |
