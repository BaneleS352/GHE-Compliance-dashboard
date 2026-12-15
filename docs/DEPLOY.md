# Deployment Guide

## Readiness status

The ASP.NET API is the only backend, and the Node backend plus its CI/runtime dependencies have been retired. The Compose stack is for local and controlled testing. Production storage, target hosting/network controls, staging Entra/Graph/HIS acceptance, live email/TLS operations, accessibility acceptance, telemetry, and backup/restore rehearsal remain external release items in [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md). Performance comparison and rollback rehearsal were accepted by the owner as documented exceptions in the retirement record; they are not measured evidence.

Do not treat Compose as production approval. In particular, the current attachment adapter is Azurite-only, local PostgreSQL is non-TLS, and Compose does not provide the production secret, backup, monitoring, or reverse-proxy setup.

## Local and controlled Compose stack

Copy `.env.example` to `.env` and configure Entra client/API values. The local Compose stack uses its bundled PostgreSQL with loopback-only defaults; production deployments must set `DATABASE_URL_DOCKER`, `DATABASE_MIGRATION_URL_DOCKER`, and secrets from an approved secret store. For the bundled database, use a nonproduction `BACKEND_ENVIRONMENT` because it is non-TLS.

Apply migrations with the separate job, then start the stack:

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
docker compose ps
docker compose logs -f backend
```

The API reads `DATABASE_URL`; the one-shot `schema-migrate` job reads `DATABASE_MIGRATION_URL`. Use separate least-privilege roles outside local development. The API and hosted workers do not apply migrations at startup. The frontend binds to `127.0.0.1:3000`, the API to `127.0.0.1:3001`, and Azurite to `127.0.0.1:10000` by default. `/api/health` reports liveness only.

`docker compose up -d azurite` can start only the blob emulator. The .NET test fixtures run through `Tools/GheFixtures`; they are not part of the normal application Compose stack. Never connect fixture services, seeded identities, or local credentials to production data or tenants.

The optional `attachment-migration` profile runs the .NET one-off migration for historical local-disk uploads. Inventory source rows and verify copied bytes and references before retiring source data. It mounts the legacy `uploads` volume read-only.

## Production deployment responsibilities

The hosting platform is not selected by this repository. Any approved deployment must:

1. Build the API image from `Backend/Dockerfile` and the SPA image from `Enterprise Compliance Platform/Dockerfile`.
2. Configure `ASPNETCORE_ENVIRONMENT=Production`, verified TLS for PostgreSQL, exact OIDC issuer/audience/client/scope values, approved CORS origins, and secrets through an approved secret manager.
3. Run the migration image once with a distinct DDL credential before deploying the API. Verify migration ledger names/checksums and schema state.
4. Run the API as non-root behind a TLS reverse proxy. Restrict trusted forwarded headers to known proxy addresses; keep OpenAPI unavailable in Production.
5. Select and implement durable private attachment storage. Do not use Azurite as the production durability decision.
6. Configure backup/restore, SMTP and HIS/Graph integrations where enabled, health monitoring, log retention, cleanup/dead-letter alert ownership, and an audited first-admin provisioning process.
7. Record staging identity, API, email, integration, browser, and accessibility acceptance before release.

The health route is a liveness check; it does not establish database, storage, mail, HIS, or worker readiness. Email delivery and attachment cleanup are hosted within the ASP.NET API process and coordinate through PostgreSQL leases/outboxes.

## Identity and integration configuration

- **Entra/OIDC:** validate exact tenant issuer, API audience, authorized SPA clients, and delegated scope. Local role and record scope come from PostgreSQL.
- **Local authentication:** employee-code/password/OTP support is nonproduction-only and requires explicit backend/frontend settings. Do not enable it in a production deployment.
- **HIS/Graph:** disabled unless configured. Use HTTPS, host allow-lists, redirect rejection, bounded timeouts, and managed secrets. HIS `companyName` creates or resolves the local organization; `branchName` remains separate.
- **SMTP:** disabled by default. Configure TLS, paired credentials when used, sender identity, and dead-letter recovery ownership. Delivery is at-least-once.
- **Document protection:** the backend image packages the pinned Python helper. Protected PDF/XLSX output is required to fail closed; passwords must not be logged or stored.

## Data, rollback, and release evidence

Back up PostgreSQL and selected blob storage and rehearse restore before production cutover. The Node backend is no longer present in the working tree; rollback to it requires a deliberate source-history recovery plus a compatible database/blob restore, not simply switching an image tag. Never run two backend versions against the same live database unless a reviewed migration and compatibility plan explicitly supports it.

Record the deployed commit, migration version, environment, CI runs, staging identity/integration checks, browser acceptance, and operator approvals. Follow the remaining acceptance list in [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md); do not infer production readiness from a successful local image build.
