# GHE Backend Migration: Node.js to ASP.NET

**Status:** Active planning; implementation not started  
**Last reviewed:** 2026-12-02  
**Scope:** Replace `NodejsBackend` with the ASP.NET service in `Backend`, preserving the React API contract and documented security and domain behavior.  
**Working rule:** Node.js source, PostgreSQL schema/migrations, frontend API client, and current tests define existing behavior. The Potions and Pixels repository is a reference for ASP.NET conventions only.

This plan is intended to evolve with implementation. Record decisions and evidence in the decision log at the end. Do not infer that an item is complete from a design proposal; implementation and verification evidence are required.

## 1. Current understanding

### Verified repository facts

- `NodejsBackend/src/index.ts` is the Express composition root. It configures Helmet, request context/logging, CORS, request limits, rate limits, routes, health response, and error handling.
- Route modules cover auth/profile, users, declarations, workflows, files, reports, and admin dashboard/users/config/workflows. Routes perform validation and invoke Prisma/business logic.
- `NodejsBackend/src/services/` contains workflow, report, audit, access, identity provisioning, staff sync, attachment storage/cleanup, notification/outbox, export, normalization, ID conversion, and related responsibilities.
- Prisma is configured for PostgreSQL only. The schema uses internal numeric keys; `Declaration.id` remains the public GHE text reference. Monetary data uses `Decimal(19,2)`. The migration chain includes domain constraints, auth changes, workflow identity, exact money, audit history, outboxes, and attachment storage references.
- Authentication uses provider-issued bearer tokens and OIDC/JWKS validation. Local role data remains an application authorization source. Access decisions can depend on organization, department, manager, assignment, and ownership.
- File bytes are stored in Azurite; PostgreSQL holds metadata and durable cleanup work. Email delivery and attachment cleanup use persistent outboxes/retry workers. HIS profile sync is another configured integration.
- `Backend` currently has the ASP.NET Core .NET 10 starter API, OpenAPI in development, a weather endpoint, and a multi-stage Dockerfile. It has no GHE domain code, persistence, or authentication yet.
- The Potions and Pixels example is an MVC/Razor application using EF Core, SQL Server, ASP.NET Identity, configured options, and a typed `HttpClient`. It is not an API/security template for GHE: its database and identity assumptions differ.
- The example's `Program.cs` demonstrates dependency registration and middleware order; `ApplicationDbContext` plus `IEntityTypeConfiguration<T>` demonstrates EF mapping; `BrevoOptions`/`AddHttpClient` demonstrates typed outbound client configuration. Its controller directly queries EF and performs checkout domain work, which is not the boundary to copy for GHE's concurrent, audited workflows.
- The example also exposes patterns that should not be carried over blindly: Identity cookie/local-password auth and startup identity seeding conflict with GHE's provider-issued JWT model and production seed guards; its checked-in settings include a SQL connection configuration with certificate trust bypass; its email adapter places the external response body in an exception. The GHE target should keep secrets out of source, validate options at startup, and return/log opaque provider failures.
- Root `docker-compose.yml` currently builds `NodejsBackend`; frontend and operational docs also assume the Node service. Cutover therefore includes infrastructure and documentation, not only C# implementation.
- Existing audit and test documentation records numerous authorization, transaction, validation, operational, and failure-mode regressions. These must be treated as migration requirements where still applicable.

### Assumptions pending confirmation

- Keep all existing API routes and JSON behavior compatible through initial cutover.
- Use ASP.NET Core Web API and PostgreSQL. EF Core is a likely persistence choice, but schema migration ownership is unresolved.
- Keep Node running as a behavioral reference until ASP.NET parity is demonstrated.
- Preserve Entra/JWKS as production authentication. Whether to port development local stub auth is undecided.
- Preserve separate worker deployment capability for email and cleanup if operationally useful; the exact hosting topology is undecided.

## 2. Migration work plan

### Phase 0 — Contract, inventory, and baseline

1. Enumerate all public endpoints, methods, query/body contracts, response bodies, status codes, error behavior, and authentication/role policy. Sources: `NodejsBackend/src/routes/**`, `docs/API.md`, Swagger setup, and `Enterprise Compliance Platform/src/services/api.ts` plus its mappers/types.
2. For every operation, trace route → validation → authorization/scope → service → database transaction/integration → response mapping.
3. Inventory Prisma models, migration-only indexes/checks/triggers/views, raw SQL, decimal boundaries, and delete behavior. Compare to live PostgreSQL catalogs where an environment is available.
4. Build a parity matrix of existing tests and scenarios, including authorization-denial cases, races, outbox retries, and failure paths.
5. Record baseline API snapshots and representative database/report/workflow outputs.

**Exit evidence:** reviewed endpoint matrix, schema feature matrix, mapped test cases, and identified unknowns. No target implementation assumed complete at this phase.

#### Endpoint inventory captured 2026-12-02

The following list is derived from Express route declarations and cross-checked against the frontend API client and current API documentation. A fresh scan on 2026-12-02 counted 58 route/method declarations in 10 route modules. This inventory is not itself a full request/response/status-code contract; Phase 0 remains in progress until every route has a reviewed contract and authorization/scope rule.

| Route group | Current endpoints | Frontend/API note |
|---|---|---|
| Auth | `POST /api/auth/local/start`, `/local/forgot-password`, `/local/forgot-password/verify`, `/local/verify`, `/local/enroll`; `GET /api/auth/me` | Local auth functions are actively represented in the frontend API client; do not assume they are disposable until the auth mode decision is made. |
| Declarations | `GET /api/declarations/stats`, `GET/POST /api/declarations`, `GET /api/declarations/:id`, `GET /api/declarations/:id/audit`, `PUT /api/declarations/:id`, `DELETE /api/declarations/:id`, `PATCH /api/declarations/:id/submit`, `PATCH /api/declarations/:id/status` | Frontend maps declaration responses at `src/services/api.ts`; `id` is a public string reference while related numeric ids cross JSON as numbers. |
| Workflows | `GET /api/workflows/pending`, `/queue`, `/instances/:declarationId`; `POST /api/workflows/approve` | Queue items and total are returned together after scoping/actionable-step resolution. |
| Files | `POST /api/files/upload`, `GET /api/files/:id`, `DELETE /api/files/:id` | Upload is multipart with `file` and `declarationId`; upload cap is 10 MiB with extension/MIME allow-list in the current route. |
| Reports | `POST /api/reports/protect-document`; `GET /api/reports/counterparty-concentration`, `/status-breakdown`, `/sla`, `/high-value`, `/list`, `/export` | Protect-document accepts in-memory PDF/XLSX plus a password; report/export routes are role- and date-range-limited. |
| User lookups | `GET /api/users/managers`, `/departments`, `/organizations`, `/:id` | Organization filters are query inputs but must be scoped/validated against the caller’s permission. |
| Admin dashboard | `GET /api/admin/dashboard` | Admin-only aggregate. |
| Admin users | `GET/POST /api/admin/users`, `GET/PUT/DELETE /api/admin/users/:id`, `POST /api/admin/users/:id/identity-link` | Admin-only; includes access-preserving role/status/deletion rules. |
| Admin workflows | `GET/POST /api/admin/workflows/rules`, `PUT/DELETE /api/admin/workflows/rules/:id` | Admin-only rule and step configuration. |
| Admin config | `GET /api/admin/config/public`, `/`, `/dropdowns`, `/approval-options`, `/organizations`, `/organizations/:id`; `PUT /api/admin/config`, `/dropdowns`, `/approval-options/:id`, `/organizations/:id`; `POST /api/admin/config/approval-options`, `/organizations`; `DELETE /api/admin/config/approval-options/:id`, `/organizations/:id` | Public config is still authenticated; the dropdown write route is retired with HTTP 410. Preserve that behavior if the frontend/API contract still requires it. |

Phase 0 contract extraction status (coverage status is not implementation status):

| Module | Current plan evidence | Still needed before this module is contract-baselined |
|---|---|---|
| Auth and identity/lookups | Route bodies, major auth/scope behavior, identity resolution, local-auth gating, and lookup DTO summaries are mapped. | Complete per-case status/error fixtures and explicit review of all local-auth flows against the current auth-mode decision. |
| Declarations | Lifecycle, transaction/security invariants, response field map, and role-dependent workflow-step masking are mapped. | Golden JSON fixtures for nulls/derived snapshots/relation fallbacks, plus exhaustive request validation/error cases. |
| Workflows | Queue, timeline access, approval decisions, rule guards, and notification transaction behavior are mapped. | Compare every response field/status/error against frontend interfaces and representative test fixtures. |
| Files and reports | Upload/download/delete scope, Azurite cleanup, report scoping/limits, frontend consumers, export and document-protection behavior are mapped. | Capture golden report rows/totals, spreadsheet columns, response headers, and edge/failure status fixtures; determine whether frontend-unreferenced endpoints have external consumers. |
| Admin users/config/workflows | Primary route schemas, user/org/config DTOs, config constraints, role/access rules, concurrency guards, and approval-option response mismatch are mapped. | Add golden request/response/error fixtures for all mutations; review edge parsing, concurrent conflict outcomes, and consumers of identity-link/admin-only APIs. |
| Host, integrations, workers, and database | Middleware/security boundary, Graph/HIS flow, outboxes, PostgreSQL constructs and migration concerns are mapped. | Build config matrix, worker failure/retry fixtures, database object parity inventory, and deployment/cutover contract. |

**Inventory note:** this is 58 declared route/method combinations when each `router.get/post/put/patch/delete` declaration in `src/routes/**/*.ts` is counted separately. It does not count health, fallback, or middleware-generated responses. The contract tables below capture verified behavior for the listed route families; Phase 0 is still open for a method-by-method fixture matrix covering every response/status/error edge and consumer, not because all route details are undocumented.

**Frontend contract evidence:** `Enterprise Compliance Platform/src/services/api.ts` contains wrappers for local auth, declaration list/detail/create/edit/submit/status/audit, uploads, dashboard, users, config, admin dashboard, workflow rules/queue/instance/approval, reports, approval options, and organizations. Its `mapDeclaration` and `toApiDeclaration` functions are explicit compatibility boundaries. Continue checking `src/types/declaration.ts`, `src/services/httpClient.ts`, route tests, and page usages for auth token behavior, exact error semantics, and optional fields.

#### Identity and lookup contract details captured 2026-12-02

| Endpoint | Authentication and authorization | Contract and important behavior |
|---|---|---|
| `GET /api/auth/me` | Authenticated bearer token; uses `authenticateAndSyncStaff` rather than plain authentication. | Returns the locally provisioned user: numeric `id`, name/email/role, team member number, department, position, display `lineManager`, `managerId`, nullable `organizationId`, staff branch/employment fields, profile sync timestamp, and termination date. `lineManager` is display compatibility data derived from linked manager first, then an upstream display fallback. Missing local row is 404. |
| `GET /api/users/managers?organizationId=` | Any authenticated user. Admin can explicitly query an organization; non-admin is limited to their own organization (or global managers for a global user). Invalid ID is 400; cross-org request is 403. | Returns sorted manager rows with numeric `id`, name, email, position, department, and nullable organization ID. A global manager may be visible across orgs. |
| `GET /api/users/departments?organizationId=` | Any authenticated user. Non-admin cannot enumerate another org; a global non-admin gets an empty list when no org is available. | Returns a sorted string array from Department master rows. With no filter, an admin can query all departments. Invalid organization ID is 400. |
| `GET /api/users/organizations` | Any authenticated user. Admin receives all; scoped caller receives own organization only; global non-admin gets `[]`. | Returns `{ id, name, shortCode }`, with numeric JSON IDs. |
| `GET /api/users/:id` | Any authenticated user; admin sees all, user sees self, scoped user sees same-org and global directory rows, global approver retains cross-org directory visibility, global team member is restricted to self. | Invalid/missing target is 404; disallowed scope is 403. Response includes numeric ID, name, email, role, team member number, department, position, display line manager, and nullable org ID. This endpoint returns PII, so its role/scope conditions are material. |
| `POST /api/auth/local/start` | Local auth must be explicitly enabled; IP rate limit 10 attempts/15 minutes. | Body accepts `employeeCode` and optional `password`; employee code is trimmed and bounded. HIS profile provisioning/eligibility occurs before OTP. Success returns 202 with `challengeId`, expiry, masked email hint. Invalid credentials return 401; temporary HIS/config failures return 503; disabled route returns 404. |
| `POST /api/auth/local/forgot-password` | Local auth enabled; same start rate limit. | Body accepts employee code. Always returns 202 with a generic eligibility message and challenge ID to reduce account enumeration. Eligible users receive OTP email. |
| `POST /api/auth/local/verify` | Local auth enabled; verify rate limit 10/15 minutes. | Body `{ challengeId, code }`; challenge expires, has attempt cap, is consumed on success. Returns access token or enrollment-required token. Invalid/expired challenge is 401. |
| `POST /api/auth/local/enroll` | Local auth enabled; verify rate limit. | Body `{ enrollmentToken, newPassword }`; validates password, consumed OTP challenge, enabled/active account; returns access token. Invalid token is 401. |
| `POST /api/auth/local/forgot-password/verify` | Local auth enabled; verify rate limit. | Body `{ challengeId, code, newPassword }`; reset challenge purpose, expiry, attempt cap and consumption are checked; success returns access token. Password policy is 12–128 chars; invalid challenge is 401, invalid password 400. |

**Verified auth boundary:** `middleware/auth.ts` validates RS256, issuer, audience, required time/subject claims, allowed client ID, and required delegated scope; then resolves the immutable provider subject and configured issuer to an active local account. Email and role claims are not used as the authority for local permissions. An unprovisioned/disabled/mismatched identity is denied; JWKS/provider outages are distinguished as service unavailable. The `/me` route may sync staff and passes the Graph token from `X-Microsoft-Graph-Token` only to the staff profile synchronization flow. Development local tokens are additive and production local auth is rejected at startup.

**Local authentication decision boundary:** the five `/api/auth/local/*` routes implement a real employee-code/password + email OTP/enrollment/recovery flow, but they are gated by `LOCAL_AUTH_ENABLED`; the backend throws during startup if that flag is true with `NODE_ENV=production`. The frontend hides that UI unless `VITE_ENABLE_LOCAL_AUTH=true`. Production Compose does not enable the backend flag and the frontend local-auth build flag defaults false. This is distinct from the test JWKS provider/quick-login path, which is enabled only in the explicit stub/dummy-user build. Recommendation: do not add local password, local JWT signing, or password-reset endpoints to the production ASP.NET API. For development/E2E, prefer an isolated OIDC/JWKS provider so tests exercise the same bearer validation path; retain employee local-auth routes only if an explicit nonproduction operational use case is confirmed. Keep existing local-auth tables/data intact during initial migration until any live rows and retention needs are checked; removing runtime support does not authorize dropping data.

**Migration-history clarification:** `0026_remove_local_phone_auth` drops only `User.phoneNumber`. It does not remove the current employee-code/password/OTP routes, `localAuthEnabled`/password fields, or the `LocalAuthChallenge` and `LocalAuthEvent` models; those remain present in the checked-in source/schema. Do not infer that local authentication was already retired from the migration name.

**Verification sources inspected:** `src/routes/auth.ts`, `src/routes/users.ts`, `src/middleware/auth.ts`, `src/config/env.ts`, `src/services/staffProfileSync.ts`, `src/services/identityProvisioning.ts`, `docs/IDENTITY-CONTRACT.md`, backend auth/organization/local-recovery tests, frontend API wrappers, and frontend organization/auth screen tests. This table captures route behavior but does not replace endpoint-by-endpoint DTO/schema extraction for the remaining modules.

#### Declaration contract and transaction requirements captured 2026-12-02

| Endpoint | Verified behavior and contract details |
|---|---|
| `GET /api/declarations` | Authenticated. Optional `status`, `search`, `limit`, `offset`; limit is capped at 100 and default is 100, offset is nonnegative. Invalid status is ignored. Search is trimmed/bounded and matches public ID, declarer snapshot name, counterparty, or description. Organization scope is applied; team members see their own rows; line-manager approvers are department-scoped. Returns mapped declaration array ordered by submitted timestamp descending. |
| `GET /api/declarations/stats` | Admin/approver only, and organization-scoped when caller has an org. Returns `{kpis, complianceTrend, typeBreakdown}`. Uses reporting views when available and falls back to PostgreSQL aggregates; numeric driver values are explicitly converted for JSON. |
| `POST /api/declarations` | Authenticated. Validates type, amount (finite, nonnegative, max two decimal places), required declaration/snapshot fields, bounded description, and numeric ID inputs. Owner and permitted organization are derived/checked server-side; maximum configured amount is enforced. Client cannot set status; new row is Draft. Priority is recomputed from configured thresholds even if client sends a valid but incorrect priority label. Declaration rows, related snapshot/detail/counterparty links, and audit write are created transactionally. Success is 201 with mapped declaration. |
| `GET /api/declarations/:id` | Authenticated. Public GHE reference lookup; team-member ownership, organization, and line-manager department checks apply. Admin/approver see full workflow rows; other roles receive workflow fields with sensitive assignee/decider identity fields removed. Returns mapped declaration plus workflowSteps. |
| `GET /api/declarations/:id/audit` | Authenticated and scope-checked like declaration reads. Events are ordered oldest first. Admin can retrieve retained history by public ID after a declaration row was deleted; other users get 404 if row is gone. Response includes event ID/action/changed fields/old and new values/actor IDs and names/timestamp. Audit rows intentionally survive declaration deletion. |
| `PUT /api/declarations/:id` | Authenticated; only Draft or Returned and owner (or admin), same-org, and department scope. Body is partial declaration schema; value/priority changes recalculate priority and amount is capped. Non-admin cannot move org. A row lock rechecks status/owner/org/department after waiting; stale content returns 409. Related data and audit update transactionally. |
| `DELETE /api/declarations/:id` | Authenticated; only owner/admin may delete a Draft within scope. The transaction row-locks and rechecks. Database child deletion is atomic; audit history is retained; attachment blob cleanup is performed/enqueued after DB commit so blob failure does not undo DB deletion. Legacy storage migration condition can return 503. Success returns `{message:"Declaration deleted"}`. |
| `PATCH /api/declarations/:id/submit` | Authenticated; owner/admin, scope, Draft-or-Returned state, and linked owner required. Workflow assignments are prepared, then row-locked state is rechecked; stale update returns 409. Status/current approver/workflow steps/audit and notification enqueue are coordinated transactionally. Success returns mapped declaration. |
| `PATCH /api/declarations/:id/status` | Admin only; body status must be one of Draft, Pending, Approved, Declined, Escalated, Returned. Row lock plus transaction validates workflow consistency before update and records audit. Pending requires actionable pending step; Draft cannot erase workflow history; Returned cannot bypass pending approval; Approved/Declined require workflow evidence and no pending step. Invalid transitions are 400. |

**Migration implications:** implement declaration DTO validation separately from EF entities; keep public reference and numeric internal key distinct; retain snapshot behavior and audit rows; derive owner, org permissions, and priority on the server. Ensure row locks use PostgreSQL semantics and transaction scopes include all related rows/outbox writes that the source treats atomically. Avoid treating a controller-level pre-read as sufficient authorization because the Node implementation rechecks mutable state after locking.

**Verification evidence inspected:** `routes/declarations.ts` create schema, list scoping, masking and lifecycle handlers; `services/declarationAccess.ts`, `declarationAudit.ts`, `declarationPriority.ts`, and `normalization.ts`; declaration, priority, and evidence-race tests. The field-level response map is captured below. It still needs golden serialized fixtures and complete request/error cases before endpoint implementation.

#### Declaration response DTO contract captured 2026-12-02

The shared `declarationResponse` mapper returns these fields (response fields are not identical to the persisted entity):

| Field | JSON shape/source rule |
|---|---|
| `id` | Public string GHE reference. |
| `employee`, `teamMemberNumber`, `position`, `department`, `lineManager` | Prefer immutable declaration snapshot values; fall back to current declarer profile only for defined fields. `lineManager` has no current-manager fallback in declaration response; snapshot text is historical. |
| `employeeId`, `approverId`, `organizationId` | JSON number or null; convert PostgreSQL `BIGINT` safely at boundary. `employeeId` is local declarer user ID, not employee code. |
| `company`, `team` | Organization/team display names, nullable. |
| `type`, `counterparty`, `status`, `priority` | Strings; counterparty uses normalized linked row, empty string if absent. |
| `value` | JSON number converted from PostgreSQL Decimal after validation enforces cents/maximum bounds. |
| `submitted`, `date` | ISO calendar date strings from submitted/event timestamps. |
| `approver` | Current approver display name or empty string. |
| `description`, `relationship`, `receivedGiven`, `from`, `contactPerson`, `biddingProcess`, `occasion`, `instances`, `publicOfficial` | Strings with empty-string defaults when optional normalized detail row/value is absent. |
| `contractNegotiation`, `substantiation` | String or null. |
| `files` | Array of `{id:number,name,size,type,url,uploadedAt}`; URL is authenticated API path `/api/files/{id}`, never a public blob URL. |

The React `mapDeclaration` consumes the declaration fields above but deliberately drops backend-only `uploadedAt` on each file and any extra response keys. `GET /api/declarations/:id` adds `workflowSteps`; admin/approver receive full assignee/decider details, while other roles receive a reduced shape without assignee ID/name or decider ID/name. The standalone workflow timeline has its own fuller step contract, including `skipped`, which is absent from the simpler frontend `WorkflowStep` union; ASP.NET should use distinct DTOs rather than forcing both contexts into one restrictive type.

**Important parity risk:** returning current user profile values instead of snapshot values would rewrite historical display identity after an employee transfer. Also, converting decimal/bigint to strings would break the current API client’s number fields. Response fixtures should cover missing relations/null values, soft-deleted workflow target users, declaration files, and restricted workflow step detail.

#### Workflow and rule-management contracts captured 2026-12-02

| Endpoint | Verified behavior and contract details |
|---|---|
| `GET /api/workflows/pending` | Authenticated. Returns only the current user’s actionable pending assigned steps; organization filter allows same-org and global declarations for scoped users. Paging defaults to 100, caps at 100, and uses `limit`/`offset`. Response is the queue item array. |
| `GET /api/workflows/queue` | Same query and scope as `/pending`, but returns `{items,total}` from the same actionable-step rules. Both records and total are filtered in PostgreSQL before page materialization, so badge and list totals match. |
| `GET /api/workflows/instances/:declarationId` | Authenticated; returns 404 for missing declaration or instance. Scoped caller is denied cross-org before step rows load. Only admin, declaration owner, or a workflow assignee may read the timeline. Response `{declarationId,steps}`; each step includes order/role/assignee/name/label/status/decision/approvedAt/notes/decidedAt/decider fields (nullable IDs use JSON numbers). |
| `POST /api/workflows/approve` | Authenticated, then transactionally requires approver/admin, same org (unless admin), existing workflow, a pending step assigned to the caller, actionable order, and no self-approval. Body requires `{declarationId,decision}` with optional notes. Decision values come from ApprovalOption rows; legacy defaults are used only when no configured values exist, and every accepted value still needs an explicit decision→step-status mapping (fail closed). Notes are XSS-stripped. A conditional pending-row claim returns 409 to a competing decision. Step, declaration status/current approver, audit, and notification outbox enqueue are kept in one transaction. Response includes `declarationId`, `newStatus`, `currentStep`, and `workflowSteps`. |
| `GET /api/admin/workflows/rules` | Admin only. Returns rules ordered by priority with relational step rows ordered by step order; each object has numeric `id`, name, condition, priority, and `{order,role,label}` steps. |
| `POST /api/admin/workflows/rules` | Admin only. Requires name, condition, integer priority, and at least one step. Step role limited to `lineManager` or `hr`; creates rule and steps in one transaction; duplicate name is 409; success 201. |
| `PUT /api/admin/workflows/rules/:id` | Admin only; partial update. Duplicate changed name is 409. If steps change, additions/removals of roles are blocked when a same-rule or conservatively untracked workflow has pending steps for that role. Rule and step writes are transactional. |
| `DELETE /api/admin/workflows/rules/:id` | Admin only. 404 when missing; routing rules IDs 1 and 2 cannot be deleted; referenced rules cannot be deleted; query errors must fail closed. Rule step rows cascade with rule deletion. Success returns a message object. |

**Verified workflow behavior:** workflow state and definitions live in relational step rows; no JSON fallback is present. Submission currently resolves rule 1 for value below high threshold, rule 2 at/above high threshold; medium threshold remains stored/API-compatible but does not route. A line-manager step resolves through the authoritative `User.managerId` link. HR assignment uses organization/global fallback precedence. Missing/self-assignee steps are marked skipped. Approval options are configurable but invalid or unmapped choices never default to approval. Admin approval is not a general override: the admin must be the assigned pending step assignee. Return/decline/approval statuses and current approver are updated transactionally. Notifications are deduplicated and enqueued with the decision transaction.

**Frontend contract comparison completed:** `WorkflowRule` contains `id/name/condition/priority/steps`, matching rule-list responses; the admin UI refetches after create/update/delete and does not depend on mutation response bodies. Queue mapping consumes `{items,total}` and maps declaration DTOs; `/pending` remains a separate array shape. Timeline uses a distinct `{declarationId,steps}` contract and its hook widens status to accept `skipped`. The approval endpoint returns HTTP 200 JSON `{declarationId,newStatus,currentStep,workflowSteps}`. The frontend type declares only optional `status/newStatus`, and the hook consumes `newStatus` then refetches the timeline; its comment suggesting a 204 does not match the current route. The ASP.NET port should preserve the current 200 body for first-cutover parity unless the frontend contract is deliberately changed.

**Routing decision requiring product confirmation:** the admin screen describes conditional routing and displays each rule's condition, but `workflowService.determineRuleId` currently ignores rule `condition` and `priority`; it chooses fixed rule ID 1 below `highValueThreshold`, rule ID 2 at/above it. The screen creates a default `condition: "gift"` rule and edits names; it does not currently expose condition/step editing. Proposed first cutover: preserve the verified two-tier threshold behavior and rule guards. A generic condition evaluator would be a behavior change, not a mechanical port, and needs explicit rule semantics, migration/data review, and workflow tests.

**Migration implications:** keep queue filtering/count logic consistent and database-side; do not resolve a rule again during approval; enforce ordered steps, assigned-user authority, self-approval prevention, and row-lock/conditional claim against races. Use a durable outbox and stable dedupe key in the same transaction. A target design that allows all admins to approve any step would be a behavior/security change and requires an explicit decision.

**Verification evidence inspected:** `routes/workflows.ts`, `routes/admin/workflows.ts`, `services/workflowService.ts`, workflow integration/regression/path/E2E tests, admin workflow tests, `src/types/declaration.ts`, frontend workflow API wrappers, `AdminWorkflows.tsx`, and `useWorkflowApproval`. Response shapes were compared; representative golden JSON/status fixtures remain part of Phase 0 parity work.

#### File and report contracts captured 2026-12-02

| Endpoint | Verified behavior and contract details |
|---|---|
| `POST /api/files/upload` | Authenticated multipart form fields `file` and `declarationId`; max 10 MiB, extension and declared MIME allow-list. The current filter does not inspect file signatures, so the supplied MIME/extension pair is not proof of file content. Declaration must exist; caller must be owner (or admin), within org/line-manager department scope, and declaration Draft/Returned. Blob is uploaded to Azurite, then metadata + declaration-file link + audit commit atomically after the declaration is row-locked and policy/state rechecked. If DB write fails, blob is deleted or cleanup is durably enqueued. Returns 201 with numeric `id`, `name`, `size`, MIME `type`, API download `url`, and upload timestamp. Unsupported/no file/missing declaration/state errors are 400; oversize is 413; access failures 403. |
| `GET /api/files/:id` | Authenticated. Admin can read all; otherwise file must have a declaration join, caller must pass org and line-manager department scope, and be owner or any workflow assignee. Missing/orphan non-admin is denied. Only valid opaque Azurite references are read; legacy local-file reference returns 404 with migration guidance. Bytes return with stored MIME and sanitized RFC 5987 attachment filename headers. |
| `DELETE /api/files/:id` | Authenticated; one transaction resolves file/declaration, row-locks declaration, rechecks org/department/owner and Draft/Returned state. Only owner or admin may delete; reviewers cannot delete evidence. Cleanup outbox enqueue, audit write, join deletion, and metadata deletion are atomic. Actual blob removal is asynchronous/retryable. Legacy path returns 503. |
| `POST /api/reports/protect-document` | Any authenticated user may protect an explicitly exported file. In-memory upload limited to one file/10 MiB. Requires an 8–128 character password; accepts only PDF/XLSX by magic bytes, regardless of filename/MIME. Password is sent in POST body, not stored/logged/argv; helper gets it via environment. Temporary inputs/outputs have random names, restrictive mode, and cleanup in `finally`. Missing tooling returns 503; invalid file 415; validation 400; encryption failure 502. Failure never falls back to returning the unprotected input. |
| Report `GET` endpoints | `GET /counterparty-concentration`, `/status-breakdown`, `/sla`, `/high-value`, `/list`, `/export`; all require admin or approver and validate optional ISO date/timestamp bounds and order. All filtered report queries apply org scope for org-scoped callers; department/status/date filters use event date and declaration snapshot/status. Invalid status becomes a no-match filter rather than an unfiltered report. |
| `GET /api/reports/list` | Optional search, limit (default 100, range 1–500), offset (nonnegative). Search is capped at 100 chars and searches public ID/declarer. Ordered newest submission first; response is a row array with id, employee, department, type, counterparty, value, event date, submitted date, and status. |
| `GET /api/reports/export` | Same report scoping/filter semantics. Reads at most 5001 rows and rejects >5000 with 413. Returns XLSX with deterministic safe filename, declaration rows and filter metadata; export generation is bounded. |

**Verified storage/worker details:** blob names are random 32-character hex strings behind `azurite:` references; only this format is accepted for application blob reads/deletes. Containers are private-by-default (no public access is set by app code). Cleanup jobs are claimed using PostgreSQL `FOR UPDATE SKIP LOCKED`, worker leases, stale-lock recovery, bounded exponential retry, and five automatic attempts; exhausted jobs remain in PostgreSQL for reconciliation. This gives multi-worker safety and operational recovery semantics that must be retained.

**Frontend contract comparison completed:** `uploadDeclarationFile` consumes the upload JSON DTO; file downloads use authenticated blob fetches with the API URL. No frontend `DELETE /api/files/:id` wrapper or call site was found in the current `Enterprise Compliance Platform/src` tree, although the route remains part of the Node API and its tests. The frontend report service calls status, SLA, counterparty, high-value, and list endpoints; high-value data is grouped by employee in Node and the client supports either grouped rows or source declaration rows. The admin reports page builds its XLSX/PDF locally, then sends those bytes to `POST /api/reports/protect-document` for mandatory protection. No frontend call to `GET /api/reports/export` was found. Keep both backend endpoints during the port unless API-consumer inventory confirms they can be retired; absence of a local frontend reference does not prove absence of external clients.

**Security decision:** the Node file upload filter checks extension and browser-supplied MIME only; it does not check magic bytes/content signatures. In ASP.NET, keep the current allow-list and bounds, and add content signature validation where formats permit. This may reject spoofed files previously accepted, which is an intentional security hardening with a compatibility impact to capture in release notes and tests. Never trust submitted MIME for content handling; keep download disposition as attachment and avoid inline execution.

**Report implementation details:** summary views are preferred for supported unfiltered aggregates; filtered or unavailable-view paths use database queries/batched processing. SLA, counterparty, and high-value work uses a batch size of 500. The XLSX export has a hard 5,000-declaration cap. Password protection uses the Python helper and pinned libraries in `requirements.txt`; replacing this with a .NET library is a possible simplification, but must preserve encryption compatibility, supported file types, no-unprotected-fallback behavior, temp-file handling, and test round trips.

**Verified security hardening item:** `services/documentProtection.ts` includes captured stderr/error text in its 502 exception, and `routes/reports.ts` returns `err.message` in the JSON error body. A Python/library failure may therefore expose implementation details or paths. The ASP.NET endpoint should return a stable opaque 502 error and log only a sanitized failure category/request ID; never return subprocess stderr or exception detail. Keep the password out of process arguments, logs, persisted state, and telemetry. This is an improvement over current behavior, so error-body parity is intentionally subordinate to safe error handling and should be recorded as a known contract change.

**Migration implications:** for file uploads, policy/state checks must be repeated under the declaration lock after blob upload; cleanup jobs and file metadata must not be orphaned. For downloads, authorize before accessing blob bytes and preserve safe download headers. For reports, push filters and aggregates to PostgreSQL and enforce bounds before materializing or exporting data. Treat the password-protection helper as a dependency and secret-handling boundary, not a normal export transformation.

**Verification evidence inspected:** `routes/files.ts`, `attachmentStorage.ts`, cleanup queue/worker and attachment configuration; `routes/reports.ts`, `services/reports.ts`, reporting views, Excel export and document-protection helpers; attachment access/cleanup/race, report scoping/limit/export, and protected-document tests; frontend upload/download/report wrappers and `AdminReports.tsx`. Fixed output fixtures and exact spreadsheet-column comparison remain in the parity phase.

#### Admin/configuration and external integrations captured 2026-12-02

**Admin responsibilities and invariants**

- `GET /api/admin/dashboard` is admin-only and returns user, declaration, workflow-rule counts and numeric high threshold.
- Admin user list/detail/create/update/delete and identity-link operations are all admin-only. List supports bounded `limit` (default 100, max 500), offset, search, and role filtering. API user DTOs derive department from `departmentId` and line-manager display from `managerId`; passwords/provider secrets are not part of the DTO.
- User create/update inputs resolve department names to organization-scoped Department rows and manager references to the authoritative `managerId` FK. Organization and manager links are checked for cross-org consistency. Email conflicts are 409.
- Identity linking only links an unlinked account to the configured issuer and a supplied provider subject. Link and append-only identity-link audit event are one transaction; duplicate subjects conflict. Evidence reference is required. Deleting an account with identity-link audit history is rejected; disable it instead.
- Role/active changes serialize the active-admin check; last active admin cannot be demoted or disabled. User deletion locks the admin set and target user, and blocks deletion of the last admin or users with pending approval assignments. A pending-step query failure aborts rather than being treated as a clear result.
- Admin config exposes authenticated read-only guidance to all authenticated users at `/public`; complete config, dropdown options, approval options, and org management require admin. Config money values are finite/nonnegative/cents precision and bounded; max value must be positive; medium threshold cannot exceed high. Notification templates require all five event templates with subject/body.
- Department dropdowns come from Department master data; fixed domain lists are returned by the read route. The old dropdown write route returns 410. Approval-option CRUD is admin-only, and its values feed approval validation; unsupported decision values are rejected later by the workflow engine rather than silently treating them as approval.
- Organization creation/update enforce uniqueness; deletion is refused while users or declarations reference the organization.

**Admin user and organization contract details verified:**

| Endpoint | Current contract and key guarantees |
|---|---|
| `GET /api/admin/users` | Admin-only. `search`, `role`, `limit` (default 100, clamped 1–500), and `offset` are supported. Roles accept UI labels (`Administrator`, `Approver`, `Team Member`) mapped to stored role names; unknown role strings become a query filter. Search trims/caps at 100 and matches name/email/numeric ID. Sorted by name. Returns DTO fields `id/name/email/role/isActive/teamMemberNumber/department/position/lineManager/organizationId`; `department` and manager display are joins, not stored text. |
| `GET /api/admin/users/:id` | Admin-only. Invalid/missing ID returns 404; response is the same admin DTO. |
| `POST /api/admin/users` | Admin-only, credential-less. Requires `name`, valid `email`, and role enum; optional department, team-member number, position, manager reference, and nullable organization ID have empty/null defaults. Email is lowercased; duplicate email is 409; missing organization is 400. A department name resolves to or creates a department in that organization. Manager may be numeric ID or display name; cross-organization manager is 400. Returns 201 and user DTO. |
| `PUT /api/admin/users/:id` | Admin-only partial update. Missing/invalid ID is 404; invalid body 400; duplicate email 409; bad org or manager/org relationship 400. Email is lowercased. Role/active changes lock the admin set in stable order; demoting/disabling the last active admin returns 400. Returns updated user DTO. |
| `DELETE /api/admin/users/:id` | Admin-only, transactionally locks admin set and target. Returns 404 if missing; 400 if identity audit history exists, last admin would be deleted, or pending approval is assigned; query failure aborts. Success is 200 `{message:"User deleted"}`. |
| `POST /api/admin/users/:id/identity-link` | Admin-only. UUID provider subject and trimmed evidence reference (8–200 chars) required. Invalid ID/body 400; missing/already-linked user or subject linked elsewhere 409. Links only an unlinked account to configured issuer and writes identity audit in same transaction. Success is 204 with no body. |
| Admin organization `GET` list/detail | Admin-only. List ordered by name; DTO `{id,name,shortCode}` with numeric ID. Invalid/missing detail ID is 404. |
| Admin organization `POST`/`PUT`/`DELETE` | Create requires name and shortCode; invalid body 400, duplicate name or code 409, success POST 201/PUT 200 DTO. PUT requires both fields (full replacement). Delete returns 404 missing, 400 if users/declarations reference it, otherwise 200 `{message:"Organization deleted"}`. |

**Frontend comparison and unresolved admin behavior:** `Organization` response types match the route DTO. `UserMutation` includes manager/position/team-member fields, but `AdminUsers` currently sends no manager and locally filters a default first page of 100 users; its list API wrapper supports search/role but the component does not pass its filter inputs to the server or request later pages. The backend supports offset and up to 500 per page, so more than 100 users may not be searchable in this UI. The identity-link endpoint has no current frontend wrapper/call site. `UserDialog` selects only existing organization-scoped departments, while direct admin API writes auto-create a missing department name.

**Verified edge behavior needing a decision:** a non-empty manager reference that does not resolve currently becomes `null` in `resolveManagerId`, effectively clearing/no-linking the manager rather than returning a validation error; explicit `null` also clears. Proposed target behavior: preserve explicit null as clear, reject an unresolvable non-empty manager reference with 400, and keep cross-org consistency checks. This is a deliberate integrity hardening with observable API behavior change and needs a compatibility decision. Admin UI list pagination/search limitations should also be treated separately from the backend route contract.

**Admin configuration contract details verified:**

| Endpoint | Current contract |
|---|---|
| `GET /api/admin/config/public` | Any authenticated user; 404 if no SystemConfig row. Returns numeric `highValueThreshold`, `mediumValueThreshold`, `maximumValue`, plus integer `slaEscalationDays`. No notification templates are exposed. |
| `GET /api/admin/config` | Admin only; 404 if missing. Returns the public fields plus `maxDeclarationsPerCounterparty`, legacy `emailTemplate`, and `notificationTemplates` as a JSON-encoded string. |
| `PUT /api/admin/config` | Admin only; 400 invalid body, 404 missing config, otherwise 200 full DTO. Requires both thresholds, nonnegative integer SLA days and declaration cap, `emailTemplate`, and valid template string if supplied. Money values must be finite, nonnegative, <= 10,000,000, and cent-precision; `maximumValue` must be > 0 and defaults to 1,000,000 when omitted; medium cannot exceed high. Optional `notificationTemplates` must parse as exactly five named events, each with non-empty subject/body. |
| `GET /api/admin/config/dropdowns` | Admin only; fixed domain arrays plus sorted department names; optional numeric `organizationId`, malformed ID 400. Omitted org returns all departments for this admin compatibility endpoint. |
| `PUT /api/admin/config/dropdowns` | Admin only; always 410 Gone. |

The React `SystemConfig` type matches the config DTOs, and `AdminConfig` sends a full object and parses/edits `notificationTemplates` as a string. Preserve number serialization only after DB decimal validation, the JSON-string template wire shape, public-vs-admin exposure, and 404 for an absent config in the initial port. The API accepts unbounded nonnegative integer values for `slaEscalationDays` and `maxDeclarationsPerCounterparty` at Zod level; the ASP.NET port should add defensible upper bounds after checking DB column limits and operational semantics to avoid overflow/resource surprises. Treat such bounds as explicit input hardening and preserve ordinary existing values.

**Notification/email responsibilities and failure behavior**

- `NotificationService` selects the authoritative declaration/recipient/config, renders the configured event template, computes a stable dedupe key from event/declaration/step/recipient, and inserts through the PostgreSQL enqueue procedure. It is invoked from workflow transactions.
- Enqueue failures use a savepoint, roll back only the notification attempt, log a sanitized error code, and do not undo an approval/return/decline. Email delivery is disabled unless explicitly configured.
- `EmailOutboxWorker` claims due rows with `FOR UPDATE SKIP LOCKED`, locks/recovers stale processing rows, sends through SMTP with certificate validation and TLS requirements, and records sent/retry/failed state. Retries use bounded exponential backoff and respect per-row max attempts. Delivery is at-least-once; a crash after SMTP accepts but before success is persisted can cause duplicate mail.
- SMTP options require host/from when enabled; username/password must be paired; TLS verification cannot be disabled. Worker shutdown closes transport and disconnects the database. Keep credentials and message contents out of logs.

**HIS/Graph profile synchronization responsibilities and security boundary**

- On authenticated `/api/auth/me` only (not every protected request), the API may obtain Graph profile data using the separately delegated Graph token sent in `X-Microsoft-Graph-Token`. It calls fixed `graph.microsoft.com/v1.0/me` with redirects disabled, compares Graph object ID to the validated Entra `oid`, then uses verified Graph `employeeId` for the HIS lookup. HIS response employee code must match exactly (case-insensitive).
- HIS endpoint must be HTTPS, have no embedded credentials, and its host must be allow-listed. Requests have a 10-second timeout; redirects are errors. Branch-to-organization mapping is explicit; department resolves within that organization; manager links resolve only by unique employee number within the same organization. Names/email are not account-link keys.
- HIS owns employee name/code, department, title, branch, employment fields, termination date and manager relation; app role, active switch, workflows and declarations remain local. Optional HIS failures preserve or minimally provision a least-privilege account after identity verification; identity mismatch, missing Graph employee ID, and unsafe mapping/link conflicts remain blocking.
- `STAFF_PROFILE_SYNC_ENABLED` defaults false. Do not allow user-controlled endpoint/host or browser-supplied employee code to redirect backend requests. Never log Graph/HIS tokens.

**Migration responsibilities:** likely target services include `AdminUserService`, `AdminConfigurationService`, `IdentityLinkService`, `NotificationService`, `EmailOutboxWorker`, `SmtpEmailSender`, `StaffProfileSyncService`, and typed option validators. Keep HTTP controllers thin; implement admin stateful checks transactionally. Maintain external integrations behind interfaces where that materially aids deterministic testing; no need to introduce a generic integration framework.

**Verification evidence inspected:** admin routes/config/dashboard, config/env, identity provisioning, HIS sync and related docs, notification/outbox code, admin user/config tests, notification tests, worker tests, and production-posture tests. Exact error contracts for every admin mutation and email retry timing fixtures should be included in module parity tests before implementation.

### Phase 1 — ASP.NET host and deployment foundation

Replace starter weather files and configure the host with production-safe defaults.

Proposed responsibilities:

- `Program.cs`: composition root and middleware ordering only.
- `ApiExceptionHandler`: map known validation/domain/auth/not-found/conflict errors to stable safe HTTP responses; log details server-side with request ID.
- Request context/logging middleware: correlation ID, structured access logs, and no token/secret logging.
- CORS/rate-limit configuration: mirror configured origins and current global/auth/upload protections.
- Health endpoint: liveness/readiness semantics without revealing secret configuration.
- OpenAPI: development-only or explicitly protected; production must not expose docs by accident.
- `appsettings*.json` and options classes: non-secret settings; secrets supplied by environment/deployment secret source.
- Docker/Compose/CI: add ASP.NET build, health check, port, runtime configuration, and non-root execution; do not switch Compose until service is usable.

The current target starter has controllers, development OpenAPI, HTTPS redirection, and a multi-stage .NET 10 Dockerfile, but no GHE authentication registration, persistence, CORS/rate limits, or domain middleware. Its container uses the .NET `$APP_UID` user and defaults to port 8080. Keep the first implementation as a **modular monolith in the existing API project** unless deployment evidence requires another executable: organize by domain (Declarations, Workflows, Admin, Reports, Files, Integrations) with a small shared host/security/persistence layer. Keep controllers thin and put multi-step rules/transactions in cohesive services. Avoid a generic repository layer over EF, a mediator/handler framework, a project per domain, or a service per CRUD route unless a real boundary justifies it. A separate worker project remains an option if independent deployment is needed; it must share the durable outbox schema and safe claim protocol.

**Checked-in deployment seam to preserve and change deliberately:** root `docker-compose.yml` currently publishes the backend on host port 3001, the frontend proxies same-origin `/api` through Nginx to `http://backend:3001`, and Vite development proxies to `http://localhost:3001`. The ASP.NET container defaults to 8080, so either configure Kestrel to listen on 3001 or map host port 3001 to container 8080 and change internal Nginx/Compose health-check targets consistently. Keep the external URL/path stable unless a release decision says otherwise. Preserve PostgreSQL 16 and Azurite 3.38 service identities and volumes.

Current runtime topology matters: the Node entrypoint applies Prisma migrations and optional guarded seed before starting either API or the email worker; the email-worker Compose profile waits for the API to be healthy; attachment cleanup runs inside the API process; the one-off attachment migration profile alone mounts the legacy uploads volume read-only. ASP.NET should establish one migration owner/job and keep worker startup from independently racing schema changes. Keep email delivery independently startable, and choose whether cleanup remains an API hosted worker or becomes a dedicated worker while retaining PostgreSQL claim/lease safety. If the Python document-protection helper is retained, include its pinned runtime dependencies in the relevant image and CI gate. The Node Dockerfile currently has no explicit non-root `USER`; keep the .NET target's non-root execution and ensure mounted migration data remains readable without widening permissions.

The local stub overlay currently builds its test JWKS provider from the Node backend image, enables test-only seeding, and asserts HIS sync is disabled and the HIS token cleared. Replace that provider with an isolated .NET test host/project or a small independent test tool when Node is retired; keep test issuer/key material isolated and never enable test seeding or local auth in production.

**Exit gate:** the ASP.NET service builds and starts in the target container as non-root; health, port/proxy, CORS, rate-limit, exception, logging, production OpenAPI and secret-configuration behavior are verified. Compose still points at Node until the target can pass its own readiness check.

### Phase 2 — PostgreSQL persistence and schema ownership

Proposed responsibilities:

- `GheDbContext`: EF mappings and query access if EF Core is selected.
- Entity types grouped by domain: `Organization`, `User`, `Department`, `Team`, `Counterparty`, `Declaration` and normalized declaration children, workflow rules/instances/steps, audit, files, configuration/options, identity audit, local-auth records, and both outboxes.
- Entity configurations: indexes, unique/partial uniqueness, decimal precision, constraints, delete behavior, defaults, and concurrency/locking mapping.
- Migration mechanism: versioned changes that preserve PostgreSQL-only behavior and production data.

Do not copy Prisma schema superficially and assume parity: some guarantees are migration-managed or PostgreSQL-specific. Do not rewrite old Prisma migrations. Decide and document when Node and ASP.NET may both access the database and which process owns schema changes/workers.

**Exit gate:** an approved single migration owner and handoff point are documented; fresh and representative upgraded PostgreSQL databases retain the inventoried tables, constraints, indexes, trigger, procedure, views, grants and delete rules. Catalog assertions and a backup/restore rehearsal provide evidence; no destructive cutover migration proceeds while Node rollback remains required.

### Phase 3 — Identity, authentication, authorization, and identity lookups

Proposed responsibilities:

- JWT bearer options and OIDC metadata/JWKS validation: signature, issuer, audience, lifetime, allowed clients/scopes, and fail-closed configuration.
- `CurrentUser` resolution: map validated issuer/subject to the local numeric user; preserve identity-link audit and provisioning rules.
- Authorization policies: role gates plus explicit domain scope checks.
- `UserAccessPolicy`/`DeclarationAccessPolicy`: reusable organization, department, manager, assignment, and ownership checks.
- Auth/profile endpoints: `/api/auth/me`, staff sync behavior, and any explicitly retained local-auth endpoints.
- User endpoints: managers/departments/organizations and scoped user detail.
- Admin user service/controller: CRUD, identity linking, active status/role changes, and last-active-admin protections.

Do not port the example’s cookie-based `AddDefaultIdentity` as production auth. Development local auth, if retained, requires explicit opt-in and production guards.

**Exit gate:** provider JWT validation and local-user resolution fail closed; role gates and row-level organization/department/owner/assignment rules match the access matrix, including admin-without-assignment approval denial and global/null-organization cases. Identity linking and staff sync cannot elevate roles or derive account linkage from mutable display fields.

### Phase 4 — Configuration and admin operations

Port `/api/admin/dashboard` and `/api/admin/config` responsibilities: dashboard aggregates, system thresholds, approval options, organizations, and compatibility/retired endpoints. Keep public-with-auth versus admin-only rules as currently implemented. Validate threshold ranges and preserve uniqueness, organization reassignment, referential restrictions, and status codes.

Likely classes: `AdminDashboardController`, `AdminConfigController`, `ConfigurationService`, request/response DTOs, and narrowly scoped validators. Avoid exposing EF entities directly.

Admin contract details verified so far:

- `/api/admin/config/public` is authenticated but not admin-only; `/api/admin/config`, dashboard, approval-option CRUD, organizations, and the legacy dropdown endpoint are admin-only.
- `/api/admin/config/dropdowns` GET returns fixed domain lists plus department names, optionally scoped by `organizationId`; PUT is retired with HTTP 410.
- Approval-option GET returns `{ id, value, label }[]`. POST accepts `id` (1–64 characters, `[A-Za-z0-9_-]+`), `value` (1–64), and `label` (1–200); duplicate IDs return 409. PUT updates `value` and `label` by ID; missing options return 404. DELETE returns a message and missing options return 404.
- **Verified contract discrepancy:** approval-option POST (201) and PUT (200) currently return only `{ value, label }`, while the frontend API service types both responses as `ApprovalOption` including `id`. The admin UI ignores mutation response bodies and refetches the list after each operation, so the mismatch is not needed for its current flow. Record and resolve this before freezing ASP.NET DTOs: strict first-cut parity preserves the omission; an intentional contract correction returns the complete resource and should be accompanied by an explicit API contract/version decision. Do not infer the response from the TypeScript type alone.
- Organization endpoint DTOs, validation/status outcomes, uniqueness checks, and reference-protected deletion are captured in the admin contract table above; golden response fixtures and concurrency edge cases remain Phase 0 work.

**Exit gate:** public-authenticated versus admin-only configuration, approval-option and organization CRUD, retired HTTP 410 route, dashboard, and admin-user safeguards match the approved DTO/error contract. Concurrent last-admin and pending-assignment protections remain database-transactional.

### Phase 5 — Declaration lifecycle and audit

Port `/api/declarations`: stats/list/detail/create/edit/delete, audit history, submit, and admin status override.

Proposed responsibilities:

- `DeclarationsController`: HTTP binding and response mapping.
- DTOs: API contracts, bounded numeric input, dates, enums/options, and validation.
- `DeclarationService`: lifecycle coordination and transaction boundaries.
- `DeclarationAccessPolicy`: read/write scope checks shared with file/workflow flows.
- `DeclarationAuditService`: append-only audit events and snapshots.
- `DeclarationPriorityPolicy`: derive priority on the server using configured thresholds.
- `DeclarationResponseMapper`: preserve public reference and current frontend declaration shape.

Preserve status-transition rules, evidence mutation serialization, exact cents, maximum value checks, snapshot semantics, atomic deletes, audit append-only behavior, and organization scope under relevant row locks. Keep public GHE reference separate from internal numeric primary/foreign keys.

**Exit gate:** declaration list/detail/create/edit/delete/submit/status/stats/audit behavior matches approved fixtures; decimal and ID boundaries are exact; audit is append-only; authorization, stale-write/evidence races, and lifecycle transitions pass PostgreSQL-backed parity checks.

### Phase 6 — Workflow rules, instances, queues, and approval decisions

Port `/api/workflows` and `/api/admin/workflows`.

Proposed responsibilities:

- `WorkflowController`: pending/queue/timeline/approve API contracts.
- `AdminWorkflowController`: rule CRUD.
- `WorkflowService`: step resolution, assignment, instance creation, workflow transition, and declaration response assembly.
- `WorkflowAccessPolicy`: role, organization, assignment, and timeline scope.
- `WorkflowRuleValidator`: valid role/step configuration and delete/update guards.

Approval validation and read-check-write operations must remain transactional and protected against reassignment races. Resolve every approval option server-side; invalid options/decisions fail closed. Rule deletion must respect active references and fail closed if guard queries fail.

**Source-traced concurrency risk (not reproduced):** declaration submission calls `createWorkflowSteps` before opening its write transaction; that helper separately reads configuration, rule rows, and assignees. Submission later re-resolves the producing rule ID before the transaction, then stores the already-built steps and that rule ID in the transaction. Meanwhile admin `PUT /api/admin/workflows/rules/:id` checks pending-role usage before its transaction and only then updates rule/step rows. A concurrent submit and rule/config edit may therefore observe different versions or leave an instance whose stored producing rule does not describe its frozen steps. The ASP.NET port should resolve threshold, rule, step definitions, and assignees from one consistent transaction snapshot and serialize rule edits against submission using row locks and a documented lock order. Add a PostgreSQL concurrency regression proving a submit uses one complete rule version while a concurrent edit either precedes it or waits/rejects; do not claim this source-traced risk is an observed production incident.

For initial parity, select the workflow rule using the observed high-threshold rule-1/rule-2 mapping; do not evaluate stored `condition` or `priority` fields as if the current Node backend already had a generic rules engine. Keep any future generic evaluator behind an explicit product decision and a separate parity/migration plan.

**Exit gate:** rule administration, queue totals/order/scope, timeline masking, current-assignee-only approval, self-approval prevention, step order, option validation, concurrent claims, status transitions, and notification enqueue outcomes match Node fixtures and race tests. A concurrent rule-edit/submit check proves persisted rule identity and workflow step rows come from the same rule snapshot.

### Phase 7 — Reports and exports

Port report date validation, organization/role scoping, status breakdown, counterparty concentration, SLA, high-value, list, and export operations.

Proposed responsibilities: `ReportsController`, `ReportQueryService` (including view/raw SQL access where needed), `ExcelExportService`, export/password validation, and DTOs. Preserve pagination/limits, date inclusivity, totals, department/organization boundaries, decimal conversion, workbook protection, and safe export errors. Compare outputs to Node on fixed fixtures and avoid unbounded in-memory aggregation.

**Exit gate:** report rows, totals, scoping, date boundaries, status filters, XLSX columns/metadata and 5,000-row cap match fixtures; document-protection round trips work for both supported formats, and all failure responses are opaque without returning subprocess details or unprotected input.

### Phase 8 — Attachments and cleanup outbox

Port upload/download/delete APIs and Azurite integration.

Proposed responsibilities:

- `IAttachmentStorage`/`AzuriteAttachmentStorage`: opaque blob references and private container operations.
- `FilesController`: multipart and download contract, safe headers.
- `FileAccessPolicy`: declaration/user/organization/department/manager checks.
- Upload validator: max bytes, content type/signature policy, filename normalization, and required declaration association.
- `AttachmentCleanupWorker`: claim/recover stale work, delete blob, and persist retry schedule.
- Legacy local-file migration utility only if still required for a live deployment.

Preserve DB/blob failure semantics; never accept storage paths from callers or expose storage credentials. Verify authorization before blob access, including after org reassignment. Keep blob cleanup recoverable if database/blob operations partially fail.

**Exit gate:** authorized upload/read/delete and cross-scope denial cases pass against Azurite; content validation, safe headers, 10 MiB bound, DB/blob partial failure, durable retry, stale lease recovery and the live-data decision for legacy local paths are verified.

### Phase 9 — Notifications, email outbox, and worker process

Port notification templates/enqueue logic and email delivery.

Proposed responsibilities: `NotificationService` writes durable outbox entries in the same transaction as business changes; `EmailOutboxWorker` claims, sends, retries, and recovers locks; `SmtpEmailSender` wraps configured transport; strongly typed validated options define poll/batch/lock parameters. Logs must not include credentials or unnecessary declaration data. Decide whether worker runs in API host or separate deployment; support the existing Compose separation if retained.

**Exit gate:** template rendering, deduplication, transactional enqueue/savepoint behavior, multi-worker claims, stale-lock recovery, bounded retries and SMTP TLS/config failure behavior are verified; deployment starts exactly the intended worker count and documents at-least-once delivery.

### Phase 10 — HIS profile synchronization

Port `StaffProfileSyncService` and configuration. Preserve disabled-by-default behavior, host allow-list, authenticated requests, timeouts, response validation, branch-to-organization mapping, employment status/termination updates, and profile-vs-permission separation. Prevent SSRF by restricting configured destinations and never deriving hosts from user input.

**Exit gate:** sync remains disabled unless explicitly configured; HTTPS host/redirect/timeout and identity-matching failures fail safely; mapping and failure behavior are fixture-verified; staff profile updates cannot alter local GHE roles or other authorization state.

### Phase 11 — Cutover, parity, and retirement

1. Complete Phase 0's method-level contract, schema-feature, consumer, and parity-test matrices. Run equivalent requests/fixtures against Node and ASP.NET for statuses, headers, bytes, JSON numbers/nulls, auth/scope denials, races, and failure recovery.
2. Validate both fresh and upgraded PostgreSQL databases against the authoritative migration stream, including triggers/functions/views/partial indexes/constraints; verify seed and identity-link procedures. Take and restore a backup before production cutover. Keep a documented app rollback point and database rollback/forward-fix procedure.
3. Update root Compose `backend` build context/image to `Backend`; adapt port, OIDC/HIS/SMTP/Azurite/database configuration, liveness check, and non-root settings. Retain service names/volumes where possible. Rebuild email worker invocation and the read-only attachment-migration profile explicitly; confirm no second process applies migrations or starts duplicate email workers.
4. Update `.github/workflows/backend.yml` from Node/npm to .NET restore/build/tests, retaining PostgreSQL and Azurite services; update `database.yml` commands to the chosen SQL migration/integration/smoke tooling; update `docker.yml` file triggers, Compose assertions, stub provider build, and smoke URLs. Keep frontend typecheck/build/e2e and security checks in required CI.
5. Update `dev.bat`, Vite proxy, Compose `BACKEND_URL`, Nginx upstream, and operational docs (`API.md`, `ARCHITECTURE.md`, `DEPLOY.md`, testing/security/rollback docs) as one reviewed deployment change. Preserve same-origin relative `/api` access and Entra SPA/API audience/scope settings.
6. Stage traffic while Node remains available as the reference. Assign a single owner for migrations, email outbox processing, and attachment cleanup at every rollout stage; never enable competing workers unless the database claim protocol and duplicate-delivery semantics have been verified. Watch health, auth failures, authorization denials, queue age/retries, attachment cleanup backlog, and report/export failures.
7. Roll back API routing/image if parity or operational thresholds fail. Reverting the application is safe only while schema changes remain backward-compatible with Node; destructive schema changes require the rehearsed database restore or forward-fix path. Restore both PostgreSQL and Azurite consistently if data recovery is needed.
8. Retire Node only after parity, production acceptance, backup/restore, and rollback gates are met; update setup/deploy/security/architecture docs and remove Node artifacts only after their consumers are proven retired.

## 3. Module-to-source map

| Node source area | Major responsibility | Proposed ASP.NET boundary |
|---|---|---|
| `src/index.ts`, `config/env.ts`, `productionGuards.ts` | Host, configuration, middleware, health, fail-safe startup | `Program.cs`, options validation, middleware, health checks |
| `middleware/auth.ts`, `authDiagnostics.ts`, `requestContext.ts` | JWT validation, user context, diagnostics, correlation | JWT bearer setup, claims resolver, `CurrentUser`, request middleware |
| `routes/auth.ts`, `identityProvisioning.ts`, `localAuth.ts`, `localIdentity.ts` | Me/profile, identity linking/provisioning, dev auth | Auth/profile controller and identity services; local auth only by explicit decision |
| `routes/users.ts`, `routes/admin/users.ts` | Scoped lookups and admin user management | Users/AdminUsers controllers, `UserService`, access policies |
| `routes/declarations.ts`, `declarationAccess.ts`, `declarationAudit.ts`, `declarationPriority.ts` | Declaration lifecycle, scopes, audit, derived priority | `DeclarationsController`, `DeclarationService`, policies, audit/priority services |
| `routes/workflows.ts`, `routes/admin/workflows.ts`, `workflowService.ts` | Queue, timeline, approvals, workflow-rule management | Workflow controllers, `WorkflowService`, rule validator, policy |
| `routes/reports.ts`, `reports.ts`, `reportingViews.ts`, `excelService.ts`, `documentProtection.ts` | Aggregates, scoped reporting, spreadsheet exports/protection | `ReportsController`, query/export services and protected export adapter |
| `routes/files.ts`, `attachmentStorage.ts`, `attachmentCleanupQueue.ts`, `attachmentCleanupWorker.ts`, `legacyAttachmentMigration.ts` | File API, Azurite, durable cleanup, legacy copy | Files controller, storage adapter, cleanup worker, optional migration tool |
| `notificationService.ts`, `emailOutboxWorker.ts` | Transactional enqueue and delivery/retry | Notification service, outbox repository, hosted/separate worker, SMTP adapter |
| `staffProfileSync.ts` | HIS integration and employment profile updates | `StaffProfileSyncService`, typed HIS client/options |
| `routes/admin/dashboard.ts`, `routes/admin/config.ts` | Admin aggregates/configuration/approval options/orgs | Admin controllers and configuration service |
| `services/ids.ts`, `normalization.ts`, `orgConsistency.ts` | Boundary ID conversion, normalization, org integrity | Value/DTO converters, normalizer, organization policy/service |
| Prisma schema/migrations | Persistence contract and data integrity | `GheDbContext`/mapping plus migration strategy retaining all PG guarantees |

### Detailed Node service-to-ASP.NET responsibility map

The Node implementation uses exported modules/functions more than one class per concern. The target should group related behavior into cohesive services/adapters rather than mechanically converting each file to a class. These are proposed boundaries; preserve behavior and transaction scope first, then consolidate only where responsibilities truly overlap.

| Node module | Existing major responsibility | Proposed ASP.NET boundary |
|---|---|---|
| `services/attachmentStorage.ts` | Create private Azurite container client; upload/read/delete using opaque `azurite:` references; legacy bytes copy helper. | `IAttachmentStorage` + `AzuriteAttachmentStorage`; pass opaque DB reference only. |
| `services/attachmentCleanupQueue.ts` | Enqueue failed or deferred blob deletions durably, including after a DB/blob partial failure. | `AttachmentCleanupQueue`/repository using same DB transaction when available; safe standalone fallback enqueue path. |
| `services/attachmentCleanupWorker.ts` | Claim bounded cleanup batches, recover stale locks, delete blobs, record retry/backoff and terminal failure. | `AttachmentCleanupWorker` hosted service or worker executable; retain atomic `SKIP LOCKED` claim and lease semantics. |
| `services/declarationAccess.ts` | Reusable org and line-manager department scope predicates. | `DeclarationAccessPolicy`/query specification reused by declarations, files, reports, and workflow access. |
| `services/declarationAudit.ts` | Typed audit actions and append-only declaration event creation, optionally in caller transaction. | `DeclarationAuditService`; writes must share transaction with state change and DB append-only trigger remains authoritative. |
| `services/declarationPriority.ts` | Derive Low/Medium/High from configured exact-money thresholds. | Small pure `DeclarationPriorityPolicy`; never trust client priority. |
| `services/documentProtection.ts` | Detect PDF/XLSX, validate password length, invoke isolated Python sidecar with timeout, reject unavailable/error rather than emit unprotected file. | `IDocumentProtection` adapter. Decide whether to retain isolated helper or adopt a compatible .NET library only after encryption round-trip/security parity. |
| `services/emailOutboxWorker.ts` | Claim email rows, build SMTP transport, deliver, and record sent/retry/failed state using bounded attempts/locks. | `EmailOutboxWorker` + `IEmailSender`/SMTP adapter; keep durable DB queue and at-least-once semantics. |
| `services/excelService.ts` | Generate workbooks from column definitions and rows. | `ExcelExportService` with explicit report DTO/column profiles and bounded row counts. |
| `services/identityProvisioning.ts` | Bootstrap/link provider subject to local numeric user, enforce configured issuer and append identity audit. | `IdentityProvisioningService`/`IdentityLinkService` with unique-subject constraint and transactional audit. |
| `services/ids.ts` | Convert/validate PostgreSQL `BIGINT` IDs at numeric JSON boundary; reject unsafe/out-of-range conversions. | Central `ApiId` converter/value helper; never serialize internal `BIGINT` as imprecise JS-compatible number without range validation. |
| `services/legacyAttachmentMigration.ts` | Safely resolve contained legacy disk paths, copy bytes to Azurite, update metadata/retry outcome through injected dependencies. | One-shot migration service/CLI only if live rows still require it; path containment checks and non-deleting copy semantics must remain. |
| `services/localAuth.ts` | Scrypt password verification/hash and OTP generation/time policy for optional local auth. | Port only if local auth remains required; isolate behind feature options and strict production guards. Do not substitute ASP.NET Identity by default. |
| `services/localIdentity.ts` | Ephemeral development RSA key/JWKS and local access token signing/verification. | Test/development-only provider component only if retained; separate keys and configuration from production Entra validation. |
| `services/normalization.ts` | Resolve/sync declaration snapshots and normalized child rows; resolve public IDs/departments/counterparties; serialize workflow-step rows; lock declarations and reset sequences. | Split into focused `DeclarationSnapshotService`, `DeclarationDetailService`, `WorkflowStepRepository`, and PostgreSQL ID/lock helpers only as needed; do not put all normalization in a generic utility class. Preserve row locks and history snapshots. |
| `services/notificationService.ts` | Render configured templates, compute stable dedupe key, enqueue via DB procedure, isolate notification failures with savepoint. | `NotificationService` called inside business transactions; preserve unique dedupe and savepoint/soft-failure semantics. |
| `services/orgConsistency.ts` | Detect manager/organization relationship violations and protect consistent assignments. | `OrganizationConsistencyPolicy` reused by identity sync and admin user changes. |
| `services/reportingViews.ts` | Query PostgreSQL reporting/current-step views and convert raw driver values; return null where fallback query is needed. | `ReportReadModel`/focused query service with explicit SQL projections and parameterized values; keep view definitions in migration stream. |
| `services/reports.ts` | Apply role/org/date filters and produce status/SLA/counterparty/high-value report data with bounded batches. | `ReportQueryService`; query at DB and share authorization scope policy, not post-filtered controller results. |
| `services/staffProfileSync.ts` | Verify Graph object identity, query allow-listed HTTPS HIS endpoint, map staff/branch/department/manager, provision/update employment profile, distinguish blocking vs optional upstream failures. | `StaffProfileSyncService` plus fixed-host `GraphClient`/`HisClient` and typed validated options; preserve anti-SSRF and identity-source separation. |
| `services/workflowService.ts` | Resolve rules/thresholds and assignees; create ordered steps; map persisted rows; decide approval vocabulary; map declaration response DTO and inclusion graph. | `WorkflowService`, `WorkflowRuleResolver`, and declaration response mapper. Keep decision mapping fail-closed and approval/state checks under transaction/lock. |

### Operational scripts and migration-only tools

Do not port every TypeScript script into the production API. Preserve the capability with the smallest suitable .NET CLI, test fixture, or deployment job:

| Existing tools | Intended ASP.NET-era disposition |
|---|---|
| `seed.ts`, `seed-if-empty.ts`, `bootstrap-admin-identity.ts` | Controlled seed/bootstrap CLI with explicit production guard, empty-database safeguards, and audited admin identity linking; never an API startup side effect. |
| `email-worker.ts` | Start the email worker as a hosted service or independently deployable worker, according to the deployment decision. |
| `migrate-local-attachments-to-azurite.ts` and `legacyAttachmentMigration.ts` | One-time operational migration only if cataloged live records still reference local disk; verify counts and references before considering source-file retirement. |
| `pg-integration.ts`, `pg-integration-checks.ts`, `smoke.ts`, `test-jwks-server.ts`, `test-provider.ts`, `test-utils/test-jwks-server.ts` | Replace or wrap with .NET integration/smoke test projects and an isolated test identity provider; keep test signing keys and providers out of production artifacts/configuration. |
| `verify-azurite.ts`, `verify-email-database.ts`, `verify-oidc-config.ts`, `verify-smtp.ts` | Retain the operator checks as deployment/readiness tooling or CI checks; report safe diagnostic codes and never print tokens, credentials, or response secrets. |
| `local-email-emulator.ts`, `pg-up.ts` | Development/test support only; use existing isolated service containers or equivalent local tooling, not production API code. |
| `inspect-staff-api.mjs` | Ad hoc HIS endpoint/schema inspection utility with input and HTTPS host checks; keep as controlled operator/development tooling only if still useful, scrub sample output and credentials, and do not register it as an API route or production startup action. |
| `protect_document.py` | Python PDF/XLSX encryption helper launched by `documentProtection.ts`; either retain as a pinned, isolated sidecar dependency with safe opaque error mapping, or replace only after encryption round-trip and compatibility evidence. It is not an independent API module. |

## 4. PostgreSQL migration boundary and database responsibilities

### Verified schema/infrastructure facts

- Prisma declares 23 persistent models in the current schema, with PostgreSQL native `BIGINT` internal keys and `Decimal(19,2)` financial columns; public declaration text IDs are separate from `declarationPk` child relations. Model count was verified from the schema source.

The 23-table entity inventory, grouped by target persistence responsibility:

| Domain | Existing Prisma models | ASP.NET persistence responsibility |
|---|---|---|
| Organization and people | `Organization`, `Department`, `Team`, `User` | Local authorization/profile state and FK-based org, department, manager, team relations. `User.role` and state remain local authority; upstream staff fields do not grant permissions. |
| Identity and local-auth audit | `IdentityLinkAudit`, `LocalAuthChallenge`, `LocalAuthEvent` | Append-only provider-link evidence and optional development/local-auth challenge/event persistence. Keep identity evidence/audit even if production local-auth flows are not ported. |
| Counterparties | `Counterparty`, `CounterpartyContact` | Organization-aware normalized entities and declaration reference/contact data. |
| Declaration aggregate | `Declaration`, `DeclarationSnapshot`, `DeclarationDetail`, `DeclarationAuditEvent`, `DeclarationFile`, `UploadedFile` | Core row with separate public string ID/internal `BIGINT` key; immutable snapshot; normalized detail; append-only audit; file relation and metadata with opaque blob reference. |
| Workflow | `WorkflowRule`, `WorkflowRuleStep`, `WorkflowInstance`, `WorkflowInstanceStep` | Rule definitions and relational step state; preserve step order, assignments, decisions, current approver relationships and existing frozen workflow history. |
| Configuration | `SystemConfig`, `ApprovalOption` | Singleton configuration and code-list values. IDs remain text (`default`, option keys); money maps exactly to PostgreSQL `numeric(19,2)`. |
| Durable work queues | `EmailOutbox`, `AttachmentCleanupOutbox` | Persisted retries, deduplication, leases/locks and worker outcomes; never replace with in-memory-only queues. |

These are persistence types, not a mandate for 23 service classes or repositories. Use one `GheDbContext` and group EF configuration by domain in a small number of readable files; keep transaction-heavy workflow/declaration behavior in the application services already mapped above. Preserve explicit FK delete behavior and migration-only constraints regardless of entity/class layout. `LocalAuthChallenge`/`LocalAuthEvent` remain schema facts even if the product decision is to omit their routes from the production target.

Database-only guarantees to carry across (verify against the full migration/catalog inventory before implementation):

| Migration/source | Guarantee that must survive the ORM change |
|---|---|
| `0007_step_identity` | Composite `(instanceId, declarationPk)` relation ensures each workflow step belongs to that exact declaration's workflow instance. |
| `0009_domain_checks` | PostgreSQL CHECK constraints restrict declaration status/type and workflow step status/role to the known domain values. Keep matching DTO/service validation, but leave DB checks as the final integrity boundary. |
| `0010_auth_cutover`, `0014_user_email_normalized_unique` | Provider subject uniqueness and case/trim-normalized email uniqueness cannot be bypassed by concurrent requests or direct database writes. |
| `0012_financial_precision_integrity` | Fail-fast preflight and exact `numeric(19,2)` money; nonnegative declaration/config thresholds, positive maximum, known declaration priority; partial unique indexes for nonempty organization-scoped/global team-member numbers and organization-scoped department codes; append-only declaration audit trigger/function. |
| `0014_identity_link_audit` | Identity-link actor type check and restrictive audit/user references preserve attribution; links cannot be silently deleted with their evidence. |
| `0017_email_outbox` | Email outbox event/status/range/length/consistency checks, dedupe and claim indexes, plus `enqueue_email_notification` function/procedure used transactionally. |
| `0018_uploadedfile_storage_reference`, `0021_attachment_cleanup_outbox` | Attachment metadata uses opaque storage references; cleanup queue restricts reference format/status and enforces durable retry/claim fields. |
| `0001_normalization` through `0012_financial_precision_integrity` | Seven reporting/current-step views: `v_declaration_status_summary`, `v_declarations_monthly`, `v_declaration_type_breakdown`, `v_workflow_current_step`, `v_workflow_step_sla`, `v_counterparty_concentration`, and `v_high_value_declarations`. Query fallbacks are in application code, but view definitions and grants/dependencies remain part of schema deployment. |
| Node transaction/raw-SQL paths | `FOR UPDATE` declaration locks, ordered active-admin locks, conditional approval claims, and `FOR UPDATE SKIP LOCKED` outbox claims are PostgreSQL concurrency behavior, not replaceable by ordinary EF reads followed by writes. Keep such SQL parameterized and narrowly encapsulated. |

`EF Core` configurations can model many ordinary keys/indexes/precision rules; triggers, functions, partial/expression indexes, filtered null semantics, views, and worker claim SQL need explicit SQL migrations/queries. An ORM model snapshot is not proof these objects exist. Add catalog assertions to PostgreSQL migration verification.

- The migration history is versioned through `0026_remove_local_phone_auth` and includes several migrations whose guarantees are not fully represented by Prisma model declarations: expression/partial uniqueness, organization-scoped/global uniqueness behavior, checks, trigger/function, view definitions, and a notification enqueue procedure.
- Seven reporting/current-workflow PostgreSQL views are defined/redefined across migration history. Application code reads these with parameterized SQL and falls back to direct queries/batched computation where applicable.
- `reject_declaration_audit_mutation` plus a database trigger enforce append-only declaration audit history, so this guarantee is not merely application convention.
- `public.enqueue_email_notification` is created by migration `0017_email_outbox`; notification enqueue calls it inside a transaction and is isolated with a savepoint.
- Raw PostgreSQL SQL is required for declaration row locks (`FOR UPDATE`), ordered admin-set locks, `FOR UPDATE SKIP LOCKED` worker claims, workflow queue SQL, some report aggregates, and saved-procedure calls. The current service uses parameterized Prisma SQL for values; unsafe query helper use is limited to internal SQL fragments in reporting views.
- Attachment cleanup and email workers depend on PostgreSQL-specific queue-claim concurrency and stale lease recovery. Replacing these with in-memory hosted queues would change durability and multi-instance behavior.

### Implication for migration ownership

**Recommendation:** use one authoritative versioned SQL migration stream for database evolution during cutover, even if EF Core is selected as the query/change-tracking layer. EF Core migrations can execute explicit PostgreSQL SQL for the constructs it cannot represent, but EF and the Node/Prisma migration stream must not independently apply schema changes to the same environment. Preserve already-applied Prisma migration history and identify a clear baseline/hand-off point for future changes; do not edit historical migrations to make EF’s model appear clean.

This is a recommendation based on verified database behavior, not a final user decision. Before choosing EF-generated migrations as the future owner, prove they preserve the trigger/function/procedure/views, partial and expression indexes, constraints and PostgreSQL lock/queue operations, and establish safe deployment sequencing when Node and ASP.NET overlap.

## 5. Architecture decisions to resolve

| Decision | Current evidence | Recommendation / consequence |
|---|---|---|
| API implementation style | Existing frontend consumes JSON API; target starter uses controllers | Use one consistent ASP.NET Web API style; controllers are a reasonable default for discoverability. Avoid MVC views. |
| Database | PostgreSQL is explicitly the only provider | Keep PostgreSQL; do not copy example SQL Server/SQLite setup. |
| Data-access layer | Prisma currently handles CRUD and raw PostgreSQL; target has no persistence | Recommend EF Core/Npgsql for ordinary CRUD/relationships and explicit parameterized PostgreSQL SQL for row locks, reporting views, queue claims, and procedures. Avoid a generic repository abstraction; preserve transactions and DB behavior. |
| Schema migration owner | Prisma owns current versioned SQL history; target has no migrations | Keep one authoritative SQL migration stream through cutover, preserve applied Prisma history, and do not let Node/ASP.NET independently apply competing migrations. A later owner hand-off needs an explicit baseline and catalog parity. |
| Authentication | Entra/provider-issued RS256 JWT via JWKS | Use ASP.NET JWT bearer validation; no production local password Identity. |
| Nonproduction local login | Node has OTP/password endpoints behind explicit local-only flags; production startup rejects them | Do not port local credentials into production. Prefer the isolated OIDC/JWKS test provider for development/E2E; retain local employee OTP flow only for a confirmed nonproduction requirement. Preserve existing tables/data until inventory/retention is decided. |
| Authorization | Role and scoped object policy both matter | Use role policies plus reusable domain data-scope policies; do not rely only on endpoint roles. |
| API compatibility | Frontend mapper/types depend on response contract | Preserve paths/shapes/statuses initially; version any deliberate change. |
| Background workers | Durable outboxes and separate Compose email profile exist | Keep durable DB outboxes; decide separate worker deployment vs hosted service and avoid two active workers without safe claiming. |
| Attachments | Azurite stores bytes, DB stores references/cleanup tasks | Keep storage separation and opaque references; validate access before storage operations. |
| Workflow rule semantics | Current submit path uses hard-coded rule IDs selected by high threshold; admin UI labels rules conditional but condition/priority are not evaluated | Preserve current threshold route behavior through parity cutover; treat a generic rule evaluator as a separate product/schema change with explicit semantics and migration tests. |
| Upload content validation | Node checks declared MIME and extension, 10 MiB cap, but not file signatures | Keep format/size allow-lists and add signature/content validation in ASP.NET; explicitly test and document rejection of spoofed MIME/extension pairs. |
| Code size | User wants smaller maintainable codebase | Use cohesive modules, DTOs and shared policies; avoid both needless abstraction and controller-as-domain-layer. |
| ASP.NET solution shape | Target is one starter API; backend modules share one PostgreSQL schema and transaction boundaries | Start with one modular API project and domain folders. Split workers/projects only when deployment or ownership needs justify the added surface. |
| API port and proxy | Compose publishes host port 3001; Vite and Nginx proxy to `backend:3001`; ASP.NET image defaults to 8080 | Keep external/dev port 3001 stable initially, map it to the ASP.NET container port or configure Kestrel consistently, and update every health/proxy target together. |
| Runtime target | Target is .NET 10 and sample is .NET 10 | Confirm support lifecycle/deployment runtime before locking package versions. |

### Decision checkpoints

These are timing gates for unresolved choices, not decisions already approved. Use the recommendations above as working defaults only; record the user's decision and evidence in Section 9 before implementation depends on it.

| Settle before | Decision needed | Working default and reason |
|---|---|---|
| Phase 1 host foundation | Runtime lifecycle, Kestrel/container port, OpenAPI exposure, and readiness semantics | Keep the existing public `/api` origin and port 3001; use the target's supported .NET LTS runtime; keep OpenAPI off in production unless explicitly protected; separate liveness from dependency readiness. |
| Phase 2 schema work | EF Core/Npgsql versus a lighter SQL-first data layer; authoritative migration owner; whether Node and ASP.NET overlap on the same database | Working default: one API project with EF Core/Npgsql for ordinary data access and parameterized PostgreSQL SQL for special behavior; one versioned SQL migration stream; allow overlap only with one schema/worker owner and backward-compatible changes. This avoids duplicating CRUD while keeping PostgreSQL-only guarantees visible. |
| Phase 3 identity work | Exact issuer/audience/scope/client validation settings; local-auth fate; which provider-subject linking/provisioning path remains | Production uses provider-issued Entra/OIDC JWTs and local GHE roles; development/E2E uses the isolated test OIDC provider. Retain employee OTP only for a confirmed nonproduction use case, and never transfer ASP.NET Identity/password ownership into production. |
| Phase 5/6 lifecycle and workflow work | API compatibility allowance for behavior fixes; preservation of high-threshold rule 1/2 behavior versus a generic condition evaluator | Working default: preserve current route/body/status behavior except explicitly approved security/integrity hardening; keep the observed threshold routing until a separate product rule specification is approved. Resolve the approval-option response mismatch before DTO freeze. |
| Phase 8/9 storage and worker work | Presence of live local-disk attachment rows; cleanup-worker and email-worker deployment topology; document-protection implementation | Working default: private Azurite with opaque DB references, durable PostgreSQL cleanup/outbox, one active worker owner per queue, and retain the isolated Python encryption helper until an alternative passes PDF/XLSX compatibility and security checks. |
| Phase 11 cutover | External API consumers, deployment environment, rollback triggers, backup/restore owner, and acceptance approvers | Do not retire Node or make irreversible schema changes until traffic, database/blob recovery, observability thresholds, and rollback criteria are agreed and exercised. |

### Proposed target project layout (reviewable starting point, not an implementation commitment)

Keep one Web API project and one test project initially. Use folders as domain boundaries; split another production project only when independent deployment or ownership makes the operational cost worthwhile.

```text
Backend/
  Program.cs                         # host composition and middleware order
  Controllers/                       # Auth, Users, AdminUsers, AdminConfig,
                                     # AdminDashboard, Declarations, Workflows,
                                     # AdminWorkflows, Files, Reports
  Contracts/<Domain>/                # request/response records; no EF entities on wire
  Application/<Domain>/              # cohesive use-case services and validators
  Security/                          # CurrentUserResolver and scoped access policies
  Persistence/
    GheDbContext.cs                  # if EF Core is selected; one context for shared schema
    Entities/                        # persistence types for the 23 existing tables
    ModelConfiguration/              # grouped EF mapping by domain
    PostgreSql/                      # narrow parameterized SQL for locks, queues, views
  Integrations/                      # Azurite, SMTP, Graph, HIS, document protection
  Hosting/                           # health/options and email/cleanup worker registration
Backend.Tests/                       # one API/integration test project initially
```

Keep the number of concepts low: controllers bind/authorize/map HTTP; application services own multi-step domain rules and transactions; shared access policies own reusable scope decisions; `GheDbContext` handles ordinary queries/updates; explicit PostgreSQL query helpers handle constructs EF cannot safely express. Use records/DTOs per request/response where contracts differ, but do not create a generic repository per entity, a mediator/handler per route, or a new project per domain. The test project can contain unit and PostgreSQL/Azurite integration tests until scale justifies splitting them.

For background execution, first try to keep worker implementations in the same assembly and share the existing Compose image. The exact host mode (API-hosted cleanup worker, separately launched email worker, or dedicated worker process) remains open because it affects duplicate delivery, health, shutdown, and scaling; whichever mode is selected, only one migration job should own schema deployment.

## 6. Security and integrity requirements

### 6.1 Verified authorization and data-scope matrix

The Node middleware and route code implement two distinct decisions: authentication/resolution to an active local GHE user, then endpoint role and/or record-level scope. The ASP.NET port should make both visible in policies/application methods; a `[Authorize(Roles=...)]` attribute alone is not equivalent. This matrix captures the behavior verified so far and is a port checklist, not a new access policy.

| Surface | Endpoint-level gate observed in Node | Record/data scope that must also be preserved | Evidence / port note |
|---|---|---|---|
| Authenticated user lookups | Authenticated local user; no general role restriction | Organization, department, manager and cross-user lookup rules depend on route. Non-admin users cannot use query IDs to enumerate another organization; user-by-id is same-org scoped. | `routes/users.ts`; organization tests cover org, manager, department and user lookups. |
| Declaration list and direct ID reads | Authenticated; `/stats` is admin or approver | Lists are org-filtered when caller has an organization; team members see only their declarations; line managers see their department. Direct-ID reads additionally enforce team-member ownership, organization boundary, and line-manager department against the saved declaration snapshot. | `routes/declarations.ts`; `services/declarationAccess.ts`; declaration and organization tests. |
| Declaration create/edit/delete/submit/status | Authenticated; no general role gate on the lifecycle routes | Server derives actor, owner and organization; client cannot assign another organization. Direct mutations check ownership/role as applicable, organization and line-manager department. Draft/Returned and workflow state rules are enforced under a declaration row lock where concurrent evidence or lifecycle changes could invalidate the decision. | `routes/declarations.ts`; regression tests cover spoofing, state, organization reassignment and races. Review every mutation individually during Phase 0 rather than assuming one shared rule. |
| Declaration audit history | Authenticated | Team members are owner-only; organization and line-manager department restrictions apply. Admin can read retained audit events for a declaration deleted from the live table. | `GET /api/declarations/:id/audit` in `routes/declarations.ts`; organization and deletion/audit tests. |
| Workflow pending/queue | Authenticated | Rows are filtered in SQL to the caller’s pending assigned steps and organization; global users with no organization retain the existing cross-org behavior where configured. | `routes/workflows.ts` and queue service SQL; organization tests cover isolation and global HR. |
| Workflow timeline | Authenticated | Admin, declaration owner, or a step assignee may view, subject to organization isolation for non-admins. | `GET /api/workflows/instances/:declarationId`; preserve 403/404 behavior deliberately. |
| Workflow approval | Authenticated, then approver or admin role | Role is insufficient: actor must be the currently pending step assignee; no self-approval; earlier steps must be resolved. Organization and assignment are rechecked while holding the declaration lock and the pending row is conditionally claimed to prevent races. Admin does not bypass assignment. | `POST /api/workflows/approve`; `workflow-e2e`, `workflows`, organization and race regressions. |
| File upload/read/delete | Authenticated; no route-level role gate | Upload requires access to the target declaration. Read requires admin or declaration owner/step assignee, with organization and line-manager-department scope; orphaned files are admin-only. Delete is transactionally checked, owner-only unless admin, limited to Draft/Returned evidence, and queued for storage cleanup. | `routes/files.ts`, `services/declarationAccess.ts`, `files-access-scope.test.ts`, organization and declaration-race tests. |
| Reports and report protection | Report data/export routes require admin or approver; document-protection route requires authentication | Report rows/aggregates are organization-scoped for scoped users; date-range and result caps apply. Password-protection accepts an uploaded document but must not expose the password or bytes in logs/errors. | `routes/reports.ts`; report protection and organization tests. |
| Admin dashboard, users, workflows, system config and organization CRUD | Admin role required; authenticated `/admin/config/public` is an intentional non-admin exception | User mutation guards preserve active-admin access and protect pending workflow assignments/deletion; organization changes must preserve related-data integrity. The public config DTO must not leak admin-only templates/settings. | `routes/admin/**`; focused admin and organization tests. |

`isOutsideOrganizationScope` is deliberately narrower than a universal tenant-deny rule: it denies a mismatch only when both caller and record have non-null organization IDs and the caller is not an admin. Null/global cases therefore need explicit parity tests before changing semantics. `isCrossDepartmentLineManager` applies only to approvers whose position is `Line Manager`, comparing the user’s current department with the declaration’s submission-time snapshot department. Do not replace this snapshot comparison with mutable current employee data during the initial port.

Implementation recommendation: define a small set of reusable application-level checks (current active local user; organization boundary; line-manager snapshot department; owner-or-assignee; workflow actionable assignee) and call them at the use-case boundary after loading the authoritative record. Keep SQL predicates for list/queue filtering so unauthorized rows are never materialized and filtered only in memory. Tests should assert both allowed and denied cases per operation, including the admin-assignment exception, null/global organizations, stale reassignment, and concurrent approval/evidence mutations.

- Validate JWT signature, issuer, audience, lifetime, allowed client and required scope; fail closed when identity configuration is missing or invalid.
- Treat validated provider identity and local GHE user/role data as distinct sources. No client-supplied role, department, organization, priority, status, or owner value can override server decisions.
- Enforce object-level organization, department, manager, assignment, and ownership checks on every relevant read/write, including exports and files.
- Use parameterized EF/LINQ or parameterized SQL; bound page size, request bodies, upload size, report range, and expensive exports.
- Use explicit transaction/locking for approvals, declaration/evidence races, admin overrides, audit writes, and outbox enqueueing where Node behavior requires atomicity.
- Preserve append-only audit, exact cents, DB constraints, numeric ID boundary validation, and stable public declaration references.
- Protect files with private blobs, opaque references, content/size validation, safe response headers, scoped authorization, and durable cleanup retries.
- Keep secrets out of source/appsettings, errors, logs, OpenAPI, health responses, and exception bodies. Validate options at startup and avoid silent production fallbacks.
- Add rate limits to auth, uploads, reports/exports, and global API traffic; configure CORS from explicit origins.
- Review SSRF, SMTP TLS, HIS endpoint allow-listing, seed restrictions, production docs exposure, container user, and dependency updates as part of deployment acceptance.

## 7. Verification gates

Each phase should add or port tests before moving to dependent phases. At minimum:

- ASP.NET unit/API tests for validation, status/error mapping, response contract, authn/authz, org/department/manager scoping, and admin safeguards.
- PostgreSQL integration checks for migrations, constraints, transactions/races, exact money, audit history, outbox claims/retries, and deletes.
- Azurite tests for upload/download/delete, authorization, partial failures, cleanup retries, and stale-lock recovery.
- Differential checks for declaration mapping, workflow decisions/queues, report totals, export protection, and API responses against Node fixtures.
- Operational checks for configuration fail-closed behavior, health, CORS, limits, production OpenAPI posture, Docker non-root runtime, and worker concurrency.
- Frontend end-to-end checks against ASP.NET for sign-in, declaration lifecycle, approvals, admin, reports, attachment flows, and mobile behavior.
- Staging acceptance for Entra, Graph/HIS, SMTP/TLS, Docker/Nginx/networking, monitoring, backup/restore, and rollback.

Do not describe overall migration as complete until production cutover and rollback/retirement gates are verified.

## 8. Open questions

1. Is EF Core/Npgsql the preferred query/change-tracking layer, with versioned SQL migrations authoritative through cutover?
2. Must Node and ASP.NET coexist during rollout? Which service owns migrations, email processing, and attachment cleanup in that period?
3. Is the local employee-code/password/OTP flow needed for a nonproduction use case, or should all environments use Entra plus the isolated OIDC/JWKS test provider? Production local auth is not an option because Node explicitly rejects it at startup.
4. Should email and attachment cleanup workers be separate deployables, hosted services, or a mixed arrangement?
5. Is any production local-disk attachment data still pending migration to Azurite?
6. Is strict API response/status compatibility required for the entire first cutover, or can specific documented changes be coordinated with frontend changes?
7. What environments and release mechanism will perform the rollout, and what is the rollback trigger/window?
8. Which test and acceptance environments are available for Entra, SMTP, HIS, Docker/Nginx, monitoring, and accessibility?
9. Should workflow routing remain the current high-threshold selection of rules 1/2 for the initial port, with generic condition/priority evaluation considered separately?
10. Does any external consumer rely on `DELETE /api/files/:id` or `GET /api/reports/export`, which are not referenced by the current frontend source?
11. Should the ASP.NET admin user API reject unknown non-empty manager references with 400 rather than preserving Node's current null resolution? Should the admin UI's 100-user client-side filter limitation be fixed as part of migration or tracked separately?
12. What operational upper bounds are appropriate for `slaEscalationDays` and `maxDeclarationsPerCounterparty`, given the current API validates nonnegative integers but no explicit maximum?

## 9. Decision and progress log

| Date | Decision/progress | Evidence or follow-up |
|---|---|---|
| 2026-12-02 | Created this plan from repository inspection; no application code changed. Migration goal remains active. | Endpoint inventory, source tree, Prisma schema, target starter, example `Program.cs`/`ApplicationDbContext`, root Compose, and current docs inspected. Open questions remain unresolved. |
| 2026-12-02 | Captured initial endpoint inventory: 58 route/method combinations across auth, declaration, workflow, file, report, user, and admin groups. | Verified with unique-file route scan and compared with frontend API wrappers and `docs/API.md`; exact per-route contracts and authorization matrix remain Phase 0 work. |
| 2026-12-02 | Mapped identity/lookups and declaration lifecycle contracts, key authorization scopes, and declaration locking/audit/outbox requirements. | Verified source route/middleware/service behavior against backend auth, organization, declaration, priority, and race tests. Full DTO extraction and remaining modules are outstanding. |
| 2026-12-02 | Mapped workflow queue, timeline, approval, and workflow-rule contracts, including assigned-user-only admin approval and transactional notification enqueue. | Verified against route/service code, workflow integration/regression test coverage, and frontend workflow wrappers. |
| 2026-12-02 | Mapped file access/upload/delete, Azurite cleanup behavior, report scope/limits, exports, and password-protected document contract. | Verified route/service/config/test evidence; precise report fixtures and target crypto-library selection remain for parity/decision work. |
| 2026-12-02 | Mapped admin configuration/user safeguards, identity audit, durable email delivery, and Graph/HIS ownership/security boundaries. | Verified routes/services, source docs, and focused backend test locations; target worker topology and dev local-auth choice remain open. |
| 2026-12-02 | Audited the PostgreSQL-specific migration boundary: trigger, procedure, reporting views, partial/normalized indexes, check constraints, row locks, queue claims, and SQL aggregates. | Confirmed from Prisma migrations and raw SQL service usage. Recommendation is a single future SQL migration owner; final ORM/migration handoff decision is open. |
| 2026-12-02 | Captured the declaration response DTO field map and distinction between declaration-embedded and workflow-timeline step DTOs. | Verified from `declarationResponse`, `declarationIncludes`, frontend `Declaration`/`UploadedFile`/`WorkflowStep`, and mapper functions; DTO fixture coverage remains a parity-phase item. |
| 2026-12-02 | Recorded a verified admin API contract discrepancy for approval-option create/update response DTOs. | Node returns `{ value, label }`; frontend types expect `{ id, value, label }`; current UI refetches after mutation. Choose strict parity or an intentional coordinated correction before implementation. |
| 2026-12-02 | Inspected the ASP.NET sample and target starter in detail; proposed a single-project modular API as the initial shape. | Sample offers useful DI, EF mapping, and typed-client patterns, but its Identity/SQL Server assumptions and several checked-in security practices do not fit GHE. Target currently lacks auth/persistence/domain middleware. Modular-monolith shape is a recommendation, not yet an implementation decision. |
| 2026-12-02 | Recounted route declarations and reconciled Phase 0 progress notes. | `rg` confirmed 58 method declarations across 10 Node route modules. Corrected a stale declaration DTO note and added a module-by-module contract-baseline checklist; Phase 0 remains incomplete. |
| 2026-12-02 | Expanded the Node-to-ASP.NET source map to individual runtime service modules and operational scripts. | Mapped each `src/services/*.ts` responsibility to a proposed service/policy/adapter and separated seed, worker, migration, verification, and test-provider tools from API runtime code. These boundaries are proposals to validate during implementation, not mechanical file-for-file conversions. |
| 2026-12-02 | Completed the workflow frontend contract comparison and documented the routing-semantics decision. | Verified rule, queue, timeline, and approval DTO use in frontend types/components. Found a stale frontend 204 comment (Node returns 200 JSON) and a UI label/runtime mismatch: stored condition/priority do not drive the Node submit routing. Recommend preserving current threshold behavior in the initial port; generic evaluation remains an open product decision. |
| 2026-12-02 | Compared files/reports routes with frontend services and report UI; recorded a file-validation hardening item. | Frontend source has no file-delete or server-XLSX-export call, while Node routes provide both; retain until external consumers are ruled out. UI creates report XLSX/PDF locally and calls server password protection. Upload currently checks declared MIME/extension, not signatures; target should validate content with explicit compatibility tests. |
| 2026-12-02 | Mapped admin user and organization request/response contracts against the current React admin UI. | Captured CRUD schemas, user DTO derivation, status/error outcomes, manager/organization guards, identity-link 204 behavior, department auto-creation, and the UI's first-100 client-side filter limit. Unknown manager references currently resolve to null; propose explicit rejection as a compatibility-reviewed integrity fix. |
| 2026-12-02 | Captured system configuration request/response contracts and identified unbounded integer inputs. | Verified authenticated-public versus admin-only DTOs, monetary bounds/cent precision, five-event JSON-string template validation, dropdown compatibility route, frontend type/use, and missing-config 404 behavior. Candidate integer bounds need DB/operational review before selecting values. |
| 2026-12-02 | Mapped deployment and CI cutover touchpoints from Compose, container files, workflows, frontend proxies, and deployment docs. | Root Compose uses backend:3001, PostgreSQL 16, Azurite 3.38, an email-worker profile, and a read-only attachment migration profile; ASP.NET container defaults to 8080/non-root. Added explicit port/proxy, one migration owner, worker ownership, test-provider, CI, docs, backup, and rollback tasks to Phases 1/11. |
| 2026-12-02 | Added a route-family authorization matrix separating role gates from per-record scopes. | Verified Node auth middleware, route guards, declaration access helpers, workflow assignment/locking, file owner/assignee/delete rules, and focused organization/file/workflow tests. Exact parity still requires a per-route review in Phase 0; null/global organization behavior is intentionally called out. |
| 2026-12-02 | Added phase-specific exit gates for host, schema, identity, admin, declarations, workflow, reports, attachments, email, and HIS work. | Each gate names observable parity/security/deployment evidence required before calling that phase complete. Phase 0 contract baselining and Phase 11 production cutover/rollback remain outstanding; no implementation is implied. |
| 2026-12-02 | Source-traced a possible workflow-rule edit/submission race and added a transaction-snapshot requirement to the ASP.NET workflow phase. | `createWorkflowSteps` and rule resolution read before the submission transaction, while admin rule-step guards run before their update transaction. This is a plausible race from code ordering, not a reproduced incident; a PostgreSQL concurrency regression is now an exit-gate requirement. |
| 2026-12-02 | Reconciled Phase 0 progress wording and the latest local-auth migration against the current tree. | Migration `0026_remove_local_phone_auth` drops only `User.phoneNumber`; local-auth routes and challenge/event models remain. Updated the inventory note to distinguish mapped contracts from the still-missing exhaustive per-method fixture matrix. |
| 2026-12-02 | Added phase-linked decision checkpoints for the remaining architecture choices. | Each unresolved choice now has a latest decision point and a preliminary recommendation; all remain unapproved until recorded as a user decision. |
| 2026-12-02 | Added the complete 23-model persistence inventory and the critical migration-only PostgreSQL guarantee map. | Model names were enumerated from `schema.prisma`; SQL constraints, partial indexes, append-only trigger, enqueue procedure, seven views, composite FKs and locking/claim patterns were cross-referenced to migration files. Full catalog parity still requires database-backed verification during implementation. |
| 2026-12-02 | Added a compact target folder/class layout to make the single-project recommendation reviewable. | Proposed one API project plus one test project, domain folders, one PostgreSQL context, narrow SQL/integration boundaries, and no generic repository/mediator layer. Worker host mode remains open. |
| 2026-12-02 | Reconciled local employee authentication, Entra bearer auth, and the isolated test provider. | Verified backend `LOCAL_AUTH_ENABLED` production startup guard, frontend `VITE_ENABLE_LOCAL_AUTH` gate, Compose default, and distinct stub OIDC flow. Recommendation is no production local credentials and test OIDC for dev/E2E; nonproduction local employee OTP remains an explicit decision. |

