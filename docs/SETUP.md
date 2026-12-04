# Local Development Setup

## Prerequisites

- .NET 10 SDK
- Node.js 22 or later and npm (currently used for the frontend, Azurite, and the temporary local OIDC test-provider helper; it does not run the API)
- PostgreSQL 16 or compatible

## Windows quick start

1. Ensure PostgreSQL is running and configure the development connection in the root `.env` copied from `.env.example`.
2. Configure the SPA in `Enterprise Compliance Platform/.env.local`.
3. Run `dev.bat`.

The launcher builds and starts `Backend/` with `dotnet`, reads backend settings from the root `.env`, runs the ASP.NET deployment-time schema migration, starts the React/Vite frontend, and starts Azurite. It does not start the Node API. The launcher still requires Node/npm to run Azurite and, when dummy-user mode is enabled, the temporary OIDC test provider. PostgreSQL is not installed or started by the launcher.

The API is `http://localhost:3001`; Vite is `http://localhost:5173`. Entra configuration is read from the backend environment file and the SPA environment file. Set `LOCAL_AUTH_ENABLED=true` only for nonproduction local employee login; Production rejects that setting.

## Manual ASP.NET startup

Set the backend environment variables in the shell (ASP.NET does not load the Node `.env` file itself), including `DATABASE_URL`, `DATABASE_MIGRATION_URL`, `OIDC_AUTHORITY`, `OIDC_ISSUER`, `OIDC_AUDIENCE`, `OIDC_ALLOWED_CLIENT_IDS`, and `OIDC_REQUIRED_SCOPE`. For local non-TLS PostgreSQL, run under `ASPNETCORE_ENVIRONMENT=Development`.

```powershell
dotnet build Backend/Backend.csproj
dotnet run --project Backend -- --migrate
dotnet run --project Backend
```

In another terminal:

```powershell
cd "Enterprise Compliance Platform"
npm install
npm run dev
```

ASP.NET owns the schema migrations. The API and hosted workers do not apply migrations on startup. Use separate runtime and DDL credentials outside local development.

## Local OIDC test provider

When `VITE_ENABLE_DUMMY_USERS=true`, `dev.bat` starts the temporary Node-based OIDC provider from `NodejsBackend`. It is isolated local-test tooling, not the API and never for production. Its metadata/JWKS has been adapted for ASP.NET, but full end-to-end stub-flow acceptance remains a migration-plan gate. Do not connect it to production databases or tenant credentials.

## Attachments and email

`dev.bat` starts the npm-managed Azurite emulator on `127.0.0.1:10000` and persists data under `NodejsBackend/data/azurite`. Start it manually with `npm run attachments:dev` from `NodejsBackend` if needed. Verify availability with `npm run attachments:verify-azurite`.

The current ASP.NET storage adapter requires Azurite. Production storage remains undecided; Azurite is not a production durability/availability decision. The legacy `uploads` migration command is in `NodejsBackend` and is exposed through the opt-in Compose `attachment-migration` profile. Inventory and verify legacy rows before deleting its source data or removing the tool.

Email delivery is disabled unless `EMAIL_DELIVERY_ENABLED=true` and SMTP settings are provided. Delivery and attachment cleanup run as internal ASP.NET hosted workers; there is no separate email-worker process/profile in the current Compose design. Use a safe SMTP capture destination for local testing.

## Tests and verification

```powershell
dotnet test Tests/Tests.csproj
cd "Enterprise Compliance Platform"
npm test
npm run typecheck
npm run build
```

PostgreSQL integration tests use disposable databases configured through `TEST_DATABASE_URL`; they may be skipped when the required test database is not configured. Check test output and CI results rather than assuming a skip is a pass. The Node test suite remains available as a migration comparison source until API parity and retirement gates are accepted; it is not the production backend.

Playwright tests are under `Enterprise Compliance Platform/e2e`. Follow the current CI workflow for the required database, identity-provider, and browser setup; the legacy Node test provider is still part of that setup until end-to-end ASP.NET provider acceptance is complete.

## Troubleshooting

- **PostgreSQL TLS failure:** local Compose PostgreSQL has no TLS. Use Development only for local environments; Production must retain certificate verification.
- **Missing OIDC configuration:** set all required `OIDC_*` values or use the isolated local test provider. Never weaken token validation to make a test pass.
- **Migration failure:** run the explicit `--migrate` job with the correct database and inspect sanitized logs. Do not start the API with DDL permissions as a workaround.
- **Azurite unavailable:** start the emulator and verify port 10000. This is local/test setup, not a substitute for selecting production storage.
- **Port conflict:** inspect ports 3001 and 5173 before starting another process.
- **Node.js requirement:** Node remains needed by the frontend and temporary Azurite/test-provider/legacy-data tools. Its API runtime is not used by `dev.bat`.
