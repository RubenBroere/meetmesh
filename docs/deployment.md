# Production Deployment

MeetMesh builds into a single Linux container (`Dockerfile`) that bundles:
- The compiled **React + Vite + Tailwind CSS v4** frontend (`wwwroot/`)
- The **.NET 10** `MeetMesh.Api` HTTP server
- The embedded **Hangfire** worker server (`Hangfire.PostgreSql`)
- Pre-installed **Playwright Chromium** binaries (`mcr.microsoft.com/playwright/dotnet:v1.65.2-noble`) running as non-root user `pwuser`

---

## Building the Production Image

```bash
docker build -t meetmesh:latest .
```

The container listens on port **`8080`** (`ASPNETCORE_URLS=http://+:8080`) and includes a built-in Docker `HEALTHCHECK` polling `GET http://localhost:8080/health`.

---

## Required Environment Variables

| Variable | Required | Default | Description |
| --- | --- | --- | --- |
| `ConnectionStrings__DefaultConnection` | Yes | — | PostgreSQL 17 connection string (`Host=...;Port=5432;Database=...;Username=...;Password=...`). |
| `MeetMesh__PublicBaseUrl` | Yes | `http://localhost:8080` | Public HTTPS origin (e.g., `https://meetmesh.example.com`). Must be HTTPS for Google Calendar push webhooks. |
| `MeetMesh__AllowPrivateCalendarFeeds` | No | `false` | Keep `false` in production so SSRF validation enforces HTTPS and blocks private/loopback IPs for subscribed `.ics` calendar URLs. |
| `Keycloak__Authority` | Yes | — | Public Keycloak realm issuer URL (e.g., `https://auth.example.com/realms/meetmesh`). |
| `Keycloak__MetadataAddress` | No | *(empty)* | Optional internal OIDC discovery URL if Keycloak runs on a private container network. |
| `Keycloak__ClientId` | Yes | `meetmesh-api` | Keycloak confidential client ID. |
| `Keycloak__ClientSecret` | Yes | — | Keycloak confidential client secret. |
| `Keycloak__AdminRole` | No | `meetmesh-admin` | Keycloak realm role required to access `/hangfire`. |
| `Keycloak__RequireHttpsMetadata` | No | `true` | Keep `true` in production. |
| `Google__ClientId` | Yes (prod) | — | Google Cloud OAuth 2.0 Web Client ID. |
| `Google__ClientSecret` | Yes (prod) | — | Google Cloud OAuth 2.0 Web Client Secret. |
| `MeetMesh__MaxConcurrentBrowserJobs` | No | `2` | Caps simultaneous Playwright Chromium tabs to protect container RAM. |
| `MeetMesh__PeriodicSyncIntervalMinutes` | No | `30` | Safety-net background poll re-sync cadence (5–360 minutes). |
| `MeetMesh__AllowPrivateFailureWebhooks` | No | `false` | Keep `false` in production so SSRF protection blocks private/loopback/metadata IP ranges on user-supplied failure webhooks. |

---

## Hosting Recommendations (Railway, Fly.io, VPS)

### Reverse Proxy & TLS Termination
MeetMesh enables ASP.NET Core `ForwardedHeaders` (`X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`) out of the box. Place MeetMesh behind any TLS-terminating reverse proxy (**Traefik**, **Caddy**, **Nginx**, **Railway**, or **Fly.io**):
- Ensure your proxy forwards `X-Forwarded-Proto: https` and `X-Forwarded-Host`.
- Set `MeetMesh__PublicBaseUrl=https://<your-domain>` so Google OAuth callbacks and Google Calendar push webhooks construct the exact public HTTPS URL.

### Shared Memory & RAM for Playwright Chromium
Headless Chromium uses `/dev/shm` heavily and can crash if left at Docker's default 64 MB limit:
- On Docker / VPS: set `shm_size: "512mb"` (already configured in `docker-compose.yml`).
- Recommended minimum memory: **1 GB RAM** (with `MeetMesh__MaxConcurrentBrowserJobs=2`; lower to `1` if running on 512 MB instances).

### Database Persistence & Key Ring
- **Migrations:** Applied automatically on startup behind a PostgreSQL advisory lock (`pg_advisory_lock`).
- **Data Protection Keys:** Stored in the `data_protection_keys` table in PostgreSQL, so scaling or restarting containers will never invalidate encrypted Google OAuth refresh tokens.
- **Hangfire Storage:** Uses the `hangfire` schema in the same PostgreSQL database — no Redis instance is required.

---

## Failure Notification Webhooks

Users can optionally configure a **Failure Alert Webhook URL** in **Working Hours & Alerts**. Whenever a poll transitions to `Failed` or `ActionRequired`, MeetMesh POSTs a universal JSON payload compatible with **Discord**, **Slack**, **ntfy**, and custom endpoints:

```json
{
  "title": "MeetMesh Sync Alert (Datumprikker)",
  "content": "[MeetMesh] Datumprikker poll sync Failed: Dinner Plan (SelectorMismatch) — ...",
  "text": "[MeetMesh] Datumprikker poll sync Failed: Dinner Plan (SelectorMismatch) — ...",
  "message": "[MeetMesh] Datumprikker poll sync Failed: Dinner Plan (SelectorMismatch) — ...",
  "pollId": "...",
  "provider": "Datumprikker",
  "pollUrl": "https://datumprikker.nl/p/...",
  "status": "Failed",
  "errorCode": "SelectorMismatch",
  "errorMessage": "...",
  "occurredAt": "2026-12-09T15:00:00Z"
}
```

In production (`AllowPrivateFailureWebhooks=false`), webhook URLs must use HTTPS and are DNS-resolved and validated to block loopback (`127.0.0.0/8`, `::1`), RFC 1918 private ranges, CGNAT, and cloud metadata (`169.254.169.254`) addresses.
