# Test Coverage Completion Goal

**Status:** Active — backend, frontend, and the two focused Playwright journeys for dynamic approver access and Admin/Normal switching pass; full TLS-dependent Playwright runtime remains outstanding
**Last updated:** 2026-12-15
**Scope:** Browser, frontend unit, backend API/PostgreSQL/Azurite, CI, staging, deployment, accessibility, and operational acceptance.

## Purpose

Close the remaining coverage gaps for implemented GHE Compliance Dashboard
behavior and make release verification repeatable. A passing test count is not
the goal by itself: critical journeys, authorization boundaries, failure paths,
storage lifecycle, and deployment configuration must be exercised at the layer
where a regression would actually occur.

This is the authoritative coverage backlog. The
[frontend remediation plan](FRONTEND-AUDIT-REMEDIATION-PLAN.md) retains dated
implementation evidence and links here for remaining coverage work.

## Current State

### 2026-12-15 — Effective approver and view-mode regression coverage

Implemented coverage for the dynamic capability rules added to the app:

- PostgreSQL identity lookup checks that Salary Managers and the configured HR
  employee code receive effective approver access while their stored role
  remains `teamMember`; unrelated and inactive identities do not gain access.
- Workflow lifecycle checks cover configured HR assignment, cross-organization
  queue visibility and approval only for the assigned HR step, and fail-closed
  submission when the HR account is missing or ambiguously duplicated.
- Unit/API contracts cover the `isApprover` response field and ensure a user
  with effective approver access retains team-member capability.
- An App-level Vitest case exercises a code-based admin switching between the
  Normal and Admin page/navigation sets, including switching back.
- Authorization tests verify that effective approvers can access approval
  screens without a stored approver role, while Admin-only accounts cannot;
  an Admin with approver capability can still approve. Admin routes remain
  available through the separate Admin capability.
- Frontend unit and Playwright coverage check effective-approver navigation
  and keep Admin and Normal view navigation/page switching together.
- E2E admin navigation expectations were updated to exclude Approval Queue;
  the fixture Salary Manager remains stored as `teamMember` to exercise the
  automatic relationship-based capability.
- Playwright seeds Sipho Ndlovu as a code-based Admin while preserving his
  `teamMember` role; the API receives the test-only `E2E_ADMIN_EMPLOYEE_CODES`
  value so the browser journey exercises the same capability flag as the app.

Verification on 2026-12-15:

- .NET Release test assembly build passed with zero compile errors; restore
  reported NU1900 vulnerability-feed warnings because `api.nuget.org` was
  unreachable.
- Backend unit tests passed **147/147**.
- The `UserLookupServiceTests` and `DeclarationLifecycleTests` PostgreSQL
  fixtures passed **34/34** against fresh, uniquely suffixed local databases.
  Teardown removed both temporary databases; the pre-existing fixture database
  names remained untouched.
- Follow-up identity edge checks passed **7/7** against the fresh
  `ghe_dotnet_user_lookup_audit1215x` database, including an active manager
  whose only report is inactive and case-insensitive configured-admin code
  matching. The fixture removed its temporary database during teardown.
- Updated seed identity coverage passed **3/3** against a uniquely suffixed
  database; it verified the added code-based Admin identity link and removed
  the temporary database. The pre-existing `ghe_dotnet_seed_fixture` remained.
- Frontend Vitest passed **329/329** across 33 test files; frontend typecheck
  and production build passed.
- After adding direct authorization coverage, frontend Vitest passed
  **331/331** across 33 test files; typecheck, production build, and quality
  gates passed. The new test caught and fixed a route-guard mismatch that had
  allowed Admin-only identities into approval screens.
- Frontend quality and whole-page coverage gates passed; the browser inventory
  now discovers **79 tests** and checked **236 test interactions** plus **34
  shared-helper interactions**.
- The focused Playwright journeys for the HIS-linked Salary Manager and
  code-based Admin passed **2/2** with retries disabled against a fresh
  `ghe_e2e_authz_20261215_01` PostgreSQL database and isolated Azurite data
  directory. Neither journey contacts HIS or delivers SMTP mail, so they ran
  without importing a certificate into the Windows trust store.
- `git diff --check` passed.

The unit run exposed and fixed a missing `HR_APPROVER_EMPLOYEE_CODE` entry in
`contracts/settings.json` and the uncommented deployment example. It also
exposed stale viewer assertions and MSAL test dependence on `.env.local`; the
tests now match the intended behavior and load the MSAL adapter after stubbing
its environment.

The integration fixtures now accept an optional `TEST_DATABASE_SUFFIX`. When
set, each fixture uses a unique database name and drops that database in
teardown. This allowed the targeted integration run to avoid existing local
test databases. The full Playwright suite remains unrun. Tests that exercise
HIS calls or SMTP delivery require the E2E certificate to be trusted; the two
focused regression journeys above do not. Treat full-suite runtime evidence as
outstanding until that TLS-dependent suite is run in CI or in a trusted local
test environment.

### Latest recorded baseline

- Playwright passed **66/66** against the ASP.NET API and .NET fixture host in
  CI run `47795135916` (recorded 2026-12-07).
- Use live CI output for current results; the detailed counts below are dated
  checkpoints, not guarantees for later revisions.

### Existing browser coverage

- Developer quick login and sign-out.
- Declaration creation, draft save/resume/submit, return, resubmit, approval,
  and rejection.
- Locked profile fields and role-specific navigation.
- Admin API authorization and admin user create/edit/disable/enable/delete.
- Declaration search, date filters, and empty states.
- Approval queue filters, authoritative totals, and refresh after a decision.
- Dashboard/report totals reconcile with API data; protected Excel/PDF exports
  cover filtered, empty, wrong-password, missing-password, and fallback paths.
- Mobile navigation, declaration-card search, partial drafts, and complete
  submit/return/resubmit/approval journeys.
- The reusable whole-page assertion checks the shared shell, identity, exact
  role-specific navigation, and landing screen through the common login helper;
  page contracts also check declaration form sections and controls, list KPIs,
  filters, actions and responsive rows/cards, queue filters/actions, report
  selectors/filters/exports, all dashboard KPIs and insight panels, and admin
  configuration, user, workflow, and approval-option controls.
  Direct shared assertions infer page components from their role and screen
  landmark and fail fast when no component contract is available. Dashboard,
  declaration-list, and approval-queue checks require one coherent loaded,
  loading, or error state, so a generic alert cannot stand in for missing
  loaded-page components. Shared visibility assertions also
  recheck the active whole-page contract, and the page-specific form, decision,
  export, auth, error-recovery, and mobile helpers assert after meaningful UI
  transitions. The current Playwright
  inventory discovers 77 tests across all 13 specs. A recursive source-level
  AST audit covers Playwright `spec` and `test` files under `e2e/` (including
  nested files and supported TS/JS extensions), found a page contract in every
  test, and checked 233 direct test interactions,
  including form entries and keyboard actions, plus 34 shared-helper
  interactions; the static audit found no unchecked action gap. It verifies
  interaction helpers contain a whole-page assertion rather than trusting
  their names, including login and delegated sidebar navigation. It recognizes
  locator, page, keyboard, mouse, and touch actions plus mutating fetch calls
  and DOM/storage writes inside `page.evaluate`; opaque evaluate callbacks also
  require a page check. Negative probes confirmed it rejects an uncovered
  `page.evaluate` POST and a click in an unregistered page-object method.
  `npm run quality` enforces these checks in CI. Frontend typecheck,
  Vitest (325/325), production build, and test discovery pass (77 tests in 13
  specs). On 2026-12-14, the full suite passed **77/77** with retries disabled
  against a fresh isolated PostgreSQL database. It covered desktop, mobile,
  loading/error states, protected exports, and approval journeys. Long serial
  runs exposed intermittent login readiness waits; login now waits for the
  role-specific visible navigation after the document commits, then checks the
  authenticated shell and whole-page contract. A final clean run passed all
  tests, including the concurrent approval race and the mobile workflow.

  SDK 11.0.101 builds the `net10.0` backend and fixtures. The full .NET suite
  passed **360/360** against local PostgreSQL with Azurite enabled and no skips.
  The rerun also fixed two backend test findings: the SMTP TLS test fixture now
  uses a Windows user key container, and the OIDC unreachable-provider test
  signs its token for the dead authority so the test reaches the provider
  availability path. Frontend Vitest passed **325/325**, `npm run quality`
  checked all 77 tests, 233 direct interactions, and 34 shared-helper
  interactions, `npm run typecheck` passed, and `npm run build` produced the
  production frontend. The .NET 10 runtime and transitive
  `Microsoft.Bcl.Cryptography` dependency are both at patched version 10.0.16;
  the refreshed NuGet audit reports no vulnerable packages. These local checks
  do not replace external staging acceptance. Local startup had been blocked
  because migration `0027` was edited after deployment. Its original contents are
  restored with the exact checksum recorded in the configured database; the
  manager-trigger correction now lives in forward migration `0028`. The `0028`
  migration and complete ledger passed on clean PostgreSQL test databases. A
  copy of only the configured database's migration ledger was also migrated in
  a disposable database: the runner accepted all 31 existing entries, applied
  `0028`, and reported 32 complete migrations. The configured
  `ghe_compliance` database was inspected read-only and not modified during
  verification. A separate disposable startup smoke applied all 28 migrations,
  launched the backend, and received HTTP 200 from `/api/health`; its database
  and process were removed afterward.

### Local verification evidence — 2026-12-14

- **Source state:** working tree based on `d27147000199b495a508ed66a42944e51fc8780a`,
  with uncommitted changes. This is local evidence, not a CI run for a finalized
  commit.
- **Environment:** Windows; .NET SDK 11.0.101, .NET 10 runtime 10.0.16, PostgreSQL
  18.6, Azurite 3.38.0, Playwright 1.61.1 with Chromium revision 1228, and the
  .NET fixture host for test OIDC, SMTP capture, and HIS. Docker Desktop's
  Linux daemon and the GitHub CLI were unavailable, so current-worktree Docker
  and GitHub Actions runs could not be started from this environment.
- **Database state:** Playwright used a fresh isolated PostgreSQL database with
  migration and fixture seed. Backend integration tests used a PostgreSQL
  cluster connection with per-fixture disposable databases. The startup
  compatibility check copied only the configured database's migration ledger;
  it did not copy application data.
- **Commands and results:** `npm run quality` (77 tests, 233 direct actions,
  34 helper actions audited), `npm run typecheck`, `npm test` (325/325),
  `npm run build`, `npx playwright test --retries=0` (77/77 on a fresh DB after
  the login readiness fix),
  `dotnet test Tests/Tests.csproj -c Release --no-restore --nologo` (360/360,
  no skips), and `dotnet list Tests/Tests.csproj package --vulnerable
  --include-transitive --no-restore` (no vulnerable packages), plus
  `docker compose --profile schema-migrate --profile attachment-migration
  config --quiet` (configuration valid; the unavailable daemon prevented a
  runtime image smoke test).
- **Environment variable names used:** Playwright `E2E_PG_DATABASE_URL`,
  `E2E_JWKS_URL`, `E2E_EMAIL_CAPTURE_URL`, `E2E_HIS_HOST`, `E2E_HIS_PORT`,
  `E2E_SMTP_PORT`, `E2E_API_PORT`, `E2E_WEB_PORT`, `AZURITE_CONNECTION_STRING`,
  `GHE_E2E_SMTP_CERT`, and `GHE_E2E_SMTP_KEY`; backend
  `TEST_DATABASE_URL`, `AZURITE_CONNECTION_STRING`, and `AZURITE_CONTAINER`.
- **Artifacts and limits:** Playwright HTML report and test results are present
  in the ignored `Enterprise Compliance Platform/playwright-report/` and
  `test-results/` directories. The configured database, PostgreSQL credentials,
  SMTP certificate, and Azurite data were not committed. Current-worktree CI,
  Docker image acceptance, and staging/production evidence remain outstanding.

### Implemented and verified — 2026-11-27 checkpoint

- **P0 gate integrity:** local-auth calls use the shared API client; PostgreSQL
  integration and smoke use separate CI databases; Playwright CI disables
  retries and retains reports/results. Frontend quality, typecheck, unit tests,
  production build, and backend .NET tests/build pass.
- **Phase 1 files/exports:** real-Azurite upload, persisted draft evidence,
  preview/download/delete, validation, rollback, and read-only locking are
  covered. Protected Excel/PDF exports are opened with the correct password and
  rejected with wrong/no passwords, including PDF fallback and protection
  failures.
- **Phase 2 browser breadth:** configuration, organizations, workflows, approval
  options, dashboard/report totals, loading/network/server/timeout/expired
  session states, employee-ID OTP enrollment/recovery, and a complete mobile
  submit/return/resubmit/approve journey are covered.
- **Phase 3 backend regressions:** real blob cleanup, competing workers, retry
  exhaustion, evidence/lifecycle races, cross-organization timeline/report
  isolation, 501-row pagination, and 5,000/5,001 export boundaries are covered.
- **Controlled email worker:** the real worker process is spawned against a
  local HTTP provider to verify delivery, provider-failure retry with a worker
  restart, and dead-lettering after the bounded attempt count. HTTP provider
  failures now retain their SMTP transport error code in the outbox.
- **Verification at that checkpoint:** Playwright **55/55**, frontend Vitest
  **306/306**, the retired Node backend Vitest suite **535/535**, PostgreSQL
  integration **117/117**, and clean smoke **22/22** passed. Current backend
  gates use .NET; the latest browser evidence is 66/66 in CI run
  `47795135916`.

### Remaining external acceptance and accepted local limitations

- Docker CI is configured to build the app/fixture images and smoke-test the
  Nginx-to-API health path. Run evidence for the current workflow revision is
  still required; staging reverse-proxy and static-asset acceptance remains
  environment-dependent.
- Real Entra authorization-code/PKCE, returning login, provider logout, Graph
  consent, and HIS synchronization require a configured staging tenant.
- Live email-provider delivery against the production provider, TLS credential
  handling, and operational dead-letter recovery still require a controlled
  staging mail service. Worker delivery, retry after restart, and bounded
  dead-lettering are covered locally through a real worker process and a local
  HTTP provider; local OTP delivery uses the test capture server.
- Complete screen-reader acceptance remains a manual/staging activity; automated
  keyboard, label, ARIA, focus, and dialog coverage is in place.
- Production telemetry collection, retention, and cleanup alerting require an
  approved collector and operational owner.
- Node/Prisma backend tooling and its dependency audit were retired. Review the
  current `secOps.yml` output for remaining frontend and Python dependency
  findings; historical backend advisories are not current findings.

Use live command output for current counts. The numbers above are the dated
baseline, not permanent guarantees.

## Target Outcomes

1. Every critical user journey has browser coverage through the rendered UI.
2. Security and tenant-isolation rules have negative tests at the API/database
   boundary, not only navigation checks.
3. Attachment upload, persistence, download, deletion, rollback, and cleanup are
   verified against real Azurite and PostgreSQL state.
4. Protected PDF and spreadsheet exports are opened with the correct password
   and rejected with no password or a wrong password.
5. Loading, empty, unauthorized, expired-session, timeout, network-error, and
   server-error states are exercised in the browser.
6. Critical mobile journeys reach the same business outcomes as desktop.
7. CI runs isolated, deterministic database gates and retains release evidence.
8. Staging and production-built acceptance prove the external identity and
   deployment boundaries that local tests cannot simulate.
9. Critical UI actions also verify the whole page remains intact: expected
   navigation items, shell components, and page-specific landmarks are still
   present after each action, alongside the action's business outcome.
10. Every Playwright browser test applies whole-page integrity checks at its
    relevant starting state and after each meaningful UI action. The check
    covers role-specific navigation, shared shell, and the current page state;
    intentional transitions such as loading, dialogs, detail views, errors,
    sign-out, and unauthenticated screens have explicit expected contracts.

## Priorities

- **P0 — Gate integrity:** defects that make a green release result unreliable.
- **P1 — Critical behavior:** data integrity, authorization, files, exports, and
  core user journeys.
- **P2 — Journey depth and resilience:** mobile parity, administration,
  reporting, whole-page integrity checks throughout browser journeys, error
  recovery, and operational behavior.
- **P3 — Assurance:** accessibility, telemetry, evidence retention, and broader
  environment coverage.

P0 and P1 items block release sign-off. P2 and P3 items require explicit
completion or a documented risk acceptance with an owner and target date.

## Completed implementation workstreams (historical plan)

### Phase 0 — Restore trustworthy gates

1. Route local-auth browser calls through the shared API/service boundary or
   update the quality rule through an approved architecture decision. Do not
   silence the finding without resolving the underlying boundary.
2. Give PostgreSQL integration and smoke checks separate disposable databases.
   The smoke database must be empty before migration and seeding.
3. Run frontend quality, typecheck, unit tests, and production build in CI.
4. Run `dotnet test Tests/Tests.csproj -c Release` with the documented
   disposable PostgreSQL settings, then the frontend unit, quality, typecheck,
   build, and Playwright commands from `Enterprise Compliance Platform`.
5. Run Playwright with retries disabled for release evidence and upload the HTML
   report plus failure screenshots/traces.

**Exit criteria:** all P0 commands pass from a clean checkout, database isolation
is explicit, and a failed check cannot be hidden by shared state or retries.

### Phase 1 — Files and protected exports

Add Playwright coverage for:

- Selecting a valid supporting file during declaration creation.
- Saving a draft with evidence and finding the persisted file after reload.
- Downloading and previewing persisted evidence.
- Removing a pending file before submission and deleting attached evidence
  through the supported flow.
- Unsupported type, oversized file, upload failure, and rollback cleanup.
- Read-only evidence behavior after submission.
- Cross-owner, cross-organization, and cross-department download/delete denial.

Add export coverage for:

- Admin report Excel and PDF exports.
- Approval Queue Excel export.
- My Declarations full-list and single-row Excel exports.
- Correct-password open, wrong-password rejection, and no-password rejection.
- PDF image-render success and text-layout fallback.
- Export of filtered/empty result sets and visible error feedback.

**Exit criteria:** browser and API tests agree on file metadata and blob state;
failed uploads leave no orphaned declaration evidence; protected files cannot
be opened without the supplied password.

### Phase 2 — Browser journey breadth and failure states

Add or complete Playwright coverage for:

- Admin configuration validation and threshold changes affecting a subsequent
  declaration.
- Organization, department lookup, workflow-rule, and approval-option CRUD,
  including guarded deletion and validation errors.
- Dashboard status filters and queue badge/list parity after a decision.
- Report filters and totals compared with known API data.
- Mobile declaration submission, review, approval/return/resubmission, dialogs,
  reports, and exports.
- Loading states, server errors, network failures, timeouts, and retry recovery.
- Expired or invalid sessions and direct attempts to reach forbidden screens.
- Employee-ID OTP login, enrollment, reset, invalid/expired OTP, and logout where
  that authentication path is enabled.

**Exit criteria:** each critical desktop and mobile journey has a complete
business outcome, and injected failures produce accessible, recoverable UI
rather than silent success or a blank screen.

### Phase 3 — PostgreSQL, Azurite, and concurrency regressions

Add backend integration coverage for:

- The complete backend suite with real Azurite enabled.
- Attachment cleanup worker deletion of a real blob after file/declaration
  deletion.
- Two workers competing for the same cleanup job and stale-lease recovery.
- Azurite outage/recovery, retry scheduling, and maximum-attempt behavior.
- Upload/evidence deletion racing with declaration submit, admin status change,
  and draft deletion.
- Cross-organization workflow-timeline denial.
- Cross-organization status, counterparty, and high-value report isolation.
- Report pagination beyond the 500-row fetch batch and export row limits.
- The real email worker process delivering through a local HTTP provider,
  retrying after a worker restart, and dead-lettering at the attempt limit.

**Exit criteria:** races leave no post-submission evidence mutation, orphaned
metadata/blob, or cross-organization data leakage; cleanup is idempotent and
bounded under failure.

### Phase 4 — Staging, production, and non-functional acceptance

Complete evidence for:

- Real Entra authorization-code/PKCE login, returning login, provider logout,
  token refresh, unprovisioned-user rejection, and subject mismatch.
- Graph `User.Read` consent and real HIS profile/manager synchronization.
- Production-built browser journeys through Nginx, including SPA assets,
  same-origin `/api` proxying, baked identity configuration, and Azurite access.
- Protected-export sidecars running inside the backend deployment image.
- Live email-provider delivery against the production provider and TLS
  credential handling. The real worker process, retry after restart, and
  bounded dead-lettering are verified locally against a local HTTP provider.
- Keyboard and screen-reader acceptance for the complete declaration, upload,
  dynamic-error, dialog, and mobile flows.
- Client telemetry collector/redaction/retention configuration and cleanup
  failure alerting.

**Exit criteria:** staging and deployment evidence identifies the environment,
configuration, result, and limitations; local throwaway-provider evidence is not
presented as staging proof.

## Coverage Matrix

| Area | Required browser coverage | Required lower-level coverage | Completion evidence |
|---|---|---|---|
| Identity | Login, logout, expired session, unauthorized screen | Issuer/audience/expiry/subject validation, local OTP recovery | Local Playwright plus staging Entra run |
| Declarations | Create, draft, edit, submit, validation, empty/error states | Payload validation, identity locking, stale-write and delete races | Desktop and mobile browser runs plus API regressions |
| Approval workflow | Review, accept, return, reject, resubmit, queue refresh | Organization/department scope, workflow state transitions, concurrency | End-to-end lifecycle and focused PostgreSQL races |
| Attachments | Upload, persist, preview, download, replace, remove, errors | Real Azurite storage, rollback, cleanup outbox, access scope | Browser run with blob and database assertions |
| Exports | Excel/PDF paths, filters, empty/error states | Encryption round-trip and file validation | Files opened/rejected with password tooling |
| Administration | Users, config, organizations, workflows, approval options | CRUD validation, guarded deletion, last-admin policy | Browser CRUD plus API/DB regressions |
| Reports/dashboard | Filters, totals, badge/list parity | Organization isolation, batch/scale boundaries | UI values reconciled with API data |
| Mobile | Critical declaration and approval outcomes | Shared API contracts | Mobile project completion, not desktop skips |
| Accessibility | Full keyboard and assistive-technology journeys | Labels, ARIA, focus, announcements | Browser/manual acceptance record |
| Operations | Failure recovery and retry feedback | Email/storage workers, telemetry, alerting | Local worker-process tests; staging/deployment exercise for telemetry and alerting |

## Verification Commands

Run these from a clean checkout with the documented environment. Release runs
must capture exact output and generated evidence.

### Frontend

```bash
cd "Enterprise Compliance Platform"
npm ci
npm run typecheck
npm run quality
npm test
npm run build
```

### Browser

```powershell
cd "Enterprise Compliance Platform"
npx playwright install chromium
$env:E2E_PG_DATABASE_URL = "postgresql://user:password@localhost:5432/ghe_e2e?schema=public"
$env:AZURITE_CONNECTION_STRING = "<dedicated test Azurite connection string>"
npx playwright test --retries=0
```

Use a dedicated E2E database and Azurite container. Global setup runs the .NET
migration job, seeds PostgreSQL through `Tools/GheFixtures`, and starts the
.NET fixture host (OIDC provider, SMTP inbox, HIS stub).

### Backend and databases

```powershell
dotnet test Tests/Tests.csproj -c Release
```

PostgreSQL integration tests need `TEST_DATABASE_URL` pointing at a disposable
database cluster with CREATEDB rights. For local runs, set a unique
`TEST_DATABASE_SUFFIX` to isolate and automatically clean up each fixture
database. Attachment tests require Azurite on the configured endpoint.

## Evidence Requirements

Every completed phase records:

| Field | Required value |
|---|---|
| Date and commit | UTC date and full commit SHA |
| Environment | OS/runtime, PostgreSQL, Azurite, browser, identity provider |
| Database state | Fresh/upgraded, migration version, seed status |
| Commands | Exact commands and relevant environment variable names, never secret values |
| Result | Pass/fail counts and any skipped or retried tests |
| Artifacts | Playwright report, failure screenshots/traces, logs, protected-file verification |
| Limitations | External services not exercised and accepted risks |

Generated reports and credentials must not be committed. Store release evidence
in the approved CI artifact location or release record.

## Test Design Rules

- Prefer self-contained fixtures with unique names/emails/counterparties.
- Do not mutate shared seeded declarations in new tests.
- Assert business outcomes and persisted state, not only headings or visibility.
- Every Playwright browser test must assert whole-page integrity at its initial
  state and after each meaningful UI action: signed-in header and identity,
  exact role-specific navigation items, usable main content, and
  page-specific components. Unauthenticated and signed-out tests must assert
  their expected shell and navigation absence. Keep intentional loading,
  empty, modal, detail, and error states explicit in each screen's contract.
  Track rollout by spec and test until none remain uncovered.
- Use accessible roles, labels, and public UI contracts for locators.
- Release evidence uses `--retries=0`; retries may assist local diagnosis but do
  not prove stability.
- A skipped critical test is incomplete unless the skip names an external
  blocker, owner, and follow-up.
- Do not add tests solely to increase a percentage or raw count.

## Definition of Done

This goal is complete when:

1. All P0 and P1 workstreams pass in clean, isolated environments.
2. Critical desktop and mobile journeys have complete browser outcomes.
3. Attachment and export tests use real storage and file verification.
4. Authorization, race, and organization-isolation regressions pass.
5. Frontend quality, typecheck, unit tests, build, backend tests, PostgreSQL
   integration/smoke, and Playwright gates are green in CI.
6. Staging identity and production-built acceptance evidence is recorded.
7. Remaining P2/P3 limitations have explicit risk acceptance, owners, and dates.
8. This document, the codebase audit, and the frontend remediation plan agree on
   current status and remaining externally blocked work.
9. Critical browser journeys apply whole-page integrity assertions at key
   checkpoints, so missing navigation, shell items, or page components are
   caught while actions execute.
10. Every Playwright browser test has whole-page integrity assertions at the
    start and throughout meaningful actions, with no uncovered tests in the
    Playwright inventory.

## Next Move

1. Run the Docker stub stack and production-built Nginx browser acceptance when
   Docker Desktop is available.
2. Schedule staging Entra/Graph/HIS, live email-provider/TLS delivery, and manual
   screen-reader acceptance with the release owner.
3. Approve a telemetry collector/retention policy and cleanup alert routing.
4. Run the full CI workflow for the finalized changes and retain its reports,
   commit SHA, migration version, environment, and dated results in the release
   record.
5. Attach staging and manual acceptance records for identity, Graph/HIS,
   production email/TLS, accessibility, telemetry, and operations.
