# Docker Guide

## Current Compose services

| Service/profile | Purpose |
|---|---|
| `frontend` | React SPA served by Nginx; proxies same-origin `/api` to ASP.NET |
| `backend` | ASP.NET Core API on port 3001; runs email and attachment-cleanup hosted services |
| `db` | PostgreSQL 16 |
| `azurite` | Local/controlled-test blob storage; not the selected production provider |
| `schema-migrate` profile | One-shot ASP.NET SQL migration job with a separate DDL connection |
| `attachment-migration` profile | Temporary Node-based tool for legacy local-disk uploads; not an API service |

The production attachment provider and hosting environment remain undecided. Treat the checked-in Compose topology as local or controlled-test configuration until those decisions and production security/operations checks are complete.

## Configure and start

Copy `.env.example` to `.env` and set database, Entra, frontend, and storage values. Never commit real credentials. Production database connections must verify TLS certificates; the local PostgreSQL container is non-TLS and therefore needs an explicitly nonproduction environment setting.

Apply migrations as a separate step before starting the API:

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
docker compose ps
docker compose logs -f backend
```

The migration job uses `DATABASE_MIGRATION_URL`; the API uses `DATABASE_URL`. Provision separate credentials so only the migration job can change schema. API and worker startup do not migrate the database. The frontend is published on port 3000 and the API on port 3001 by default; both bind to loopback unless deliberately changed.

Health check: `GET /api/health`. It reports liveness, not full database, SMTP, HIS, or storage readiness. OpenAPI is development-only.

## Local identity stub

Use the opt-in `docker-compose.stub.yml` overlay and `.env.docker-stub` only for isolated local testing. The overlay uses a throwaway test issuer and isolated data. It must never be deployed or connected to production data. Confirm the current ASP.NET OIDC discovery/JWKS flow through the migration plan's test-provider acceptance gate.

## Legacy attachment migration

The opt-in `attachment-migration` profile builds the Node utility solely to copy historical local-disk uploads. It mounts the old `uploads` volume read-only and writes to the configured Azurite container. Inventory the source rows, verify copied bytes/references, and retain source files until recovery is no longer needed. Once all legacy rows are migrated and verified, remove this profile and the Node image dependency.

## Data and production cautions

`pgdata` and `azurite_data` are persistent volumes. Removing volumes destroys their data:

```powershell
docker compose down       # keeps volumes
docker compose down -v    # destructive: removes database, Azurite, and legacy upload volumes
```

Do not expose PostgreSQL or Azurite ports publicly. Use a TLS reverse proxy and restrict trusted forwarded headers to known proxy ranges. Before production use, choose a supported attachment provider, define database/blob backup and restore, configure secret delivery and monitoring, and rehearse exclusive cutover/rollback. Never run Node and ASP.NET against the same live production database or route production traffic to both.
