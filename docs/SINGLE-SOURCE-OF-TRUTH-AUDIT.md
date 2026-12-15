# Single Source of Truth Audit

**Status:** Audit complete; no code changed.
**Reviewed:** 2026-12-11
**Scope:** The whole application - React SPA (`Enterprise Compliance Platform/src`), ASP.NET API
(`Backend/`), SQL migrations, .NET test projects, Playwright suite, tooling (`Tools/`), CI workflows,
Compose files, and documentation.

**Question answered:** *If a design, style, brand detail, domain value, setting, or schema fact changes,
how many places must be edited?* Each finding below records the current duplication, the impact, the
recommended single source, and effort/risk.

## Method

Read-only inventory: identifier and literal scans (`#hex` colours, status/type/role/decision strings,
environment variable names, storage keys, table/constraint names, `TEST_DATABASE_URL`, e2e helper
definitions), cross-checked against the existing shared modules (`theme.ts`, `UserAccessPolicy`,
`HisOrganizationService`, `PostgresFixture`, `common-helpers.ts`, `FilteredWhereSql`).

## Verdict

The codebase already has several deliberate single sources: `theme.ts` for brand tokens and status
colour maps, `UserAccessPolicy` for role constants, `HisOrganizationService` for HIS company provisioning,
`PostgresFixture` and `common-helpers.ts` for test scaffolding, and `FilteredWhereSql` for report
filtering. The remaining duplication clusters into seven areas, ordered below by how often a change
would touch them.

| Priority | Area | Findings |
|---|---|---|
| P0 | Design tokens and brand colours | F1-F3 |
| P0 | Cross-language domain vocabulary | F4-F7 |
| P1 | Configuration settings | F8-F9 |
| P1 | SQL and schema facts | F10-F12 |
| P1 | Frontend API client and DTOs | F13-F14 |
| P2 | Test infrastructure | F15-F17 |
| P2 | Documentation and deployment | F18-F20 |

## P0 - Design tokens and brand colours

### F1 - Hard-coded colours bypass `theme.ts`

**Evidence:** `KpiCard.tsx` contains 32 hex literals; `Sidebar.tsx` 5; `ApproverDashboard.tsx` 6;
`AdminDashboard.tsx` 4; `SubmissionModal`/`SuccessModal` 6; `NewDeclarationScreen.tsx` 6; `TopBar.tsx` 4;
`LandingScreen.tsx` 4. Several repeat values already exported by `theme.ts` (e.g. `#1e1e2d` = the sidebar
ink used in `Sidebar` and `ApproverDashboard`, `#10b981`, `#ef4444`, `#f59e0b`, `#f97316` = status hexes).

**Impact:** A brand change requires editing every component, and components can drift from the palette
silently. Tailwind classes (`text-purple-900`) and hex literals encode the same brand decisions twice.

**Recommended single source:** Extend `theme.ts` (or split it into `brand.ts` for raw tokens and
`theme.ts` for semantic maps) with every token currently inlined, then replace literals. Consider CSS
custom properties for values consumed by both Tailwind classes and inline styles.

**Effort/risk:** Medium (mechanical, visually verifiable). Highest immediate value: KpiCard, SuccessModal,
Sidebar.

### F2 - Status/priority/type presentation is split between maps and ad-hoc classes

**Evidence:** `STATUS_COLORS`, `PRIORITY_COLORS`, `typeCfg`, and `TYPE_COLORS` live in `theme.ts`, but
`WorkflowTimeline.tsx`, `ApprovalQueue.tsx`, `MyDeclarationsScreen.tsx`, and dashboards still inline
Tailwind colour classes for the same statuses, and `labelToStatus` re-derives status from display text.

**Impact:** Adding a status (or changing its colour) requires editing the map and every ad-hoc usage.

**Recommended single source:** Keep the maps in `theme.ts` and make badges/timelines consume them
exclusively (`StatusBadge`, `TypeBadge`, `WorkflowTimeline`). Replace `labelToStatus` string matching
with the decision value from the API.

**Effort/risk:** Low-medium.

### F3 - `DECISION_LABELS` duplicates `APPROVAL_OPTIONS` inside `theme.ts`

**Evidence:** Both contain the same five decision labels:

```ts
export const DECISION_LABELS = { return: "Returned - ...", accept: "Approved - ...", ... };
export const APPROVAL_OPTIONS = [
  { value: "return", label: "Returned - ..." }, ...
];
```

**Impact:** Any wording change must be made twice in the same file - the classic place to forget one.

**Recommended single source:** Derive `DECISION_LABELS` from `APPROVAL_OPTIONS`
(`Object.fromEntries(APPROVAL_OPTIONS.map(o => [o.value, o.label]))`), or store one record and derive
the array.

**Effort/risk:** Trivial.

## P0 - Cross-language domain vocabulary

### F4 - Declaration status vocabulary is defined five times

**Evidence:**
- `Backend/Services/DeclarationService.Read.cs:38` (`public static readonly string[] ValidStatuses`)
- `Backend/Controllers/DeclarationWorkflowControllers.cs:19` (a second private array)
- `Backend/Services/ReportService.cs:19` (a third)
- `Backend/Database/Migrations/0009_domain_checks.sql:11` (SQL CHECK)
- `Enterprise Compliance Platform/src/types/declaration.ts` (`StatusType` union)

**Impact:** A new status needs edits in ASP.NET (three places), SQL, and the SPA, and an inconsistency
is only caught by whichever test happens to exercise that path.

**Recommended single source:** One ASP.NET vocabulary type (e.g. `DeclarationStatus` constants with
`All`) used by every service, plus one TS union derived from the same documented list, plus the SQL
CHECK. Add a contract test that compares the C# list, the TS union, and the database constraint values
(the SQL constraint can be read in PostgreSQL integration tests).

**Effort/risk:** Low-medium (behaviour-preserving; the contract test is the safety net).

### F5 - Gift/Hospitality/Entertainment type vocabulary is repeated

**Evidence:** `DeclarationService.Write.cs:32` (`ValidTypes`), `ReportService` (three `case` arms),
`AdminConfigService`, the SQL CHECK in `0009_domain_checks.sql`, and the TS `TypeBadge`/`TYPE_COLORS`.

**Impact:** Same class of risk as F4.

**Recommended single source:** One `DeclarationType` constants class in ASP.NET, one TS union, one SQL
CHECK, one contract test.

**Effort/risk:** Low.

### F6 - Role vocabulary is centralized in `UserAccessPolicy` but not everywhere

**Evidence:** `UserAccessPolicy` defines `AdminRole`/`ApproverRole`/`TeamMemberRole`, yet raw literals
`"admin"`, `"approver"`, `"teamMember"` still appear in SQL strings across services (e.g.
`AdminUserService`, `DeclarationRaceTests` seeds) and in the SPA (`Role` union, navigation policy).
There is no SQL CHECK for roles.

**Impact:** Renaming or adding a role is a cross-language change with no compile-time help on the SQL side.

**Recommended single source:** Keep `UserAccessPolicy` as the C# authority, reference its constants in
all service SQL (parameters, not interpolated literals where possible), keep the TS `Role` union, and
document the set beside the schema.

**Effort/risk:** Low.

### F7 - Decision vocabulary is split between backend maps and the approval-option table

**Evidence:** `WorkflowService.Steps.cs` (`DecisionToStepStatus`, `LegacyDecisions`), `theme.ts`
(`APPROVAL_OPTIONS`, `DECISION_LABELS`), and `ApprovalOption` rows seeded by `Tools/GheFixtures/SeedData.cs`
(`opt-1`..`opt-5`) and the legacy seed. The database is the runtime authority, the C# map decides the
status transition, and the TS list drives the UI.

**Impact:** A new decision value must be added to the DB, the C# mapping (otherwise `unmapped_decision`),
and the TS list, or the UI offers a value the API rejects.

**Recommended single source:** Declare the decision catalog (value, label, step status, declaration
status) once - as SQL seed data plus a C# mapping keyed by the same constants - and have the SPA render
the API-provided approval options rather than a local copy. A contract test asserts every configured
option has a mapping and a label.

**Effort/risk:** Medium (touches the approval contract, which has good tests).

## P1 - Configuration settings

### F8 - Environment setting names are string literals across the backend

**Evidence:** `OIDC_ISSUER` and `OIDC_AUTHORITY` each appear 7 times across `Backend/`, `LOCAL_AUTH_ENABLED`
4 times, `SMTP_HOST` 4 times, `HIS_*`/`STAFF_*`/`DATABASE_URL`/`AZURITE_*` multiple times. Each occurrence is
a raw `configuration["NAME"]`.

**Impact:** A typo silently reads `null` (optional setting) or fails at startup; renaming a setting
requires a repository-wide search.

**Recommended single source:** A `Settings` static class of `const string` names (or `record` of
`IConfiguration` accessors) used everywhere, with the deployment surfaces (`.env.example`,
`docker-compose.yml`, `dev.bat`, Playwright env, fixtures, docs) referencing the same documented list.

**Effort/risk:** Low (mechanical), medium reach.

### F9 - The same settings are declared in six deployment surfaces

**Evidence:** `OIDC_*`, `HIS_*`, `SMTP_*`, `DATABASE_URL`,
`AZURITE_*`, `LOCAL_AUTH_ENABLED`, `RATE_LIMIT_*` are repeated in `.env.example`, `docker-compose.yml`,
`docker-compose.stub.yml`, `Enterprise Compliance Platform/playwright.config.ts` (`webServer.env`),
`dev.bat`/`dev-local-auth.bat`, the test fixtures, and the docs. Recent audit findings (missing
`STAFF_BRANCH_ORG_MAP`, unhonoured `SMTP_SECURE`) came exactly from this drift.

**Impact:** Adding a setting means editing up to six files; each miss is a runtime bug that only staging
finds. (The retired staff-to-organization mapping setting has been removed; HIS `companyName` now creates the organization.)

**Recommended single source:** One machine-readable settings manifest (e.g. `settings.json` with name,
required/optional, consumer, example) used to generate or validate `.env.example` and checked by a test
that every key read by `Backend/` appears in the manifest and in the Compose mapping. Compose can keep
explicit `${...}` references, but a CI check compares them with the manifest.

**Effort/risk:** Medium (the generator/validator is new code; the payoff is the drift class of bugs
disappearing).

## P1 - SQL and schema facts

### F10 - The migration ledger name and DDL are repeated

**Evidence:** `_prisma_migrations` and its column DDL appear in `Backend/Database/PostgresMigrationRunner.cs`,
`Tests/Integration/PostgresSchemaTests.cs`, `scripts/verify-dotnet-migrations.ps1`,
`scripts/rehearse-backup-restore.sh`, and the simulated-ledger step in `.github/workflows/backend.yml`.

**Impact:** A ledger change breaks one consumer at a time; the simulated ledger can silently diverge
from the runner's.

**Recommended single source:** One documented ledger contract (the runner's constant is authoritative),
and a shared script/SQL snippet for the simulation used by CI and the PowerShell verifier. The restore
script should query the ledger name from the runner's constant through a small exported helper rather
than retyping it.

**Effort/risk:** Low.

### F11 - Table inventories are repeated in fixtures and scripts

**Evidence:** `Tools/GheFixtures/SeedCommand.cs` lists 15 tables for identity-sequence resets; tests and
the audit doc list core tables; `scripts/verify-dotnet-migrations.ps1` lists 8 core tables and 7 views;
`PostgresSchemaTests` lists tables/views/functions/triggers.

**Impact:** Adding a table with an identity column silently misses the sequence reset in the seed.

**Recommended single source:** Derive identity-sequence resets from the catalog
(`information_schema.columns` where `is_identity = 'YES'`) instead of a hard-coded list, and derive the
core table/view assertions from a single expected-catalog fixture.

**Effort/risk:** Low.

### F12 - Domain CHECK values live only in SQL

**Evidence:** `0009_domain_checks.sql` (status, step status, role, type), `0017_email_outbox.sql`
(email status/event), `0021_attachment_cleanup_outbox.sql` (cleanup status).

**Impact:** The database is the real authority, but no C#/TS constant mirrors it, so code can send a value
the database rejects (or vice versa).

**Recommended single source:** Keep the CHECK as the enforcement point; add the same values to the C#
vocabulary (F4-F7) and one contract test that reads `pg_get_constraintdef` and compares the allowed
set with the application constants. This closes the loop without moving enforcement out of the database.

**Effort/risk:** Medium (test-only additions).

## P1 - Frontend API client and DTOs

### F13 - API response shapes are re-declared in several places

**Evidence:** `src/services/api.ts` (`DeclarationResponse`), `src/types/declaration.ts` (`Declaration`),
`mapDeclaration`/`toApiDeclaration`, plus per-spec e2e interfaces (`DeclarationApi`, `Organization`,
`HighValueReportRow`, `WorkflowInstanceApi`, ...) and backend DTO records (`DeclarationResponse`,
`AdminUserDto`, report rows).

**Impact:** A field rename requires the backend record, the SPA response interface, the mapper, the
domain type, and every e2e interface.

**Recommended single source:** One SPA-level API contract module (types for every endpoint response)
exported for tests, and a golden serialization test per endpoint that fails when the backend adds or
renames a field (the .NET side already has `ResponseContractTests`; the SPA could consume a checked-in
OpenAPI document generated by the dev-only `AddOpenApi` endpoint to type-check its clients).

**Effort/risk:** Medium-high; start with the highest-traffic endpoints (`/api/declarations`,
`/api/auth/me`, reports).

### F14 - The API base URL is configured implicitly

**Evidence:** `httpClient.ts` resolves relative `/api`; Vite proxies `/api`, Playwright sets
`E2E_API_URL`, Compose uses the Nginx proxy, and `devEndpoints.ts` now compares the proxy target with
`GHE_BACKEND_URL`.

**Impact:** Mostly already single-sourced through the proxy; the residual duplication is the port
`3001` default appearing in `vite.config.ts`, `dev.bat`, Compose, and docs.

**Recommended single source:** Keep the proxy as the SPA's only base URL and move the default port into
one documented constant used by `vite.config.ts` and the diagnostics.

**Effort/risk:** Low.

## P2 - Test infrastructure

### F15 - PostgreSQL fixture boilerplate is duplicated in 13 test classes

**Evidence:** `TEST_DATABASE_URL` handling, `WithDatabase`, `ToUrl`, drop/create and teardown appear in
`AdversarialLifecycleTests`, `ApiHostTests`, `DeclarationLifecycleTests`, `DeclarationRaceTests`,
`DiagnosticsTests`, `LatencyBaselineTests`, `LocalAuthDatabaseTests`, `PostgresSchemaTests`,
`SeedFixtureTests`, `StaffProfileSyncTests`, `TimezoneRegressionTests`, `WorkerLoopTests`, and
`WorkerOutboxTests`. `Tests/Support/PostgresFixture` now exists and is used only by the newest classes.

**Impact:** A change to the database bootstrap (e.g. a new advisory option) must be applied 13 times.

**Recommended single source:** Refactor every integration class onto `PostgresFixture`.

**Effort/risk:** Medium mechanically, low semantically (the base class is already proven by the new suites).

### F16 - Playwright helpers are duplicated across specs

**Evidence:** `apiRequest`/`apiGet`/`sessionToken` are defined separately in `admin-reporting-errors.spec.ts`,
`adversarial-flows.spec.ts`, `list-interactions.spec.ts`, and `queue-dashboard.spec.ts`; token-header
helpers also exist in `attachment-flows.spec.ts`.

**Impact:** API helper improvements (error detail, PATCH support) must be made in four copies.

**Recommended single source:** Move `apiRequest`/`apiGet`/`sessionToken`/`tokenHeaders` into
`e2e/common-helpers.ts` (or `e2e/api-helpers.ts`).

**Effort/risk:** Low.

### F17 - Fixture port constants and identity magic strings repeat

**Evidence:** `http://127.0.0.1:55439` appears in `common-helpers.ts` (twice) and `global-setup.ts`;
`55444` in `global-setup.ts` and `local-auth.spec.ts`; `test-oid-e2e-<email>` is built in `common-helpers.ts`
and in `Tools/GheFixtures/SeedCommand.cs`.

**Impact:** Changing a test port or the identity scheme requires synchronized edits in two runtimes.

**Recommended single source:** One `e2e/fixture-config.ts` for URLs/ports, and one documented identity
scheme (`test-oid-e2e-<email>`) referenced by both the seed and the specs (the seed could expose it
through a tiny shared JSON file or an env-provided prefix).

**Effort/risk:** Low.

## P2 - Documentation and deployment

### F18 - Environment/status facts drift between docs

**Evidence:** `AGENTS.md` hardcodes the migration count ("31 scripts"); `README`, `ARCHITECTURE`, and
`SETUP` each restate backend status and commands; `docs/ASP.NET-MIGRATION-PLAN.md` and
`ASP.NET-BACKEND-ARCHITECTURE-AUDIT.md` both carry historical status tables.

**Impact:** Counts and status sentences go stale after every migration or CI milestone.

**Recommended single source:** Remove hard counts from `AGENTS.md` (point to the directory), keep one
current-status owner per topic (the audit for backend architecture, `TEST-COVERAGE-GOAL.md` for coverage),
and mark historical documents as records in their header.

**Effort/risk:** Trivial.

### H19 - Compose/container settings repeat deployment facts

**Evidence:** Backend environment lists in `docker-compose.yml` and `docker-compose.stub.yml`; ports
`3001`/`5432`/`10000` repeated in Compose, Nginx config, Playwright, `dev.bat`, and docs.

**Impact:** Same drift class as F9.

**Recommended single source:** Fold into F9's settings manifest; keep ports in one documented table.

**Effort/risk:** Low.

### F20 - Seed dataset is encoded in two places during migration

**Evidence:** `Tools/GheFixtures/SeedData.cs` and the browser specs assume specific ids
(`GHE-2025-0011`, `Nike SA`, user ids 1-21) while other tests create their own fixtures.

**Impact:** Changing the seed requires reading the specs to find assumptions.

**Recommended single source:** Export named fixture constants from `SeedData` (e.g.
`SeedData.SeededDeclarations.Nike`) and have specs reference stable names rather than literals; keep
self-created fixtures preferred for new tests.

**Effort/risk:** Low-medium.

## Cross-cutting recommendation: cross-language contract tests

The backend and frontend cannot share code directly, but they can share *evidence*. For each vocabulary
in F4-F7 and F12, add one test that reads the authoritative database constraint (or a checked-in JSON
contract) and compares it with the C# constants and the TS union. That converts every "remember to edit
five files" into a failing test.

## Suggested implementation order

1. F3, F16, F18 - trivial, immediate (minutes each).
2. F4-F6 + F12 - domain vocabularies with a cross-language contract test (one focused PR).
3. F1-F2 - design tokens: extend `theme.ts`, then replace component literals (visually verifiable in the browser suite).
4. F8-F9, H19 - settings manifest and deployment-surface validation.
5. F10-F11 - derive catalog/ledger facts instead of restating them.
6. F15 - move all integration tests onto `PostgresFixture`.
7. F7, F13 - decision catalog and API contract typing (largest, do last with the existing tests as the net).
