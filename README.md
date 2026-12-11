# MeetMesh

**MeetMesh** is a multi-user scheduling and external poll auto-sync platform built with **.NET 10**, **PostgreSQL 17**, **Keycloak (OIDC)**, **Hangfire**, **NodaTime**, **Microsoft Playwright**, and **React + Tailwind CSS v4**.

Connect your Google Calendars once, paste your **LettuceMeet**, **Datumprikker**, or **Timeful** invitation links, and MeetMesh automatically mirrors your availability whenever events are added, updated, or cancelled on your calendar.

---

## Features

- **Multi-User Authentication via Keycloak (OIDC):** Each host signs in with their own Keycloak account and gets a strictly isolated workspace. The `/hangfire` job queue dashboard is restricted to users with the `meetmesh-admin` realm role.
- **Selectable Google Calendars & Push Webhooks:** Connect your real Google Calendar via OAuth 2.0 independently from Keycloak login, pick which calendars (`CalendarList`) count toward busy conflicts, and receive per-calendar Google push notification watches (`/api/webhooks/google`) with automatic 12-hour watch renewal.
- **Subscribed URL Calendars (iCal / `.ics` / `webcal://`):** Subscribe to any public or secret iCalendar feed (Outlook, Apple iCloud, Fastmail, Nextcloud, Google secret ICS) alongside or instead of Google Calendar. Recurring events (`RRULE`), all-day events, and `TRANSP:TRANSPARENT` / `STATUS:CANCELLED` flags are parsed automatically via `Ical.Net`.
- **NodaTime Availability Engine:** Evaluates candidate slots across IANA timezones (including DST transitions), buffer before/after windows, and configurable weekly working hours — with a per-poll **Respect working hours** toggle for evening/weekend social polls.
- **Automated Poll Syncing (Hangfire + PostgreSQL):**
  - **LettuceMeet:** Queries and submits availability directly via GraphQL (`HttpClient`), with optional encrypted per-poll session tokens.
  - **Datumprikker:** Automates form submission in isolated headless Chromium contexts (`Microsoft.Playwright`, capped at 2 concurrent tabs) with optional **"If needed" (Maybe)** mapping for buffer-only overlaps.
  - **Timeful (`timeful.app` / `schej.it`):** Queries and submits availability directly via REST (`HttpClient`) with native **"If needed"** mapping for buffer-only overlaps, guest rename handling, and optional encrypted per-poll session cookies.
  - **Auto-Archiving:** Polls whose candidate dates have passed or that are marked finalized/closed automatically transition to `Archived`.
- **Failure Alerts & One-Click Retry:** Surfaces DOM selector changes, GraphQL schema shifts, or anti-bot/CAPTCHA gates (`ActionRequired`) in a prominent dashboard alert banner with one-click **Retry Sync** and an optional SSRF-validated failure notification webhook (Discord, Slack, ntfy, or custom).
- **Single-Container Production Build:** Multi-stage `Dockerfile` based on `mcr.microsoft.com/playwright/dotnet:v1.65.2-noble` bundling the Vite React SPA into `MeetMesh.Api/wwwroot` alongside the API and embedded Hangfire worker.

> **Roadmap Status:** Phases **1, 2, 4, and 5** are implemented. **Phase 3** (public `/book/:slug` guest booking pages) is planned next; its PostgreSQL tables (`booking_links`, `bookings` with a `tstzrange` exclusion constraint preventing double-booking) and `NodaTime` slot-slicing engine are already in place.

---

## Tech Stack

| Layer | Technology |
| --- | --- |
| Backend API & Worker | .NET 10 (`net10.0`), ASP.NET Core Minimal APIs, Hangfire (`Hangfire.PostgreSql`) |
| Database & Time | PostgreSQL 17, EF Core 10 (`Npgsql`), `NodaTime`, `btree_gist` |
| Identity & Security | Keycloak 26 (OIDC), ASP.NET Core Data Protection (PostgreSQL key ring) |
| Calendar & Connectors | `Google.Apis.Calendar.v3`, `Ical.Net` (RFC 5545 `.ics` feeds), `HttpClient` (LettuceMeet GraphQL & Timeful REST), `Microsoft.Playwright` `1.65.2` (Datumprikker) |
| Frontend | React 19, TypeScript, Vite 6, Tailwind CSS v4 (`@tailwindcss/vite`), Lucide Icons |
| Testing | xUnit, `Microsoft.AspNetCore.Mvc.Testing`, `Testcontainers.PostgreSql` |

---

## Quick Start (Docker Compose)

Run the full stack locally (MeetMesh single-container app + PostgreSQL 17 + pre-seeded Keycloak dev realm):

```bash
docker compose up --build
```

> **Where is the frontend?** The React SPA (`src/MeetMesh.Web`) is built inside Stage 1 of `Dockerfile` and bundled into `MeetMesh.Api/wwwroot`, so the `app` container serves **both the frontend UI and the `/api` backend** together at **http://localhost:8080** — no separate frontend container is needed. Re-run with `--build` whenever you change frontend or backend code.

Once started:
1. Open **http://localhost:8080** and click **Sign in with Keycloak**.
2. Sign in with one of the pre-seeded dev accounts:
   - **`alice` / `alice`** — Admin (`meetmesh-admin` role, has access to `/hangfire`)
   - **`bob` / `bob`** — Standard host user (isolated workspace, `/hangfire` returns `403 Forbidden`)
3. Go to **Calendars** and either:
   - Connect your **Google Calendar** via OAuth 2.0 (after setting `Google__ClientId` and `Google__ClientSecret`), **or**
   - Subscribe to any **URL Calendar** (`https://...ics` or `webcal://...` feed from Outlook, iCloud, Fastmail, Nextcloud, or Google secret ICS).
4. Go to **Synced Polls** and paste a LettuceMeet, Datumprikker, or Timeful link to start auto-syncing.

> Keycloak admin console is available locally at **http://localhost:8081** (`admin` / `admin`).

---

## Local Development (Without Building the Production Image)

### Option A: VS Code Dev Container
Open the repository in VS Code and choose **Reopen in Container**. `.devcontainer/docker-compose.yml` provisions `.NET 10` SDK, Node.js 24, Playwright Chromium dependencies, PostgreSQL 17, and Keycloak automatically.

### Option B: Local SDKs + Docker Postgres & Keycloak
Start PostgreSQL and Keycloak:
```bash
docker compose up -d db keycloak
```

Run the backend API + Hangfire server (in terminal 1):
```bash
dotnet run --project src/MeetMesh.Api
```

Run the Vite frontend dev server with `/api` proxy (in terminal 2):
```bash
cd src/MeetMesh.Web
npm install
npm run dev
```

Open **http://localhost:5173**.

---

## Running Tests

Unit tests (`MeetMesh.Core.Tests`) and PostgreSQL 17 integration tests (`MeetMesh.Api.Tests`, using Testcontainers):

```bash
dotnet test MeetMesh.slnx
```

Frontend typecheck and production bundle:

```bash
cd src/MeetMesh.Web && npm run build
```

---

## Documentation

- [Architecture & Data Model](docs/architecture.md) — Solution structure, database schema, `tstzrange` exclusion constraint, `NodaTime` engine, and Hangfire queues.
- [Authentication & Google Calendar Setup](docs/authentication-and-google-setup.md) — Production Keycloak OIDC setup, Hangfire RBAC, Google Cloud OAuth 2.0 credentials, and push webhooks.
- [Poll Connectors (LettuceMeet, Datumprikker & Timeful)](docs/poll-connectors.md) — GraphQL/REST sync behavior, Playwright browser pool, 3-state "If needed" mapping, and anti-bot handling.
- [API Reference](docs/api-reference.md) — Complete HTTP endpoint reference for auth, calendars, polls, settings, webhooks, and health checks.
- [Production Deployment](docs/deployment.md) — Single-container Docker build, reverse-proxy `ForwardedHeaders`, environment variables, failure webhooks, and hosting tips (Railway, Fly.io, VPS).
