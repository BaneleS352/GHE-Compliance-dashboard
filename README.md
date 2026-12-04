# GHE Compliance Dashboard

Gift, Hospitality & Entertainment compliance declaration management system.

## Current services

| Path | Responsibility | Stack |
|---|---|---|
| `Backend/` | Current API and deployment-time PostgreSQL migration job | ASP.NET Core 10, SQL-first Npgsql |
| `Enterprise Compliance Platform/` | Single-page application | React, Vite, TypeScript |
| `NodejsBackend/` | Migration reference, remaining comparison tooling, and legacy attachment migration utility | Express, Prisma, PostgreSQL |

The intended end state is ASP.NET as the only backend. Production must never run Node and ASP.NET against the same live database or split traffic between them. Node remains in the repository only until the retirement benchmark and remaining legacy-tool work are accepted. See [the migration plan](docs/ASP.NET-MIGRATION-PLAN.md) for current blockers and exit criteria.

## Local development

`dev.bat` builds and starts the ASP.NET API and React frontend. It still uses Node 22/npm for Azurite and test-provider helpers while those utilities are being retired; that does not start the Node API.

```powershell
dev.bat
```

The API listens on port 3001 and the Vite frontend on port 5173. Configure local database, OIDC, Azurite, and optional integration settings in the root `.env` and frontend `.env.local`. Local employee authentication is available only when explicitly enabled outside Production.

## Docker

`docker-compose.yml` builds the ASP.NET API, frontend, PostgreSQL, and Azurite. The separate `schema-migrate` profile runs the ASP.NET deployment-time migration job; migrations do not run when the API starts. Email and attachment cleanup workers run inside the API process.

```powershell
docker compose --profile schema-migrate run --rm schema-migrate
docker compose up -d --build
```

The current Compose storage adapter requires Azurite. Production attachment storage and hosting constraints are still open decisions, so this Compose configuration is not a production-readiness claim. Review [the deployment guide](docs/DEPLOY.md) before using it beyond local or controlled environments.

## Verification

```powershell
dotnet test Tests/Tests.csproj
```

PostgreSQL integration gates require the documented disposable test database configuration. Frontend checks are in `Enterprise Compliance Platform/`. The Node test suite remains a migration comparison source until the replacement benchmark is accepted; it does not make Node a production backend.

## Documentation

- [Migration plan and Node retirement benchmark](docs/ASP.NET-MIGRATION-PLAN.md)
- [Deployment guide](docs/DEPLOY.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Docker guide](DOCKER.md)
