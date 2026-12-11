# Authentication (Keycloak) & Google Calendar Setup

MeetMesh cleanly decouples **application login** (handled by **Keycloak** via OpenID Connect) from **Google Calendar access** (connected per user inside MeetMesh via Google OAuth 2.0).

---

## 1. Keycloak OIDC Authentication

### Local Development (Pre-Seeded)
Both `.devcontainer/docker-compose.yml` and the root `docker-compose.yml` boot Keycloak 26 with `keycloak/meetmesh-realm.json` automatically imported:

- **Realm:** `meetmesh`
- **Client ID:** `meetmesh-api` (confidential client, secret: `meetmesh-dev-secret`)
- **Admin Role:** `meetmesh-admin` (grants access to `/hangfire`)
- **Dev Users:**
  - `alice` / `alice` (`alice@meetmesh.local`, roles: `meetmesh-admin`, `meetmesh-user`)
  - `bob` / `bob` (`bob@meetmesh.local`, role: `meetmesh-user`)

### Production Keycloak Configuration
To connect MeetMesh to your own Keycloak server:

1. Create or choose a realm (e.g., `meetmesh`).
2. Create a **confidential** OpenID Connect client (e.g., `meetmesh-api`):
   - **Client authentication:** On
   - **Standard flow:** On (PKCE S256 is used automatically by ASP.NET Core)
   - **Valid redirect URIs:** `https://<your-domain>/signin-oidc`
   - **Valid post logout redirect URIs:** `https://<your-domain>/*`
   - **Web origins:** `https://<your-domain>`
3. Create a realm role named `meetmesh-admin` (or customize `Keycloak__AdminRole`) and assign it to users who should access `/hangfire`.
4. Ensure realm roles are included in tokens (either via a Realm Role protocol mapper emitting the `roles` claim, or Keycloak's default `realm_access.roles` claim — MeetMesh reads both).
5. Set environment variables on MeetMesh:

```env
Keycloak__Authority=https://auth.example.com/realms/meetmesh
Keycloak__ClientId=meetmesh-api
Keycloak__ClientSecret=<your-client-secret>
Keycloak__AdminRole=meetmesh-admin
Keycloak__RequireHttpsMetadata=true
```

> **Docker / Internal Network Note:** If MeetMesh reaches Keycloak over an internal Docker URL while users log in via a public URL, set `Keycloak__MetadataAddress` to the internal `.well-known/openid-configuration` URL and enable `KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true` on Keycloak 26+.

---

## 2. Google Calendar OAuth 2.0 Setup

Each authenticated host connects their own Google account inside the MeetMesh dashboard (**Google Calendars → Connect Google Calendar**).

### Creating Google Cloud Credentials
1. Open the [Google Cloud Console](https://console.cloud.google.com/) and create or select a project.
2. Enable the **Google Calendar API**.
3. Configure the **OAuth consent screen** (External or Internal) and add scopes:
   - `openid`
   - `email`
   - `https://www.googleapis.com/auth/calendar.readonly`
   - `https://www.googleapis.com/auth/calendar.events`
4. Under **Credentials → Create Credentials → OAuth client ID** (Web application), add the Authorized Redirect URI:
   - Local: `http://localhost:5000/api/calendars/callback` (or `http://localhost:8080/api/calendars/callback`)
   - Production: `https://<your-domain>/api/calendars/callback`
5. Set the environment variables on MeetMesh:

```env
MeetMesh__PublicBaseUrl=https://meetmesh.example.com
Google__ClientId=<your-google-client-id>
Google__ClientSecret=<your-google-client-secret>
```

### Push Notification Webhooks (`/api/webhooks/google`)
- When `MeetMesh__PublicBaseUrl` uses **HTTPS**, MeetMesh automatically registers a Google Calendar push watch (`Events.Watch`) for every enabled calendar in `MonitoredCalendars`.
- Each watch channel receives a unique `WebhookChannelId` and random 24-byte `WebhookChannelToken`.
- Incoming requests to `POST /api/webhooks/google` are verified using constant-time comparison (`CryptographicOperations.FixedTimeEquals`) against the stored channel token.
- Initial `X-Goog-Resource-State: sync` pings return `200 OK`; subsequent `exists` notifications enqueue Hangfire sync jobs for all active, non-archived polls belonging to that calendar's owner.
- Google Calendar watch channels expire after ~7 days. The recurring `WebhookRenewalJob` automatically renews watches expiring within 24 hours, and users can manually trigger renewal from the dashboard (**Renew Watches**).
- If running locally over `http://`, watch registration is skipped gracefully and periodic polling + manual **Sync Now** remain available.

### Encrypted Token Storage
Google OAuth refresh tokens, access tokens, and optional LettuceMeet session tokens are encrypted using ASP.NET Core Data Protection (`MeetMesh.Tokens.v1`) with keys persisted in PostgreSQL (`data_protection_keys`).

---

## 3. Subscribed URL Calendars (iCal / `.ics` / `webcal://`)

Users can subscribe to any external iCalendar feed URL in **Calendars → Subscribed URL Calendars** — either alongside Google Calendar or completely standalone (no Google OAuth required):

- **Supported schemes:** `https://...` and `webcal://...` / `webcals://...` (automatically normalized to `https://`).
- **Supported sources:** Microsoft Outlook / Office 365 ICS links, Apple iCloud public calendars, Fastmail, Nextcloud, Radicale, and Google Calendar secret `.ics` addresses.
- **Parsing behavior (`Ical.Net`):**
  - Expands recurring `VEVENT` rules (`RRULE`) within the poll's date window.
  - Ignores `STATUS:CANCELLED` and `TRANSP:TRANSPARENT` ("Free") events.
  - Interprets floating and all-day (`VALUE=DATE`) events in the user's configured IANA timezone.
- **Security & limits:** Feeds are validated through `OutboundUrlValidator` (blocking loopback, private RFC 1918, CGNAT, and cloud metadata IPs in production unless `MeetMesh__AllowPrivateCalendarFeeds=true`), capped at **5 MB**, and fetched with a 15-second timeout.
