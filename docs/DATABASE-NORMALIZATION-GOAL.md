# Database Normalization and Reporting Goal

**Current status (2026-12-08):** the PostgreSQL-only schema, normalized
relationships, migration ownership, and reporting model are implemented in the
ASP.NET backend. This file is a historical design/verification record; its
older Prisma-era worklists are not current executable tasks. The live schema
source is `Backend/Database/Migrations/*.sql`; see [SCHEMA.md](SCHEMA.md) and
[TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md) for current state and gates.

## Purpose

Move the GHE Compliance Dashboard to a PostgreSQL-first relational model with
database-enforced relationships, stable reporting views, and a codebase that
can be changed without repeating a broad compatibility migration.

This is the authoritative design and completion plan. Resolved audit history is
summarized rather than repeated as separate review narratives.

## Historical baseline and design decisions

PostgreSQL is the only provider for development, CI, and production. The
versioned migration chain is:

```text
0000_baseline → 0001_normalization → 0002_rule_fk
→ 0003_counterparty_unique → 0004_monthly_eventdate
→ 0005_phase5_retirement → 0006_numeric_keys
→ 0007_step_identity → 0008_department_id_only
→ 0009_domain_checks → 0010_auth_cutover
→ 0011_sla_org_scope → 0012_financial_precision_integrity
→ 0012_restore_user_line_manager → 0013_user_active
→ 0013_user_manager_fk_only → 0014_identity_link_audit
→ 0014_user_email_normalized_unique
```

`0010_auth_cutover` completes the OpenID cutover at the schema level: it
drops `User.passwordHash` and adds the provider identity link
(`providerSubject`, globally unique so account mismatch fails closed, plus
indexed `providerIssuer`). Authentication resolves by issuer and immutable
subject; the audited identity-link workflow is defined in
`docs/IDENTITY-CONTRACT.md`. Migrations 0013/0014 add local account
suspension and identity-link audit history.

`0014_user_email_normalized_unique` adds a fail-fast preflight and a unique
index on `lower(btrim(User.email))`, so direct database and import writes
follow the same global case/space-insensitive email uniqueness policy as API
writes.

Internal primary and foreign keys use PostgreSQL `BIGINT` identity values.
`Declaration.id` remains the public `GHE-YYYY-NNNNNN` text reference and
`Declaration.declarationPk` is the numeric key used by normalized children.

The active source of truth is:

- organization, department, team, and user relationships through numeric FKs;
- `DeclarationSnapshot` for immutable declarer context;
- `DeclarationDetail` for transaction details;
- `eventDate` and `submittedAt` for typed dates/timestamps;
- `Counterparty` and `CounterpartyContact` for counterparty data;
- `DeclarationFile` and `UploadedFile` for files;
- `WorkflowRuleStep` and `WorkflowInstanceStep` for workflow state;
- migration-owned reporting views for dashboard/report projections.

SQLite, production `db push`, Docker provider rewriting, workflow JSON
fallbacks, and legacy declaration storage are retired from the target design.

## Target Outcomes

1. No internal UUID/CUID/text primary keys remain where numeric keys are required.
2. Every FK has the same PostgreSQL type as its referenced key.
3. No retired table, JSON workflow column, duplicate file FK, or legacy
   declaration storage column remains in the active schema.
4. Public declaration references remain stable and human-readable.
5. Reporting views provide shared read models while API authorization and
   organization scoping remain in the application.
6. A clean database can migrate, seed, start, exercise the main flows, and
   verify relational integrity without compatibility setup.

## Ownership Decisions

- `Declaration.id` is the public business identifier; `declarationPk` is the
  internal relational key.
- `SystemConfig` remains the configuration source; `OrganizationSetting` is
  retired.
- `User.role` remains the authorization source; `AppRole` and `UserRole` are
  retired unless a future role redesign is separately approved.
- Workflow-critical domains are database-enforced by `0009_domain_checks`:
  declaration status/type and workflow step status/role. Priority,
  relationship, direction, and Yes/No-style detail fields remain validated
  strings by decision.
- `DeclarationSnapshot` is immutable after capture.
- `User.departmentId` is the sole department source of truth. The legacy
  `User.department` text column was removed in `0008_department_id_only`;
  API and UI display values are derived from the related `Department`
  record.
- `User.managerId` is the only persisted manager relationship. `lineManager`
  is derived for API display, and declaration snapshots retain the manager
  name as historical evidence; migration `0013_user_manager_fk_only` removes
  the duplicated user text column.
- Workflow step rows are authoritative; JSON workflow fallback is unsupported.
- `DeclarationFile` is the only declaration/file association.

## Single-Source-of-Truth Rules

The application must preserve the following rules as the normalized model
evolves:

1. Store every mutable fact once, in its canonical table. A relation is not a
   reason to duplicate its descriptive fields on dependent records.
2. Preserve historical facts only in explicit immutable snapshot/audit tables,
   never in silently duplicated mutable columns.
3. Treat API payloads as DTO projections of the domain model, not an alternate
   persistence model. Route handlers validate, authorize, and map; they do not
   own duplicate business state.
4. Keep aggregate reads, writes, transactions, and DTO transformations in
   typed service/repository mappers. Do not scatter database-shape and ID
   conversions through routes or React components.
5. Use migration-owned reporting views as the shared dashboard/report read
   model. API code supplies authorization, organization scoping, and request
   validation; it must not recreate view logic per endpoint.
6. Use versioned migrations as the only schema-change mechanism. Seeds create
   non-production data and must not become schema or production-data tooling.
7. Add tests that prove one authoritative write path for each aggregate and
   that derived API fields agree with their canonical relations.
8. Every temporary compatibility field needs an owner, consumer inventory,
   purpose, removal condition, and target removal migration. Compatibility
   fields without all five are not permitted.

## Additional Audit Gaps

The normalized table names and foreign keys are not sufficient by themselves;
the following invariants must also be resolved:

- **Organization consistency:** a user's `organizationId` can currently differ
  from the organization reached through `departmentId` or `teamId`. The same
  risk exists for declarations, declarers, counterparties, workflow rules, and
  approvers. Enforce tenant ownership with composite foreign keys, database
  checks where practical, or one documented service-level invariant with
  negative tests. Organization scoping must not depend only on route filters.
- **Workflow identity duplication:** `WorkflowInstanceStep.declarationPk`
  duplicates `WorkflowInstance.declarationPk`. Remove the duplicate or enforce
  a composite relationship proving that both values identify the same
  declaration. A child row must not have two independently writable parents.
- **Workflow projections:** declaration status and current approver are
  derived from workflow state but are also stored on `Declaration`. Define
  whether they are canonical workflow facts or deliberately maintained cache
  columns. If retained, require one transaction-owned update path and tests
  that detect divergence.
- **Historical workflow values:** step `role`, `label`, `assigneeName`, and
  `decidedByName` may be valid immutable execution snapshots, but this must be
  documented and protected from later master-data edits. Otherwise derive them
  from the rule/user relations.
- **Domain integrity:** `type`, `status`, `priority`, relationship, direction,
  workflow step status, and roles are largely strings. Decide which are stable
  reference data and create domain tables/foreign keys or PostgreSQL checks.
  Application validation alone is not sufficient for every writer.
- **File lifecycle:** `UploadedFile.link` is optional while the documentation
  says orphan files are rejected. Choose one policy: require a declaration
  link, or explicitly support unattached temporary uploads with ownership,
  expiry, and cleanup rules.
- **Delete semantics:** verify that `SET NULL`, `CASCADE`, and `RESTRICT`
  match retention and audit requirements. In particular, deletion of a user,
  department, organization, declaration, or file must not silently destroy
  legally relevant history.
- **Date/value constraints:** define UTC behavior, allowed date ranges,
  numeric precision, non-negative values, and valid status transitions in the
  database or a clearly owned domain service.

## Target Logical Model

```text
Organization
  └─ Department
      └─ Team
          └─ User (managerId -> User.id)

Declaration (public id + numeric declarationPk)
  ├─ DeclarationSnapshot
  ├─ DeclarationDetail
  ├─ DeclarationFile ── UploadedFile
  └─ WorkflowInstance
      └─ WorkflowInstanceStep

WorkflowRule
  └─ WorkflowRuleStep

Counterparty
  └─ CounterpartyContact
```

All ownership, nullability, uniqueness, indexes, and `ON DELETE` rules must be
defined in Prisma and PostgreSQL migrations.

## Identifier and Foreign-Key Strategy

Use `BIGINT GENERATED BY DEFAULT AS IDENTITY` for internal entity keys:

`Organization`, `User`, `WorkflowRule`, `Department`, `Team`, `Counterparty`,
`CounterpartyContact`, `DeclarationSnapshot`, `DeclarationDetail`,
`DeclarationFile`, `UploadedFile`, `WorkflowInstance`, `WorkflowRuleStep`, and
`WorkflowInstanceStep`.

Use `INTEGER` only for bounded values such as step order and priority. Keep the
public declaration reference as text. Do not convert it into an integer.

Every dependent FK must also be `BIGINT`, including organization, manager,
department, team, declarer, current approver, counterparty, declaration child,
workflow, assignee, decision-maker, and file relationships. Mixed relationships
such as `TEXT → BIGINT` are not acceptable.

The numeric cutover uses deterministic mappings and rejects unmapped non-null
references. Legacy IDs are migration inputs only; no permanent legacy-ID
columns, compatibility lookups, or conversion paths are retained.

## Reporting Views

Migration-owned views cover status summary, monthly declarations, type
breakdown, current workflow step, workflow SLA, counterparty concentration, and
high-value declarations. View SQL uses canonical normalized columns and typed
dates. Reporting repositories provide typed results; routes retain
authorization, validation, and organization scoping.

## Completed Implementation

- Added versioned PostgreSQL migrations through `0010_auth_cutover`.
- Added normalized organization, user, declaration, workflow, file, and
  counterparty structures with enforced FKs.
- Proved workflow step/instance declaration identity with a composite FK.
- Removed the duplicated `User.department` text column.
- Enforced workflow-critical domain values with database CHECKs.
- Removed legacy declaration columns, workflow JSON columns, generic dropdowns,
  static reporting tables, retired reference tables, and duplicate file FK.
- Converted internal PKs/FKs to `BIGINT` and preserved the public declaration ID.
- Updated backend routes/services, JWTs, seeds, fixtures, frontend mappings,
  reporting, Swagger, deployment, and architecture documentation.
- Added PostgreSQL integration and clean-database smoke-test commands.
- Added deterministic identity-sequence handling for seeded numeric IDs.

## Verification status (reproduced 2026-10-02; re-verified 2026-10-06 and 2026-10-08)

- Backend: 445/445 tests across 26 files, run locally against embedded
  PostgreSQL (migrations `0000`–`0011` applied via `prisma migrate deploy`
  in suite setup). New since 2026-10-06: rate-limit behavior tests,
  seed-emptiness predicate tests, notification webhook tests, plus the
  audit-fix regression tests (SLA/approve/file/user org scoping,
  approval-option validation, fail-closed decisions, rule-delete guards,
  pagination, ownerless-submit rejection).
- Frontend: 270/270 tests across 23 files, plus `tsc --noEmit` and the
  production Vite build, all clean (new: `msal-refresh.test.ts` for
  interaction-required recovery, `LandingScreen` and
  `AdminDropdownOptions` suites, same-name isolation test; explicit 15s
  budgets on the two heaviest renders against parallel-load timeouts).
- PostgreSQL integration (`pg:test`): 69/69 checks pass locally against a
  scratch embedded PostgreSQL used as the dedicated database (verified
  2026-10-06 and 2026-10-08, incl. migration `0011_sla_org_scope` deploy
  and org-scoped SLA assertions).
- Clean-database smoke (`pg:smoke`): 20/20 checks pass locally against a
  scratch embedded PostgreSQL used as the empty database (verified
  2026-10-06 and 2026-10-08 against the production `dist/` build).
- Production-bundle scan (2026-10-06): `dist/assets/*.js` contains zero
  occurrences of `e2e.auth.token`, `VITE_DEMO_MODE`, `preset-user`,
  `/api/auth/login`, or quick-login markers.
- New coverage since the last audit: profile-locking (Phase 1), queue
  contract (Phase 2), dialogs/download (Phases 3/6), lookup-scope negatives,
  production posture + seed guard (Phase 7), counterparty cross-org
  isolation, audit-fix regression tests (Phase 7 hardening). Historical
  note: `pg:test` was red until the 2026-10-02 run because the user-delete
  assertion's `await p.user.delete(...)` was embedded in a comment and never
  executed; the delete is restored and the SET-NULL + snapshot-history
  checks now genuinely run.

## Full Codebase Migration Requirements

### Backend

- Routes handle authorization, validation, and DTO serialization only.
- Repositories/services own normalized aggregate queries and transactions.
- Separate boundaries exist for declarations, workflows, identity, files, and
  reporting.
- Required child writes occur inside the parent transaction.
- Prisma `any` escape hatches are removed from schema-sensitive queries. The
  audit still finds broad `as any` usage in routes, reporting, seeds, and
  tests; each remaining occurrence must be classified as test transport code,
  untyped external input, or a real schema-typing gap.
- All BigInt/number/string conversion is centralized in `services/ids.ts`.

### Frontend and API

- Transport DTOs are separate from Prisma/database models and form state.
- Public declaration references remain strings; internal numeric IDs are handled
  consistently at the API boundary.
- Workflow pages consume step rows, not serialized JSON.
- Dropdowns consume explicit department/domain endpoints.
- Static trend/type-breakdown assumptions are removed.

### Seeds, tests, and CI

- Seeds, smoke fixtures, integration fixtures, and test setup use shared typed
  factories.
- PostgreSQL is the normal test provider; tests must not pass because SQLite is
  more permissive.
- Each migration has assertions for row counts, FK type equality, orphan
  references, unique keys, indexes, delete behavior, and view results.
- CI runs backend tests, PostgreSQL integration, clean-database smoke tests,
  frontend typecheck, frontend tests, and frontend build.

## Release verification implementation plan

The normalization implementation is code-complete, but its release gate must
be made reproducible:

- Configure CI PostgreSQL services and expose dedicated
  `TEST_PG_DATABASE_URL` and `SMOKE_PG_DATABASE_URL` variables.
- Run migration deployment, backend tests, backend build, `pg:test`, and
  `pg:smoke` serially where generated Prisma artifacts are shared.
- Run the supported upgrade path from the previous development baseline and
  record migration version, schema hash, row-count checks, and command output.
- Add or finish browser acceptance checks for declaration/workflow state,
  organization isolation, file lifecycle, and protected exports.
- Record staging OIDC evidence separately; local embedded-JWKS tests do not
  prove real Entra configuration correctness.
- Reconcile stale docs and fixtures so password-login, SQLite, and pre-
  `0010_auth_cutover` instructions cannot be mistaken for supported workflows.

## Audit Findings and Cleanup Plan

Already removed from the active schema:

- `Dropdowns`, `ComplianceTrendPoint`, `TypeBreakdownItem`;
- `OrganizationSetting`, `AppRole`, `UserRole`, and `Ref*` lookup copies;
- legacy declaration text/detail/file columns;
- workflow JSON columns;
- `UploadedFile.declarationId`.

The following items remain after the current audit:

### High priority

- Backend tests reproduce locally via embedded PostgreSQL (433/433 on
  2026-10-08, including the 12 document-protection tests). The earlier
  Windows `initdb` failure was stale state (a held `postgres` process /
  existing temp data dir); the documented setup works once those are
  cleared. Keep the dedicated `TEST_PG_DATABASE_URL` path for CI and
  cluttered hosts.
- Resolve the Windows Prisma engine-lock failure observed during `npm run
  build` (`EPERM` while replacing `query_engine-windows.dll.node`). Confirm
  that the documented build/test workflow works with no stale Node/Prisma
  process holding the generated engine.
- Completed 2026-10-06: zero `as any` occurrences remain in runtime
  routes/services/middleware (the single match is a code comment in
  `workflowService.ts` describing an explicit narrowing; query-param casts
  like `as string | undefined` are narrow boundary adapters, and remaining
  `as` uses live in tests/seeds/fixtures as transport code).
- Completed: removed `User.department` in `0008_department_id_only`; API/UI
  display values derive from `User.departmentId → Department.name`.
- Completed: global counterparty naming policy is explicit — the unique
  constraint on `(name, organizationId)` enforces scoped uniqueness while
  PostgreSQL permits repeated global `NULL`-org names. Migration 0022 removes
  the redundant partial index retained from the original scoped-uniqueness
  cutover.
- Narrowed: organization consistency has a tested admin-user manager invariant
  and route-level organization scoping. Composite cross-table tenant constraints
  remain future work; lookup-endpoint scoping is tracked in the frontend
  remediation plan.
- Completed: `WorkflowInstanceStep.declarationPk` is constrained by the
  composite FK in `0007_step_identity`; it cannot disagree with its instance.
- Completed: `Declaration.status` and `currentApproverUserId` are documented as
  transaction-maintained workflow caches, with regression tests for
  no-divergence and guarded admin override reconvergence.
- Completed: uploaded-file orphan policy is join-only; creation requires the
  `DeclarationFile` row and pg checks assert zero orphans.
- Completed: user-delete integration assertions are active; deletion nulls
  declaration links while preserving snapshot history.
- Remove local credential drift from tracked configuration. `.env` must be
  untracked while keeping a local working copy; use ignored local secrets and a
  consistent `.env.example`/Docker/test setup.

### Medium priority

- Completed: stale deployment guidance is marked resolved/struck; workflow
  steps are relational rows and nothing parses step JSON.
- Completed: architecture and schema documentation describe the normalized
  contract, department links, and tenant-boundary behavior.
- Completed: declaration forms use the caller-scoped department endpoint; the
  obsolete admin editor and frontend fetch/update wrappers were removed. The
  backend keeps its admin-only read compatibility route and returns `410 Gone`
  for writes to the retired generic endpoint.
- Keep seed/migration legacy workflow JSON parsing explicitly separated from
  runtime fallbacks; CI excludes seed/tests/e2e boundaries by design.
- Completed for workflow-critical domains: `0009_domain_checks` plus negative
  pg checks. Priority, relationship, direction, and Yes/No-style fields remain
  validated strings by decision.
- Tenant-boundary, delete-retention, duplicate-identity, and file-lifecycle
  coverage is substantially present; add lookup cross-organization negatives as
  lookup scoping lands.
- Completed 2026-10-06: cross-organization negatives now cover
  declaration/declarer spoofing, counterparty name isolation (same name in
  two orgs resolves to distinct rows; declarations link only to their own
  org's row), lookups, files, users, and the admin-user manager invariant.
  Workflow rules are admin-only (`authorize("admin")`), so their tenant
  boundary is the admin role itself (covered by authorization tests).
- Completed: regression tests prove `Declaration.status` and
  `currentApproverUserId` track workflow step state, including guarded admin
  override reconvergence.
- Completed: CI forbids retired workflow-JSON references in active code.

### Low priority

- Remove migration-era diagnostics only after the clean PostgreSQL gates are
  reproducible in both CI and the supported local setup.
- Completed organically: shared resolvers/factories now cover departments
  (`resolveDepartmentId`), typed seed declarations, declaration relations, and
  API test payload helpers.
- Completed: `mediumValueThreshold` is documented as permanent read-only API
  compatibility in `workflowService.ts`.

Do not delete migration history. Old migrations remain necessary for databases
that have applied them; cleanup applies to the current schema, runtime code,
seeds, fixtures, documentation, and deployment paths.

## Future Schema-Change Process

For every future schema change:

1. Define ownership and the final source of truth before editing code.
2. Update Prisma schema, migration SQL, repository/service types, DTOs, seeds,
   fixtures, reporting views, and documentation together.
3. Add migration assertions and API/workflow/reporting regression tests.
4. Run the clean PostgreSQL migration and smoke sequence from both CI and the
   supported developer setup, recording exact command output.
5. Search for retired field/table names, `as any` schema escape hatches, direct
   route-level aggregation, and stale API/documentation terminology.
6. Review FK nullability, exact parent/child types, indexes, uniqueness,
   identity sequences, organization consistency, and delete behavior.
7. Test empty and populated databases, including seed order and sequence
   behavior after explicit IDs.
8. For every temporary field, record its owner, consumer inventory, purpose,
   removal condition, and target removal migration.
9. Verify duplicate relationship paths cannot disagree, especially workflow
   instance/declaration identity and declaration/workflow status.
10. Only then remove obsolete code or schema objects.

## Completion Criteria

The goal is complete when a clean PostgreSQL database migrates and seeds
successfully in CI and the supported local setup, all backend/frontend checks
pass, the main API workflows pass, reporting views return expected scoped
results, all PK/FK types are verified, organization boundaries and delete
semantics are enforced, duplicate relationship paths cannot disagree, retired
concepts and `User.department` are absent from active code and current
documentation, the remaining `as any` uses are justified, `departmentId` and
`managerId` are the only authoritative hierarchy relationships, and
maintainers can add a schema change through one documented
migration/test/repository process.
# Completion plan

This section is the executable close-out plan for the normalization work. A task is not complete merely because the Prisma schema or migration exists; it must be migrated on a clean PostgreSQL database, exercised through the API, and verified against the application read models.

## Exit criteria

1. `prisma migrate deploy` succeeds on an empty PostgreSQL database and on a database containing the supported development seed.
2. Every primary key and foreign key has the documented type and matching referenced type.
3. Retired tables, columns, text internal identifiers, and compatibility write paths are absent or explicitly documented as read-only snapshots.
4. Organization, department, team, user, declaration, workflow, and file relationships reject cross-organization or orphaned writes.
5. Workflow status, current approver, and step status remain consistent after submit, approve, reject, return, and resubmit operations.
6. File lifecycle behavior is defined and tested for upload, replacement, declaration deletion, and missing/orphaned records.
7. Backend tests, frontend tests, type checks, build, `pg:test`, and `pg:smoke` pass from a clean checkout.
8. The database assertions are run in CI, not only from a developer workstation.

## Ordered work to completion

### A. Freeze the contract

- Treat this document, `SCHEMA.md`, and `IDENTITY-CONTRACT.md` as the current contract.
- Record the intended owner and removal decision for every compatibility field.
- Decide whether declaration employee data is an immutable historical snapshot; if yes, document the snapshot boundary and prohibit treating it as the current employee profile.
- Decide and document status-transition rules, deletion/retention rules, and file orphan handling.

### B. Add database-level verification

- Add a PostgreSQL assertion script that checks primary-key types, foreign-key types, required constraints, unique constraints, retired objects, and forbidden text internal identifiers.
- Add negative tests for cross-organization department/team/user/workflow references.
- Add tests for workflow transition invariants and `currentApproverUserId` projection.
- Add tests for file ownership, orphan prevention, and deletion behavior.
- Run the assertions after migration deployment in `pg:test` and `pg:smoke`.

### C. Validate application write paths

- Search every Prisma write and confirm each mutable fact has one authoritative write path.
- Ensure APIs accept DTOs and do not become alternate persistence models.
- Keep historical values only in explicit snapshot tables.
- Remove or make read-only any legacy fields that duplicate department, team, manager, or organization data.
- Replace unjustified `as any` database access with typed Prisma models or narrow boundary adapters.

### D. Prove clean-start and upgrade behavior

- Recreate an empty PostgreSQL database and run migrations, seed, backend tests, smoke tests, and frontend tests.
- Run the supported upgrade path from the last development baseline and verify row counts and relationships.
- Record command output, migration version, schema hash, and date in this document.
- Resolve the Windows Prisma engine-lock issue or document a deterministic cleanup/retry procedure.

### E. Close documentation and maintenance debt

- Remove stale references to retired tables and fields from code, Swagger, fixtures, scripts, and docs.
- Keep migration SQL as the only schema-change mechanism.
- Update this document only after the verification gates pass; distinguish implemented, automated-test verified, browser verified, and production verified.
