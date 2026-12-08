# Docker Guide

## Compose services

| Service/profile | Purpose |
|---|---|
| `frontend` | React SPA served by Nginx; forwards same-origin `/api` requests to ASP.NET |
| `backend` | ASP.NET Core API on container port 3001; includes email and attachment-cleanup hosted services |
| `db` | PostgreSQL 16 for local/controlled testing |
| `azurite` | Local/controlled-test blob storage |
| `schema-migrate` profile | One-shot ASP.NET SQL migration job using `DATABASE_MIGRATION_URL` |
| `attachment-migration` profile | One-off .NET utility for historical local-disk attachment migration |

No Node.js backend image or runtime remains. Node is used to build and serve the SPA during development. The Compose stack is not a production deployment specification: production attachment storage, secret delivery, hosting, network controls, backup/restore, and monitoring must be selected and verified separately.

## Configure and start

Copy `.env.example` to `.env` and configure the Entra SPA/API values. The container stack uses the bundled PostgreSQL service with local-only credentials by default; it does not reuse the host `DATABASE_URL`. To use another database, set `DATABASE_URL_DOCKER` to a hostname reachable from inside Docker (for example, `host.docker.internal` for a Windows host database). The bundled database is non-TLS, so keep `BACKEND_ENVIRONMENT=Development`; Production connections must verify TLS.

Apply migrations before starting the API:

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
docker compose ps
docker compose logs -f backend
```

Containers use `DATABASE_URL_DOCKER` and `DATABASE_MIGRATION_URL_DOCKER`. For local Compose, the migration URL defaults to the bundled database connection; for shared deployments, set a separate DDL credential so only the migration job has schema-change rights. API and worker startup do not migrate. Frontend, API, and Azurite bind to loopback ports 3000, 3001, and 10000 by default. The API health check at `/api/health` is liveness only.

To run only the blob emulator, use `docker compose up -d azurite`. The throwaway OIDC provider, seed, SMTP inbox, and HTTPS HIS stub are provided by `Tools/GheFixtures` for local/test use and are not enabled by the normal Compose application stack.

## Historical attachment migration

The opt-in .NET `attachment-migration` profile reads the legacy `uploads` volume read-only and writes attachments to Azurite. Inventory source records, verify copied bytes/references, and retain the source until recovery is no longer needed.

## Persistent data

`pgdata` and `azurite_data` are persistent volumes. The `uploads` volume is retained only as a possible source for the one-off legacy migration.

```powershell
docker compose down       # keeps volumes
docker compose down -v    # removes database, Azurite, and legacy upload data
```

The second command destroys data. Do not publish PostgreSQL or Azurite ports publicly. Production requires a TLS reverse proxy, explicit trusted-proxy configuration, approved secret delivery, durable private attachment storage, and rehearsed database/blob backup and restore. See [the deployment guide](docs/DEPLOY.md).
