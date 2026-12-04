# Architecture Overview

## Current topology

```text
React SPA (Nginx/Vite)
        │ same-origin /api
        ▼
ASP.NET Core API (port 3001)
  ├─ Controllers: HTTP binding and response contracts
  ├─ Services: domain rules, authorization scopes, SQL transactions
  ├─ NpgsqlDataSource: pooled PostgreSQL connections
  ├─ EmailOutboxWorker: internal hosted service
  └─ AttachmentCleanupWorker: internal hosted service
        │
        ├─ PostgreSQL: domain state, audit, workflow, outboxes
        ├─ IAttachmentStorage: Azurite implementation today
        ├─ SMTP: optional email delivery
        └─ Graph/HIS: optional staff profile integration

Deployment job: ASP.NET --migrate → PostgreSQL
```

The current API service is `Backend/`. `NodejsBackend/` is retained as the migration comparison source and for remaining one-off/test tooling; it is not the production API. The objective is to remove Node after the [replacement benchmark](ASP.NET-MIGRATION-PLAN.md#node-replacement-benchmark--mandatory-retirement-gate) and all retirement gates pass.

## ASP.NET project shape

- `Backend/Controllers/` binds HTTP requests to services and maps responses.
- `Backend/Services/` contains declaration, workflow, admin, report, file, identity, notification, and integration behavior.
- `Backend/Security/` resolves the validated identity to an active local user and applies role/record-scope rules.
- `Backend/Database/` owns Npgsql connection registration and versioned SQL migration execution.
- `Backend/Hosting/` owns request/error middleware and internal hosted workers.
- `Backend/Integrations/` contains external-storage adapters.
- `Tests/` contains unit, API smoke, and PostgreSQL integration/race coverage.

Keep controllers thin and transactions in the service operation that owns the invariant. Use parameterized SQL and pass one explicit Npgsql transaction through updates that must commit together. Avoid an ORM or a generic repository layer: PostgreSQL-specific row locks, `SKIP LOCKED`, views, triggers, and exact decimal behavior are part of the system contract.

## Data and migration ownership

PostgreSQL is the only supported application database. ASP.NET uses a pooled `NpgsqlDataSource`; runtime API credentials should not have DDL rights. A separate deployment-time `--migrate` job owns schema changes and preserves the existing Prisma migration history/checksums. API startup and hosted workers do not apply DDL. The migration job uses a separate least-privilege credential and must be run before ASP.NET starts after a schema change.

The declaration's public `GHE-...` reference remains distinct from its internal numeric key. Money is stored at exact cent precision. Audit history is append-only at the database boundary. Workflow approval and worker claims use PostgreSQL transactions/locking to prevent duplicate state changes across instances.

## Authentication and authorization

Production requests use provider-issued Entra/OIDC bearer tokens. ASP.NET validates signature, issuer, audience, lifetime, allowed client, and delegated scope, then resolves the configured issuer and immutable subject to an active PostgreSQL user. Roles and organization/department/manager relationships come from that local row, never from mutable token role claims.

Employee-code/password/OTP local authentication is for explicitly enabled nonproduction environments only; startup rejects it in Production. Role checks alone are insufficient: services enforce organization, department, ownership, workflow assignment, and other record scopes at the operation boundary.

## Files and background work

File metadata and durable cleanup work live in PostgreSQL; blob bytes are private and accessed only through authenticated API routes. `IAttachmentStorage` currently has an Azurite adapter. Production storage is undecided, and Azurite is not treated as a production durability/availability service. Choose a provider and plan opaque-reference plus pending-cleanup transition before production cutover.

Email delivery and attachment cleanup run as internal `BackgroundService` workers in the API host. PostgreSQL outboxes, `FOR UPDATE SKIP LOCKED`, leases, bounded retries, and idempotent operations let multiple API instances coordinate work. Email delivery is at-least-once; SMTP remains disabled unless explicitly configured.

Document protection uses a packaged Python helper in the ASP.NET image. PDF/XLSX round-trip acceptance in that image remains a deployment gate. Passwords, document content, credentials, and provider error bodies must not be logged or returned.

## Current transition boundary

Root Compose builds ASP.NET for `backend` and includes an ASP.NET `schema-migrate` job. It retains a separate Node image only in the opt-in legacy attachment-migration profile; test and CI dependencies are also still being retired. The local OIDC test provider now serves metadata/JWKS but still needs an end-to-end ASP.NET stub-flow acceptance. Do not treat this transitional repository shape as the completed Node retirement state.
