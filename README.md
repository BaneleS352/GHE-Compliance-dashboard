# GHE Compliance Dashboard

Gift, Hospitality & Entertainment compliance declaration management system.

## Current services

| Path | Responsibility | Stack |
|---|---|---|
| `Backend/` | API and deployment-time PostgreSQL migration job | ASP.NET Core 10, SQL-first Npgsql |
| `Enterprise Compliance Platform/` | Single-page application | React, Vite, TypeScript |
| `Tools/GheFixtures/` | Test/development fixtures: OIDC test provider, SMTP capture inbox, HTTPS HIS stub, database seed, legacy attachment migration | .NET 10 |

ASP.NET is the only backend. The Node.js backend was retired after its routes, workers, migrations, seed, and test fixtures were ported to .NET; the history remains in git. Production must never run two backends against the same live database or split traffic between them. See [the migration plan](docs/ASP.NET-MIGRATION-PLAN.md) for the retirement record.

## Local development

`dev.bat` builds and starts the ASP.NET API and React frontend. It starts Azurite with the root Compose file and can start the isolated .NET OIDC fixture host for dummy-user development.

```powershell
dev.bat
```

The API listens on port 3001 and the Vite frontend on port 5173. `dev.bat` uses the host PostgreSQL connection in root `.env`; Compose uses its bundled database by default, leaving that host URL intact. Configure SPA identity in `Enterprise Compliance Platform/.env.local`. Employee-code authentication requires explicit backend and frontend flags and is unavailable in Production.

## Docker

`docker-compose.yml` builds the ASP.NET API, frontend, PostgreSQL, and Azurite. The separate `schema-migrate` profile runs the ASP.NET deployment-time migration job; migrations do not run when the API starts. Email and attachment cleanup workers run inside the API process. Compose is for local or controlled testing; production hosting and attachment storage are still deployment decisions.

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
```

The current Compose storage adapter requires Azurite. Production attachment storage and hosting constraints are still open decisions, so this Compose configuration is not a production-readiness claim. Review [the deployment guide](docs/DEPLOY.md) before using it beyond local or controlled environments.

## Verification

```powershell
dotnet test Tests/Tests.csproj
```

PostgreSQL integration gates require the documented disposable test database configuration. Frontend checks are in `Enterprise Compliance Platform/`. Browser journeys run through Playwright against the ASP.NET API with the .NET fixture host. See [the coverage goal](docs/TEST-COVERAGE-GOAL.md) for current external acceptance items.

## Documentation

- [Documentation index](docs/README.md)
- [Codebase audit and cleanup tracker](docs/CODEBASE-AUDIT-CLEANUP.md)
- [Migration plan and retirement record](docs/ASP.NET-MIGRATION-PLAN.md)
- [Test coverage and release acceptance](docs/TEST-COVERAGE-GOAL.md)
- [Deployment guide](docs/DEPLOY.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Docker guide](DOCKER.md)
