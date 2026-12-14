# GHE Compliance Dashboard — Agent Memory

## Project Overview

Gift, Hospitality & Entertainment compliance declaration management system.
Two-service architecture: ASP.NET Core backend + React/Vite frontend.

| Service | Stack | Port |
|---------|-------|------|
| Backend | ASP.NET Core 10, SQL-first Npgsql, PostgreSQL (single provider) | 3001 |
| Fixtures | .NET 10 console/web host (`Tools/GheFixtures`) | 55439 (OIDC), 2525 (SMTP), 55444 (inbox), 55446 (HIS) |
| Frontend | React 18, Vite, TypeScript | 5173 (dev), 80 (Docker) |

The Node.js backend was retired on 2026-12-07. The .NET fixture host now owns
the seed, OIDC test provider, SMTP inbox, HIS stub, and legacy attachment
migration. Git history retains the Node source.

## Key Paths

| Path | Purpose |
|------|---------|
| `Backend/Controllers/` | HTTP surface (thin; delegates to services) |
| `Backend/Services/` | Business logic and PostgreSQL queries |
| `Backend/Security/` | Identity resolution and role/record-scope policy |
| `Backend/Database/Migrations/*.sql` | Embedded, versioned schema (count from the directory, never hardcode) |
| `Backend/Database/PostgresMigrationRunner.cs` | Deployment-time migration job (`--migrate`) |
| `Backend/Hosting/` | Middleware, error mapping, internal workers |
| `Tools/GheFixtures/` | OIDC test provider, SMTP inbox, HIS stub, seed, attachment migration |
| `Tests/` | NUnit unit, API smoke, and PostgreSQL integration/race tests |
| `Enterprise Compliance Platform/src/app/pages/` | React page components |
| `Enterprise Compliance Platform/src/services/api.ts` | API client + `toApiDeclaration`/`mapDeclaration` mappers |
| `Enterprise Compliance Platform/src/types/declaration.ts` | `Declaration` interface (single source of truth) |
| `Enterprise Compliance Platform/e2e/` | Playwright browser journeys (77 tests) |
| `docs/ASP.NET-MIGRATION-PLAN.md` | Historical migration plan and retirement record |
| `docs/CODEBASE-AUDIT-CLEANUP.md` | Current source audit and cleanup tracker |

## Testing

```powershell
# ASP.NET backend + PostgreSQL integration gates (needs TEST_DATABASE_URL for DB tests)
dotnet test Tests/Tests.csproj -c Release

# Frontend unit tests (Vitest + Testing Library)
cd "Enterprise Compliance Platform"; npm test

# Browser journeys (needs PostgreSQL, Azurite, and the SMTP test certificate)
cd "Enterprise Compliance Platform"; npx playwright test --retries=0
```

CI (`GHE Compliance Dashboard CI`) runs the .NET backend checks, PostgreSQL
lifecycle and migration-ownership gates, the frontend quality/tests/build, and
Playwright against the ASP.NET API with the .NET fixture host. Docker CI builds
the SPA/API/fixture images, applies migrations to disposable PostgreSQL, and
smoke-tests the Nginx-to-API health route.

## Important Details

- **PostgreSQL is the single provider**; SQLite support is fully removed.
- The ASP.NET deployment-time migration job is the sole schema owner. The API
  does not apply migrations at startup. The `_prisma_migrations` ledger table
  name is retained for compatibility with the historical migration stream.
- `Declaration.id` stays the public `GHE-YYYY-NNNNNN` text reference with an
  internal numeric `declarationPk` referenced by all child tables.
- Declaration and SystemConfig monetary fields use `Decimal(19,2)`; API
  boundaries convert to JSON numbers after validation caps precision to cents.
- Bearer tokens are provider-issued RS256 JWTs validated via JWKS. Local
  employee-code auth exists only in nonproduction (`LOCAL_AUTH_ENABLED`).
- `User.managerId` is the only persisted manager relationship; `lineManager`
  is an API display value derived from that FK, while declaration snapshots
  retain historical manager names.
- API responses carry no tokens beyond the Authorization header (MSAL
  sessionStorage cache in the SPA). `/api/docs`/OpenAPI is disabled in production.
- The `--migrate` job refuses a non-empty database without a migration ledger
  and validates ledger names/checksums before applying anything.
- Root `.env` supplies host-side `DATABASE_URL` for `dev.bat` and shared OIDC
  settings. Compose uses its bundled database by default; set
  `DATABASE_URL_DOCKER` / `DATABASE_MIGRATION_URL_DOCKER` for a different
  container-reachable database. `Enterprise Compliance Platform/.env.local`
  configures the Vite development server.
- `dev.bat` starts pinned Azurite locally through `npx` (no Docker required)
  and can start the .NET OIDC test provider from `Tools/GheFixtures` for
  dummy-user development.
  Nonproduction employee-code authentication uses `LOCAL_AUTH_ENABLED=true`.

## Work State

### Completed
- ASP.NET API parity across auth/local auth, declarations, workflow, files,
  reports/exports/document protection, admin configuration, email outbox, HIS.
- Playwright suite green against ASP.NET: 66/66 in CI run `47795135916`;
  current local whole-page suite passes 77/77 (2026-12-14). Current changes
  still need CI evidence.
- Node retirement: e2e fixtures, seed, OIDC provider, SMTP inbox, HIS stub,
  and the legacy attachment migration now run from `Tools/GheFixtures`; the
  Node backend, its CI jobs, and its dependency audit were removed.

### Active
- Cross-repository source audit and cleanup; see `docs/CODEBASE-AUDIT-CLEANUP.md`.
- External acceptance: Docker/Nginx staging, Entra/Graph/HIS, live email/TLS,
  accessibility, telemetry, and operational backup/restore.
- Performance comparison and cutover/rollback rehearsal were accepted as
  documented owner exceptions; they are not measured results.

### Blocked
- Local Docker-backed checks and Smart App Control restrictions can block
  freshly built binaries; CI is the authoritative runtime gate.

## Next Move
1. Continue the cross-repository source audit and keep the audit tracker current.
2. Complete external acceptance with staging and production-like environments.

## Relevant Files
- `docs/ASP.NET-MIGRATION-PLAN.md` — migration source of truth and retirement record
- `docs/TEST-COVERAGE-GOAL.md` — coverage backlog and verification evidence
- `Backend/Database/Migrations/` - latest migration is the highest-numbered file (never hardcode its name)
- `Tools/GheFixtures/SeedData.cs` — deterministic browser-test dataset
- `Enterprise Compliance Platform/package.json` — frontend scripts (typecheck, quality)
