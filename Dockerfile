# Stage 1: Build React + Vite + Tailwind CSS v4 SPA
FROM node:24-alpine AS web-build
WORKDIR /src/web

COPY src/MeetMesh.Web/package.json src/MeetMesh.Web/package-lock.json* ./
RUN npm ci

COPY src/MeetMesh.Web/ ./
RUN npm run build

# Stage 2: Restore, build, and publish .NET 10 API + SyncWorker
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS dotnet-build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props MeetMesh.slnx ./
COPY src/MeetMesh.Core/MeetMesh.Core.csproj src/MeetMesh.Core/
COPY src/MeetMesh.SyncWorker/MeetMesh.SyncWorker.csproj src/MeetMesh.SyncWorker/
COPY src/MeetMesh.Api/MeetMesh.Api.csproj src/MeetMesh.Api/
RUN dotnet restore src/MeetMesh.Api/MeetMesh.Api.csproj

COPY src/MeetMesh.Core/ src/MeetMesh.Core/
COPY src/MeetMesh.SyncWorker/ src/MeetMesh.SyncWorker/
COPY src/MeetMesh.Api/ src/MeetMesh.Api/
COPY --from=web-build /src/web/dist/ src/MeetMesh.Api/wwwroot/

RUN dotnet publish src/MeetMesh.Api/MeetMesh.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Stage 3: Single-container Playwright + .NET runtime (API + Hangfire + SPA)
# Pinned to match Microsoft.Playwright 1.65.2 in Directory.Packages.props
FROM mcr.microsoft.com/playwright/dotnet:v1.65.2-noble AS runtime
WORKDIR /app

# Ensure curl is available for container healthcheck
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && chown -R pwuser:pwuser /app

COPY --from=dotnet-build --chown=pwuser:pwuser /app/publish ./

USER pwuser

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "MeetMesh.Api.dll"]
