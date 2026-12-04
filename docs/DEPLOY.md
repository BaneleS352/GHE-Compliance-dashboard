# Deployment Guide

## Readiness status

The current API implementation and Compose `backend` are ASP.NET. The production attachment-storage provider, hosting/network/support environment, Prisma-migrated database adoption evidence, full API parity, performance benchmark, and backup/restore cutover rehearsal remain open. The checked-in Azurite configuration is suitable for local and controlled testing, not a production durability/availability commitment. Do not treat this guide as production approval until the open gates in [the migration plan](ASP.NET-MIGRATION-PLAN.md) are closed.

Production must run one backend at a time. Do not start Node and ASP.NET against the same live database or route production traffic between them.

## Docker local/controlled deployment

1. Copy `.env.example` to `.env` and configure the database, Entra SPA/API registration, CORS, and local storage. Keep secrets in a deployment secret store outside development.
2. For the bundled non-TLS PostgreSQL service, explicitly set the API environment to a nonproduction environment. Never weaken PostgreSQL certificate verification in Production.
3. Apply schema changes with the separate ASP.NET migration job, then start the API and frontend:

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
docker compose ps
docker compose logs -f backend
```

The API uses `DATABASE_URL`; the `schema-migrate` one-shot uses `DATABASE_MIGRATION_URL`. Use distinct least-privilege credentials: only the migration job receives DDL rights. API startup and internal workers never apply migrations. Email delivery and attachment cleanup are hosted inside the API process; email delivery remains disabled until an approved SMTP relay is configured.

The frontend defaults to host port 3000 and the API to host port 3001. Both bind to loopback by default. `/api/health` is a liveness check and does not prove that PostgreSQL, object storage, email, HIS, or background queues are ready.

### Local test identity

The opt-in stub Compose overlay is for isolated local tests only. It uses a throwaway identity issuer and isolated database; never use it with production data. The provider currently uses Node-based test tooling even though its OIDC discovery/JWKS endpoints have been adapted for ASP.NET. End-to-end ASP.NET stub acceptance remains a migration gate.

Local employee-code/password/OTP authentication requires explicit `LOCAL_AUTH_ENABLED=true` outside Production. ASP.NET must reject that setting in Production. Production authentication uses provider-issued Entra/OIDC bearer tokens.

## Manual ASP.NET deployment outline

The target host and platform are not yet selected, so these are deployment responsibilities rather than a platform-specific runbook:

1. Build and publish `Backend/Backend.csproj` for the approved runtime/container platform.
2. Configure `ASPNETCORE_ENVIRONMENT=Production`, a TLS-verified PostgreSQL runtime connection, Entra authority/issuer/audience/allowed clients/scope, approved CORS origins, and the selected secret provider.
3. Run the published ASP.NET migration job once with a distinct DDL credential before starting the API. Verify the migration ledger and catalog.
4. Run the API as a non-root service behind the approved TLS reverse proxy. Trust forwarded headers only from configured proxy addresses. Keep OpenAPI disabled in Production.
5. Configure private production attachment storage, SMTP (if enabled), HIS/Graph settings, health/monitoring, backup/restore, log retention, and operational alert ownership.
6. Use a reviewed and audited process to provision the first administrator. The legacy Node bootstrap command is not a supported ASP.NET operational procedure; this bootstrap path must be specified and approved before cutover.

Do not deploy the current Azurite-only adapter as a production storage decision by default. Select and test the production provider, then plan the transition for existing opaque attachment references and pending cleanup rows.

## Attachments and document protection

The ASP.NET API stores metadata and cleanup work in PostgreSQL and keeps blob access behind authenticated `/api/files` routes. The current adapter is Azurite-only. Its cleanup worker retries from the PostgreSQL outbox; monitor pending/retry/exhausted work and define operator reconciliation before production.

The opt-in `attachment-migration` Compose profile is a temporary Node-based utility for copying historical local-disk files into Azurite. It mounts the legacy `uploads` volume read-only. Inventory all remaining legacy rows, verify copied content and updated references, and keep source files until recovery is no longer needed. Remove the profile and Node dependency only after the migration is complete and evidenced.

The ASP.NET image includes the pinned Python document-protection helper. The deployment-image PDF/XLSX encryption round-trip and failure behavior still require CI acceptance. The password must not be logged or persisted; failures must never return unprotected input.

## Identity and integration configuration

- Entra: configure the exact tenant issuer, API audience, SPA client ID allow-list, and required delegated scope. Local roles and scopes are read from PostgreSQL, not token role claims.
- HIS/Graph: disabled unless explicitly configured. Use HTTPS, approved host allow-lists, redirect rejection, bounded timeouts, and secrets from the deployment secret store. Validate branch-to-organization mappings against provisioned organizations.
- SMTP: disabled by default. Configure host, port, TLS, optional paired credentials, and sender identity. Email delivery is at-least-once because a process can fail after provider acceptance and before recording success.
- Storage: production provider and identity/network configuration remain open and are a cutover blocker.

## Backup, cutover, and rollback

Before cutover, choose database/blob retention and backup owners, take backups, and rehearse restore into an isolated environment. Prove the restored data is readable by the rollback runtime.

During the approved exclusive window: stop Node API and workers; drain requests and pause writes; take final PostgreSQL and object-storage backups; run exactly one ASP.NET migration job; verify ledger/catalog results; start ASP.NET as the sole backend; switch the existing `/api` origin; then execute the approved login, declaration, approval, admin, report, file, email, and integration smoke journeys.

If rollback criteria are met, stop ASP.NET first, restore the rehearsed database and blob state compatible with Node, verify that state, and only then restart Node as the sole backend. Never point Node at an ASP.NET-mutated schema or object layout it cannot safely read.

## Verification and current remaining gates

Run the tests and CI gates in [the migration plan](ASP.NET-MIGRATION-PLAN.md). Do not infer a pass from source presence or workflow definitions. Before Node runtime removal, record:

- route/contract and security parity for all retained endpoints;
- fresh-database migration and adoption of an actual Prisma-migrated database;
- ASP.NET OIDC/local-auth test journeys and database-backed abuse cases;
- production storage and document-protection image acceptance;
- performance benchmark against Node in equivalent isolated environments;
- backup/restore, exclusive cutover, and rollback rehearsal;
- current CI results and updated operator documentation.

After these gates pass, retire Node backend CI/runtime dependencies. Retain a one-off Node data tool only while its input inventory and removal condition are explicit and bounded.
