# API Reference

All authenticated `/api/*` endpoints use the HttpOnly session cookie issued after Keycloak OIDC sign-in (`meetmesh.session`) and strictly scope every database query to the authenticated user's `UserId`.

---

## Authentication

| Method | Path | Auth | Description |
| --- | --- | --- | --- |
| `GET` | `/api/auth/login?returnUrl=/` | Public | Starts the Keycloak OIDC Authorization Code + PKCE login flow. |
| `POST` | `/api/auth/logout` | Authenticated | Clears the MeetMesh cookie and signs out of Keycloak OIDC. |
| `GET` | `/api/auth/me` | Public | Returns `{ authenticated, user?: { id, email, displayName, isAdmin } }`. |

---

## Calendars (Google OAuth & Subscribed URL Feeds)

| Method | Path | Auth | Description |
| --- | --- | --- | --- |
| `GET` | `/api/calendars` | Authenticated | Returns Google connection status, `MonitoredCalendars` with webhook watch expiry, and `Subscriptions` (URL calendars). |
| `GET` | `/api/calendars/connect` | Authenticated | Redirects to Google OAuth 2.0 (`calendar.readonly`, `calendar.events`, `access_type=offline`, `prompt=consent`). |
| `GET` | `/api/calendars/callback` | Authenticated | Handles Google OAuth callback, validates CSRF state, persists encrypted tokens, fetches `CalendarList`, and registers watches. |
| `POST` | `/api/calendars/refresh` | Authenticated | Refreshes the user's `MonitoredCalendars` from Google `CalendarList`. |
| `PUT` | `/api/calendars/selection` | Authenticated | Updates enabled Google calendars (`{ "enabledCalendarIds": ["primary", ...] }`), updates push watches, and queues active polls for re-sync. |
| `POST` | `/api/calendars/watch/renew` | Authenticated | Renews Google Calendar push watches for the current user. |
| `DELETE` | `/api/calendars/disconnect` | Authenticated | Stops active watch channels and deletes the user's Google connection. |
| `GET` | `/api/calendars/subscriptions` | Authenticated | Lists the current user's subscribed iCalendar (`.ics`) URL feeds. |
| `POST` | `/api/calendars/subscriptions` | Authenticated | Validates & fetches a new `.ics` / `webcal://` URL (`{ "name", "feedUrl" }`), saves it, and queues active polls for re-sync. |
| `PATCH` | `/api/calendars/subscriptions/{id}` | Authenticated | Updates subscription `name` or toggles `isEnabled` (re-syncing active polls on toggle). |
| `POST` | `/api/calendars/subscriptions/{id}/sync` | Authenticated | Immediately re-fetches and validates the `.ics` feed and queues active polls for re-sync. |
| `DELETE` | `/api/calendars/subscriptions/{id}` | Authenticated | Deletes the subscribed calendar and queues active polls for re-sync. |

---

## Synced Polls

| Method | Path | Auth | Description |
| --- | --- | --- | --- |
| `GET` | `/api/polls?includeArchived=false` | Authenticated | Lists the current user's tracked polls (with `latestAttempt` summary). |
| `POST` | `/api/polls` | Authenticated | Validates and creates a new tracked poll (LettuceMeet, Datumprikker, or Timeful), then enqueues an immediate Hangfire sync job. |
| `PATCH` | `/api/polls/{id}` | Authenticated | Updates participant info, `respectWorkingHours`, `markBufferOverlapAsMaybe`, `isEnabled`, or optional `providerToken`. |
| `POST` | `/api/polls/{id}/sync` | Authenticated | One-click **Sync Now / Retry Sync** — resets error state and enqueues an immediate Hangfire job (`202 Accepted`). |
| `GET` | `/api/polls/{id}/attempts` | Authenticated | Returns the 20 most recent `PollSyncAttempt` audit rows for the poll. |
| `DELETE` | `/api/polls/{id}` | Authenticated | Deletes the tracked poll and its sync history. |

### Example `POST /api/polls` Request
```json
{
  "pollUrl": "https://datumprikker.nl/p/xyz789",
  "participantName": "Alice Admin",
  "participantEmail": "alice@meetmesh.local",
  "respectWorkingHours": true,
  "markBufferOverlapAsMaybe": true,
  "providerToken": null
}
```

---

## Settings & Failure Webhooks

| Method | Path | Auth | Description |
| --- | --- | --- | --- |
| `GET` | `/api/settings` | Authenticated | Returns IANA `timeZoneId`, buffers, `weeklyWindows`, and `failureWebhookUrl`. |
| `PUT` | `/api/settings` | Authenticated | Validates timezone, time ranges, and webhook URL (SSRF check), saves settings, and re-queues active polls. |
| `POST` | `/api/settings/webhook/test` | Authenticated | Sends a test failure alert JSON payload to the provided or saved `failureWebhookUrl`. |

---

## Webhooks & Operations

| Method | Path | Auth | Description |
| --- | --- | --- | --- |
| `POST` | `/api/webhooks/google` | Channel Token | Google Calendar push notification receiver (`X-Goog-Channel-ID`, `X-Goog-Channel-Token`, `X-Goog-Resource-State`). |
| `GET` | `/health` | Public | Liveness and PostgreSQL connectivity health check (`200 Healthy`). |
| `GET` | `/hangfire` | `meetmesh-admin` | Hangfire job queue dashboard (`401` anonymous, `403` non-admin). |
