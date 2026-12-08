# Security & Hardening — Audit Fix Log

The finding tables below are historical records from the Node-to-ASP.NET
transition. Current controls live in `Backend/`, `Backend/Database/`, and the
React SPA; use the sections below and current source/tests for today's state.

Authentication is now OpenID Connect/Entra-based. The numbered findings below
are historical remediation records; current authentication behavior is defined
by `docs/IDENTITY-CONTRACT.md`, not by the retired password/JWT examples in
older finding descriptions.

The application has been hardened across authentication, workflow authorization, file access, organization isolation, reporting access, and notification delivery. This document records the principal controls; run the current test suites before release.

---

## CRITICAL Fixes (7)

| # | Finding | File | Fix |
|---|---------|------|-----|
| 1 | Static `/uploads` directory exposed unauthenticated | `NodejsBackend/src/index.ts` | Removed static `/uploads` middleware; all file access now requires authentication via `GET /api/files/:id` |
| 2 | TOCTOU race in `POST /api/workflows/approve` | `NodejsBackend/src/routes/workflows.ts` | Read-check-write moved inside single Prisma `$transaction` |
| 3 | 4 async route handlers unhandled | `NodejsBackend/src/routes/admin/workflows.ts` | All 4 handlers wrapped with `asyncHandler` |
| 4 | `viewFile()` has no try/catch or `response.ok` check | `Enterprise Compliance Platform/src/app/pages/DeclarationDetailView.tsx` | Added try/catch + `response.ok` validation |
| 5 | `handleSaveEdit`/`handleDelete` no try/catch | `Enterprise Compliance Platform/src/app/pages/admin/AdminApprovalOptions.tsx` | Both handlers wrapped with try/catch |
| 6 | File upload allows orphan files (no `declarationId`) | `NodejsBackend/src/routes/files.ts` | `declarationId` now required; returns 400 without it |
| 7 | Error messages leak internals via `err.message` | `NodejsBackend/src/routes/workflows.ts`, `NodejsBackend/src/routes/files.ts` | Replaced with safe generic messages |

## HIGH Fixes (8)

| # | Finding | File | Fix |
|---|---------|------|-----|
| 8 | Report endpoints lack role guards | `NodejsBackend/src/routes/reports.ts` | All 6 report endpoints + `/stats` now use `authorize("admin", "approver")` |
| 9 | `GET /api/users/:id` access required explicit policy | `NodejsBackend/src/routes/users.ts` | Available to authenticated users; required for managers and executives to resolve user names |
| 10 | Approve endpoint doesn't verify user role | `NodejsBackend/src/routes/workflows.ts` | Now requires `approver` or `admin` role |
| 11 | `Counterparty` casing mismatch (frontend↔backend) | `Enterprise Compliance Platform/src/types/declaration.ts` + all consumers | Renamed to `counterparty` (lowercase) consistently |
| 12 | `err.message` leaked to client — approvals | `NodejsBackend/src/routes/workflows.ts` catch block | Sanitized to generic messages |
| 13 | Multer/file errors leak internals | `NodejsBackend/src/routes/files.ts` | Sanitized error messages |
| 14 | Retired preset-user route was previously exposed | `NodejsBackend/src/routes/auth.ts` | Route removed; unknown requests do not reveal development identities |
| 15 | Line-manager declaration visibility was not department-scoped | `NodejsBackend/src/routes/declarations.ts` | Department scoping applies to users with position `Line Manager`; HR users retain global visibility |

## MEDIUM Fixes (15)

| # | Finding | File | Fix |
|---|---------|------|-----|
| 16 | N+1 in `GET /api/workflows/pending` | `NodejsBackend/src/routes/workflows.ts` | Batched declaration lookup |
| 17 | N+1 in `createWorkflowSteps` | `NodejsBackend/src/services/workflowService.ts` | Batched line-manager user lookup |
| 18 | N+1 in `getSLABreakdown` | `NodejsBackend/src/services/reports.ts` | Batched workflow instance lookup via `findMany` + Map |
| 19 | `/stats` unpaginated `findMany` | `NodejsBackend/src/routes/declarations.ts` | Queries parallelized via `Promise.all` |
| 20 | `DELETE /api/declarations/:id` sequential deletes | `NodejsBackend/src/routes/declarations.ts` | Parallelized with `Promise.all` |
| 21 | `fetchConfig()` silently swallows errors | `Enterprise Compliance Platform/src/app/pages/NewDeclarationScreen.tsx` | Error now logged to console |
| 22 | `fetchCurrentUser()` has no timeout | `Enterprise Compliance Platform/src/app/auth/UserContext.tsx` | 8s timeout via `Promise.race` |
| 23 | `httpClient` returns `null` on 204 | `Enterprise Compliance Platform/src/services/httpClient.ts` | Returns `undefined` instead |
| 24 | `AdminDashboard` missing loading state | `Enterprise Compliance Platform/src/app/pages/admin/AdminDashboard.tsx` | Loading spinner + error banner added |
| 25 | `ApprovalQueue` empty state missing | `Enterprise Compliance Platform/src/app/pages/ApprovalQueue.tsx` | Empty state messages for mobile + desktop |
| 26 | `AdminApprovalOptions` no error handling | `Enterprise Compliance Platform/src/app/pages/admin/AdminApprovalOptions.tsx` | try/catch added to save/delete handlers |
| 27 | `DeclarationDetailView` no error handling for file fetch | `Enterprise Compliance Platform/src/app/pages/DeclarationDetailView.tsx` | try/catch + `response.ok` check |
| 28 | `NewDeclarationScreen` `fetchConfig`/`fetchUserById` silent failures | `Enterprise Compliance Platform/src/app/pages/NewDeclarationScreen.tsx` | Error logging added |
| 29 | Sequential independent DB queries in `/stats` | `NodejsBackend/src/routes/declarations.ts` | Parallelized with `Promise.all` |
| 30 | Department scoping rules needed to distinguish line managers from global approvers | `NodejsBackend/src/routes/declarations.ts` + `workflows.ts` | Line managers are scoped by department; pending workflow assignments remain user-scoped |

## LOW Fixes (4)

| # | Finding | File | Fix |
|---|---------|------|-----|
| 31 | Missing DB indexes for common query fields | `NodejsBackend/prisma/schema.prisma` | Added indexes on `employeeId`, `status`, `department`, `approverId`, `position`, `lineManager`, `counterparty`, `declarationId` |
| 32 | Dead function `hasApprovedPredecessors` | `NodejsBackend/src/routes/workflows.ts` | Removed |
| 33 | `useWorkflowApproval.ts` had backend Express code prepended | `Enterprise Compliance Platform/src/app/hooks/useWorkflowApproval.ts` | Cleaned up; restored proper React imports with correct relative paths |
| 34 | Import path bugs in test files for `APPROVAL_OPTIONS`/`DECISION_LABELS` | `Enterprise Compliance Platform/src/__tests__/approval-workflow.test.tsx` | Fixed to import from correct path (`../config/theme`) |

---

## Current security posture

- Token storage: the SPA keeps provider tokens only in the MSAL-managed
  `sessionStorage` cache (`cacheLocation: "sessionStorage"` in
  `src/app/auth/msal.ts`); components never read token storage directly and
  no raw token is persisted to `localStorage` (pinned by
  `auth-edge-cases.test.ts`). Sign-out clears the injected session key in
  dev and calls provider logout otherwise. A move to `HttpOnly` cookies
  remains available if a deployment threat model requires it, but the
  current posture is session-scoped storage with no long-lived browser
  credential.
- Interactive API docs: OpenAPI is mapped only in ASP.NET Development; it is
  not exposed in Production (`Backend/Program.cs`).
- Demo/test data: the deterministic seed and throwaway identity provider live
  in `Tools/GheFixtures`. Keep them on isolated development/test databases;
  they are not production provisioning tools.
- Database changes: only the explicit ASP.NET `--migrate` job applies schema
  changes. The API runtime should not receive DDL credentials.
- Demo login: there is no quick-login, demo-user selector, preset
  password, or development fallback in the production UI; provider sign-in is
  the production identity flow. Development-only test personas are provided
  by the guarded fixture tooling and are not a production login path.
- Document protection scope (confirmed): generated report PDFs and
  explicitly exported spreadsheets are password-protected with a
  downloader-set per-export password (POST body only, passed to the
  encryption helper via environment, never stored; failures never produce
  an unprotected copy). Uploaded supporting documents download
  unprotected by recorded decision — password-protecting arbitrary
  uploaded formats would require conversion/repackaging that alters file
  fidelity and needs separate stakeholder approval.

## Historical audit hardening (2026-10-08)

The following findings were recorded against the former Node implementation.
They are retained as migration history; use the current ASP.NET source and
tests to verify today's implementation:

- Request throttling was missing despite the installed dependency:
  `express-rate-limit` now guards all routes globally with stricter
  per-minute budgets on `/api/auth/*`, `/api/files/*`, and
  `/api/reports/*` (env-tunable via `RATE_LIMIT_*`; keyed on socket IP,
  no proxy trust).
- The unfiltered SLA report served global averages to org-scoped callers:
  migration `0011_sla_org_scope` adds `organizationId` to
  `v_workflow_step_sla` and the endpoint scopes like every other report.
- `POST /api/workflows/approve` had no organization check: a mis-assigned
  cross-org step is now refused with 403.
- Evidence could be changed during review: only owners/admins may delete; for
  linked files, every actor (including admins) is blocked while the declaration
  is Pending, Escalated, Approved, or Declined. Deletion is allowed in Draft or
  Returned, and the action is recorded in the declaration audit trail. Orphaned
  uploads remain admin-managed.
- Org-less non-HR callers could fetch any user's record: global callers are
  now limited to self, except global approvers (HR function).
- Custom approval-option values silently approved steps: the engine mapping
  is exhaustive and unmapped decisions return 400; option identifiers are
  schema-validated.
- Deleting routing-critical workflow rules (or emptying their steps) bricked
  submission: rules 1/2 and referenced rules cannot be deleted, empty step
  arrays are rejected.
- Declaration delete was non-atomic: all child deletes now run in one
  `$transaction`.
- Paginated list double-applied `offset` (empty pages past page 1): DB
  `take`/`skip` is the single pagination mechanism; the in-memory slice
  remains only for the search-filtered path.
- Ownerless declarations crashed submit with a 500: clear 400s guard submit
  and workflow rebuild.
- Expired/challenged MSAL sessions bricked the SPA: silent-acquisition
  `InteractionRequired` now restarts interactive sign-in via redirect.
- Same-name users conflated in "My" lists: ownership matches on numeric id
  only.
- TLS verification was disabled in Docker builds and local development
  startup (`NODE_TLS_REJECT_UNAUTHORIZED=0`, `npm_config_strict_ssl`):
  removed. Dead `bcryptjs` (frontend) and dead `JWT_SECRET` (compose)
  removed.
- `seed-if-empty` treated "zero users" as empty: now requires zero users,
  organizations, and declarations.
- Test harness diverged from production (open CORS, 50 MB body limit): the
  test app mirrors production middleware; CORS tests assert reflection for
  allowed origins and absence otherwise.
- Previously untested surfaces now pinned: rate-limit 429 behavior on the
  production wiring, seed-emptiness predicate (partial-wipe cases),
  notification outbox enqueue (disabled/no-op paths, placeholder rendering,
  failures never throw), sign-out e2e (landing returns, session token cleared),
  `LandingScreen`, MSAL redirect recovery, and
  org-scoped SLA assertions at the DB gate.

## Notification and reporting controls

- Notification templates are admin-only and validated as a complete five-event configuration.
- Notifications resolve recipients from the database and enqueue through the PostgreSQL email procedure. External delivery is disabled unless `EMAIL_DELIVERY_ENABLED=true` and SMTP is configured. SMTP delivery must not be enabled with TLS verification disabled.
- SMTP credentials are supplied at runtime and must be stored in a deployment secret store. Logs omit recipient addresses, message content, and credentials; retry errors are reduced to provider error codes.
- Email enqueue/delivery failures do not undo workflow decisions. Failed rows remain in the outbox for inspection; SMTP delivery is at-least-once.
- Reports require admin or approver authorization and apply organization isolation.
- High-value reports use `value >= highValueThreshold` and inclusive date filters.

## Verification status

See [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md) for dated verification
evidence and current release acceptance. The older Prisma/esbuild guidance has
been retired with the Node backend.
