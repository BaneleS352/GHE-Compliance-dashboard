# Codebase Audit and Cleanup Tracker

**Status:** Active; source behavior still requires periodic review.
**Updated:** 2026-12-15

This tracker records current audit work. For release readiness, use
[TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md). Migration plans and dated audit
reports are historical evidence, not live checklists.

## Completed in this documentation and Docker update

- Aligned setup, architecture, deployment, CI, security, identity, schema, and
  HIS documentation with the ASP.NET/React/.NET fixture architecture.
- Marked the ASP.NET migration and frontend remediation plans as historical
  records with their final CI evidence and remaining external acceptance.
- Replaced stale Docker guide instructions for deleted Compose overlays.
- Updated Docker CI to validate the current Compose file, build the frontend,
  backend, and .NET fixture image, apply migrations against disposable
  PostgreSQL, and smoke-test Nginx proxying to API health.
- Corrected the frontend Docker build to pass the local-auth flag into the
  build stage, force dummy-user mode off in container images, and remove the
  retired stub Nginx configuration path.
- Aligned Compose database defaults with the host-development `.env`: Compose
  uses its bundled database by default while `dev.bat` keeps the host
  `DATABASE_URL`. Compose interpolation passes for the default stack and both
  one-shot profiles; no containers were started.
- Local Compose defaults the API to Development to match its bundled non-TLS
  PostgreSQL service. Production deployments must explicitly select Production
  and provide verified-TLS database URLs.
- Whole-page E2E contracts now cover all 77 discovered Playwright tests and
  their meaningful direct and helper interactions. The static quality gate
  passes; a clean local browser run passed 77/77 against disposable PostgreSQL.
  Current-worktree CI and production-like browser acceptance remain open in the
  coverage goal.
- `dev.bat` now starts pinned Azurite through `npx` and no longer checks for or
  invokes Docker. Local Azurite data is stored under the user's LocalAppData.

## Source review finding

- HIS reconciliation now runs from `/api/auth/me` for linked OIDC users using
  the stored employee code when no Graph token is provided. Local-auth continues
  to reconcile on every start, and an existing manager record is refreshed from
  HIS during that lookup. First-login OIDC still depends on Graph because the
  validated token employee-code claim is not mapped. The 2026-12-15 HIS sample
  confirms `salaryManagerEmployeeCode` (`__HS0286`) resolves the approver; the
  entity code is a legacy fallback, while `managerEmployeeCode` identifies the
  separate line manager. Organization resolution now creates or reconciles a
  local organization from HIS `companyName`, while `branchName` remains a
  separate profile value; see `HIS-PROFILE-SYNC.md`.

## Remaining audit and acceptance work

- Continue source review across API authorization, database invariants,
  attachment lifecycle, hosted workers, and frontend/API contract mapping.
- `dev.bat` now sets both `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT` to
  `Development` before its migration job and backend launch. The configured
  local PostgreSQL connection passed read-only `SELECT 1` probes under `Prefer`
  and rejected `VerifyFull`, confirming the old launcher inherited Production's
  TLS requirement. No migration was rerun against the configured database.
- The PostgreSQL schema integration fixture now also runs the actual
  `Backend.dll --migrate` deployment command against its disposable CLI
  database. The focused migration gate passed 5/5, and the full .NET suite
  passed 366/366 with no skips against temporary PostgreSQL and Azurite.
- The local `GheDiagnostics` project builds successfully with serialized
  MSBuild and shared compilation disabled (0 warnings/errors). The reported
  MSB3491 write failure was cleared by shutting down stale MSBuild/compiler
  servers; no source defect reproduced.
- The 2026-12-14 full Playwright run passed 77/77 against isolated services.
  A fresh rerun in this audit continuation is pending because the temporary
  SMTP/HIS fixture CA is no longer available. The user approved a replacement
  short-lived test CA, but the automated CurrentUser trust-store import was
  canceled by automatic approval review (`ERROR_CANCELLED`). The user chose to skip a rerun, so
  the 77/77 result above remains the latest browser evidence. The replacement
  CA and all temporary audit files were removed; no trust-store entry remains.
- Run Docker CI or an equivalent controlled stack before claiming the image
  workflow passed; this change has not been executed here.
- Complete staging Entra/Graph/HIS, live email/TLS, accessibility, telemetry,
  production storage, reverse-proxy, and backup/restore acceptance as tracked
  in `TEST-COVERAGE-GOAL.md`.
- Retain the owner-accepted performance comparison and cutover/rollback
  rehearsal exceptions with their stated expiry condition; do not describe
  them as completed benchmarks.
