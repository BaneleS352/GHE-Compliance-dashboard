# CI and CD workflow map

## Continuous integration

`.github/workflows/ci.yml` is the integration entry point. It runs on branch pushes, pull requests, and manual dispatch, and calls the current backend, PostgreSQL, frontend, and browser workflows.

| Gate | Workflow | Coverage |
|---|---|---|
| Backend | `backend.yml` | .NET restore/build, unit tests, API smoke, and PostgreSQL integration/race checks. |
| PostgreSQL | `database.yml` | Disposable PostgreSQL integration, migration ownership/adoption checks, and schema smoke assertions. |
| Frontend | `frontend.yml` | Typecheck, quality rules, Vitest, and production Vite build. |
| Browser | `postgres-normalization.yml` | Playwright desktop/mobile journeys against ASP.NET with PostgreSQL and the .NET fixture host. |
| Docker (separate path-triggered workflow) | `docker.yml` | Compose validation, frontend/backend/fixture image builds, explicit schema migration, and Nginx-to-API health smoke. |

The Node.js backend, its test jobs, and its dependency audit have been retired. Node remains a build/runtime dependency for the frontend toolchain; backend unit and integration checks use .NET. `secOps.yml` audits the frontend lockfile and pinned Python document-protection requirements.

CI uses isolated test settings and a throwaway OIDC/JWKS provider. Those checks do not prove tenant configuration or production operations. Check [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md) for current counts and external acceptance work; dated progress entries are evidence for their run, not guarantees about later changes.

## Continuous deployment and release limits

There is no automatic deployment workflow. The repository does not define a registry, hosting target, environment approvals, deployment credentials, or rollback mechanism. Docker CI builds and exercises images but does not publish them. Production responsibilities are described in [DEPLOY.md](DEPLOY.md).

GitHub branch protection and required-check selection are repository settings and cannot be guaranteed by workflow files alone. Configure the backend, PostgreSQL, frontend, browser, Docker, and dependency-audit checks as required for protected release branches.
