# Local Development Setup

## Prerequisites

- .NET 10 SDK for the API and fixture host.
- Node.js 22 or later and npm for the React/Vite frontend and Playwright.
- PostgreSQL 16 or compatible. The launcher does not install or start PostgreSQL.
- Internet access on first run so `npx` can fetch the pinned Azurite emulator. Docker is not required by `dev.bat`.

## Windows quick start

1. Copy `.env.example` to `.env` and configure a local PostgreSQL connection. `dev.bat` uses `DATABASE_URL` for both runtime and migration locally; use distinct least-privilege credentials outside local development.
2. Configure the SPA in `Enterprise Compliance Platform/.env.local`.
3. Run `dev.bat`.

The launcher builds the ASP.NET API, applies the explicit deployment-time schema migration, starts the pinned Azurite npm CLI locally, starts the .NET fixture host when dummy-user mode is enabled, and launches the React/Vite frontend. It explicitly sets both ASP.NET environment variables to `Development` for the local migration and API, so a non-TLS local PostgreSQL server uses the development connection policy. PostgreSQL must already be running. Do not use `dev.bat` as a production launcher.

The API is at `http://localhost:3001`; Vite is at `http://localhost:5173`. For nonproduction employee-code authentication, set `LOCAL_AUTH_ENABLED=true` in the root `.env` and `VITE_ENABLE_LOCAL_AUTH=true` in the SPA `.env.local`. The API rejects local authentication in Production.

## Manual API and frontend startup

Set the backend variables in the shell; ASP.NET does not automatically load `.env`. Required settings include `DATABASE_URL`, `DATABASE_MIGRATION_URL`, `OIDC_AUTHORITY`, `OIDC_ISSUER`, `OIDC_AUDIENCE`, `OIDC_ALLOWED_CLIENT_IDS`, and `OIDC_REQUIRED_SCOPE`. Use Development for local non-TLS PostgreSQL.

```powershell
dotnet build Backend/Backend.csproj
dotnet run --project Backend -- --migrate
dotnet run --project Backend
```

In another terminal:

```powershell
cd "Enterprise Compliance Platform"
npm ci
npm run dev
```

The migration job is the sole schema owner. The API and its hosted workers do not migrate at startup. Use a separate DDL credential for migration in shared or production environments. Migration checksums normalize SQL line endings to LF and accept legacy platform-specific newline checksums; SQL content changes still fail validation. Add a new migration instead of editing an applied migration.

## Local fixtures, attachments, and email

`Tools/GheFixtures` provides the throwaway OIDC/JWKS provider, deterministic database seed, SMTP capture inbox, HTTPS HIS stub, and legacy attachment migration command. It is local/test tooling and must not be connected to production data or tenant credentials. `dev.bat` starts the OIDC provider and seeds its linked dummy accounts only when `VITE_ENABLE_DUMMY_USERS=true` is set in the SPA environment file. Dummy-user mode resets deterministic fixture records in the configured local database; use it only with the disposable local development database.

Azurite is the only attachment-storage adapter currently implemented. `dev.bat` starts Azurite 3.38.0 with `npx` and stores its data under `%LOCALAPPDATA%\GHEComplianceDashboard\Azurite`; it binds to loopback port 10000. To start it manually in PowerShell, use `npx --yes azurite@3.38.0 --location "$env:LOCALAPPDATA\GHEComplianceDashboard\Azurite" --blobHost 127.0.0.1 --blobPort 10000`. Docker Compose remains available for the container stack, but it is not needed for local development. Azurite is not the production storage decision.

Email delivery is disabled unless `EMAIL_DELIVERY_ENABLED=true` and SMTP settings are configured. Delivery and attachment cleanup run as internal ASP.NET hosted services; there is no separate worker container.

## Verification commands

```powershell
dotnet test Tests/Tests.csproj -c Release
cd "Enterprise Compliance Platform"
npm test
npm run typecheck
npm run quality
npm run build
npx playwright test --retries=0
```

PostgreSQL integration checks require the documented disposable `TEST_DATABASE_URL`; inspect output to distinguish passed checks from skipped checks. Playwright needs PostgreSQL, Azurite, and the fixture host's SMTP test certificate/configuration. CI is the authoritative runtime gate when local Docker or executable policy blocks newly built binaries.

Configured-provider preflight (read-only unless stated) is available through `Tools/GheDiagnostics`:

```powershell
dotnet run --project Tools/GheDiagnostics -- smtp      # add --send-test --to <address> to send
dotnet run --project Tools/GheDiagnostics -- his --employee-code <digits>
dotnet run --project Tools/GheDiagnostics -- oidc
dotnet run --project Tools/GheDiagnostics -- email-db
dotnet run --project Tools/GheDiagnostics -- azurite
```

See [OPERATIONS.md](OPERATIONS.md) for stage meanings and limits.

The diagnostics load configuration in this order: root `.env`,
`Enterprise Compliance Platform/.env.local`, `Enterprise Compliance Platform/.env`,
then process environment variables. Later sources override earlier values.
This is a separate CLI process; a PASS shows only that the selected probe worked
with the values it loaded. It does not prove that the API process uses the same
configuration or that a full user workflow succeeds. Run the checks from the
environment whose connectivity and credentials you want to inspect, and label
fixture, local, staging, and production results separately.

The HIS command follows the retired Node `staff:inspect` behavior: it prints the
lookup URL, response shape, and full response body to the console. HIS records
can contain employee personal information; do not save this output in shared
logs or CI artifacts. Authentication header values remain hidden.

## Troubleshooting

- **PostgreSQL TLS failure:** local PostgreSQL may be non-TLS; use Development locally. Production requires verified TLS.
- **Migration failure:** run `--migrate` with the migration connection and inspect sanitized logs. Do not grant DDL rights to the API as a workaround.
- **Azurite unavailable:** check the Azurite window for npm/network errors and verify port 10000.
- **Missing OIDC configuration:** configure every required `OIDC_*` value or use the isolated local fixture provider. Do not weaken token validation.
- **Port conflict:** check ports 3001, 5173, 10000, and the fixture ports 55139/55144 used by `dev.bat` dummy-user mode. CI/Playwright defaults remain configurable and commonly use 55439/55444; Windows Hyper-V can reserve that range on some machines.
