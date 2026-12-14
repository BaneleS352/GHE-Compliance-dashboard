# ASP.NET Backend Architecture Audit

**Status:** Phases 0-14 are recorded as implemented and CI-verified (latest recorded CI run 48271894239 passed all four jobs at commit `841980f8`). This review found that the retired operator preflight scripts for SMTP, HIS, OIDC, email database, and Azurite checks have no current replacements; Phase 15 tracks restoring that capability. Real provider/deployment acceptance remains external.
**Reviewed:** 2026-12-09
**Scope:** ASP.NET host composition, API request paths, authentication and authorization, PostgreSQL schema and ownership, transaction boundaries, background workers, integrations, and the verification surface. The review applies the application-audit, database-normalization, OpenID integration, and documentation workflows.

## Purpose and authority

This report is the active ASP.NET backend audit and verification plan. It records current implementation, historical compatibility decisions, and external acceptance still outstanding. Remediation through Phase 14 is recorded as complete; Phase 8 defines additional automated verification, and Phase 15 tracks the newly identified operator-tooling gap.

`Backend/` and its migrations are authoritative for API and database behavior. `docs/ARCHITECTURE.md` describes the intended boundaries. `docs/CODEBASE-AUDIT-CLEANUP.md` tracks broader repository cleanup; this report owns the backend architecture findings below. The migration plan is historical evidence for the Node-to-ASP.NET transition, not a current architecture specification.

Database rollout classification: production and shared databases contain authoritative compliance history and must use additive, reconciled migrations; the local `ghe_compliance` database is disposable development state and may be rebuilt. The public `Declaration.id` business reference must remain stable; the internal numeric `declarationPk` is an implementation key. No production data was changed for this audit.

## Current architecture

- `Backend/Program.cs` composes the ASP.NET host, auth, controllers, data source, OpenAPI, middleware, rate limits, storage, and hosted workers.
- Controllers provide HTTP binding and response contracts. Domain behavior and SQL operations live primarily in `Backend/Services/`.
- PostgreSQL access uses a pooled singleton `NpgsqlDataSource`, with operation-scoped connections and explicit transactions. SQL migrations are embedded and applied by the separate `--migrate` job.
- Authentication validates provider-issued bearer tokens. The API resolves local user roles and record scope from PostgreSQL rather than trusting mutable role claims in tokens.
- Email delivery and attachment cleanup are hosted services in the API process. PostgreSQL outboxes coordinate their work across API instances.
- `IAttachmentStorage` separates file-service behavior from the current Azurite adapter. Production storage remains undecided.

The direct SQL approach is deliberate: the schema and behavior depend on PostgreSQL features including row locks, `SKIP LOCKED`, views, triggers, and exact decimal storage. The current audit does not recommend adding an ORM or generic repository layer.

## Runtime and identity trace

The SPA uses MSAL's `PublicClientApplication`, Authorization Code with PKCE, and its `sessionStorage` cache. It acquires an access token for the configured API scope and sends it in the `Authorization` header. The API validates the provider token's signature, issuer, audience, lifetime, RS256 algorithm, `oid`, `iat`, allowed `azp`, and required `scp` value in `OidcBearerRegistration`. `CurrentUserContext` resolves the validated object ID and configured issuer to the local user row. The local row supplies current active state, role, organization, department, and manager data; the API then applies record and workflow scope in services.

This establishes the code path from token to API authorization. It does not prove Entra tenant registration, production redirect/logout behavior, consent, key rotation, or the visible browser recovery journey. The fixture OIDC provider and mocked SPA authentication tests verify application plumbing only.

### Logging parity and the reported local symptom

The retired Node host used Morgan to write one completion line per HTTP request with method, status, response time, and request ID; it deliberately omitted the URL and query string. It also logged startup/shutdown, sanitized server errors, fixed OIDC diagnostic stage/outcome/reason codes, and worker errors as structured JSON. It did not log request or response bodies, bearer tokens, claims, credentials, or raw upstream errors.

The local fixture host binds both the OIDC endpoint and the email-capture HTTP endpoint even when the SMTP certificate is absent. On this Windows host, the configured excluded TCP range `55412-55511` includes the default fixture ports `55439` and `55444`; attempting to bind them fails with `SocketException (10013)`. `dev.bat` dummy-user mode now overrides those URLs to `55139` and `55144`, and points both the backend OIDC settings and Vite test-provider proxy at the same OIDC URL. CI and Playwright defaults are unchanged.

Dummy-user mode must also seed the deterministic local accounts and link their test OIDC subjects to the same configured issuer. Without that step, `/api/auth/me` correctly returns `403 identity_not_provisioned` even though the test token is valid. `dev.bat` now runs the fixture seed after migrations only in explicit dummy-user mode; this resets deterministic demo records and is limited to the disposable local development database.

ASP.NET already registers `RequestContextMiddleware`, which emits a structured `ILogger` Information event after each request, and the Development host config enables Information logs with the simple console provider. `ExceptionMappingMiddleware` and both workers also emit sanitized warning/error events. Therefore, the absence of an HTTP completion event does not by itself prove the ASP.NET logger is disabled. The latest report says Vite's `/api` target matches the configured `GHE_BACKEND_URL` (`http://localhost:3001`), but the backend's actual output still says it listens on `http://localhost:5175`. Those are different facts: Vite's startup diagnostic only compared two configuration values and did not probe the backend listener. `dev.bat` set `ASPNETCORE_URLS=http://localhost:3001`, but `dotnet run` loaded the `http` launch profile from `Backend/Properties/launchSettings.json`, whose `applicationUrl` overrides that setting and binds to 5175. The proxy request therefore never reaches ASP.NET, so no backend request log is expected. The launcher now uses `--no-launch-profile` so the advertised 3001 binding is honored, and the Vite message explicitly says a configuration match does not verify that the backend is listening.

The plan adds parity verification for logs that are easy to miss: application authentication diagnostics currently have no documented ASP.NET equivalent to the Node stage/outcome/reason event, and log output needs a test proving that request completion, auth failures, exceptions, and worker failures reach the configured Development sink without exposing sensitive data.

Local employee-code/password/OTP authentication is a separately validated nonproduction path. Startup rejects `LOCAL_AUTH_ENABLED` in Production. The path remains appropriate for local/test use while its production exclusion and role resolution continue to be regression-tested.

## Database normalization and integrity review

The checked-in SQL stream defines a normalized relational model with separate organization, department, team, user, counterparty, declaration, detail/snapshot, workflow definition/execution, file, audit, and outbox records. It uses a text public declaration reference alongside numeric internal keys, `numeric(19,2)` for money, scoped uniqueness, checks for key value vocabularies, and database-backed append-only declaration audit history. `DeclarationAuditEvent` deliberately has no parent or actor foreign keys so retained evidence survives deletion; `IdentityLinkAudit` retains restrictive user foreign keys. These are intentional historical/retention decisions, not accidental denormalization.

A read-only catalog check against the disposable local PostgreSQL database found 30 successful migration rows, 31 public tables/views, 28 foreign keys, and 25 check constraints. This confirms the current local schema was created; it does not validate populated-data reconciliation, production catalog state, or every invalid-write case.

### Compatibility review scope (2026-12-09)

Compared the retired route/service/operational-script source retained at `main:NodejsBackend/src/` with the current ASP.NET controllers/services/workers, fixture host, available scripts, and deployment configuration. The review covered auth/local auth, Graph/HIS staff and manager synchronization, declaration lifecycle, workflow queue/approval, report routes, file upload/download/delete, admin user/config/workflow routes, email and attachment outbox workers, provider-verification scripts, `.env.example`, `docker-compose.yml`, and `dev.bat`. This is source-level evidence; no production provider or browser session was exercised. Declaration, workflow, report, file, and admin route families retain their route surface in the current controllers and have existing contract/browser/database coverage recorded in `docs/ASP.NET-MIGRATION-PLAN.md`; that does not replace the remaining golden DTO/binary fixtures and external acceptance listed there.

### P2 — Organization consistency was not uniformly enforced by the database (remediated)

**Evidence:** The live catalog and `0006_numeric_keys.sql` show individual foreign keys from `User.departmentId` to `Department.id`, `User.teamId` to `Team.id`, and `User.organizationId` to `Organization.id`. They do not enforce that the user's department belongs to the same organization, or that the team belongs to that department. Likewise, `Declaration.organizationId` and `Declaration.declarerUserId` are independent foreign keys. `AdminUserService` validates manager and department organization relationships on its API write path, but those service checks do not constrain direct SQL, fixtures, or future writers.

**Impact:** Valid individual references can still form contradictory cross-organization relationships. Those rows can distort authorization joins, reporting, and manager/declarer scope if written outside the currently checked service path.

**Remediation:** Migration `0027_organization_integrity.sql` adds the approved department and manager invariants while retaining the recorded null/global rules. `PostgresSchemaTests.Organization_integrity_constraints_reject_invalid_direct_writes` covers positive and negative direct writes. The implementation record includes the disposable seeded-database preflight result.

**Compatibility constraint:** Do not impose a universal organization equality rule without reviewing global users/counterparties, admin-created declarations, manager assignments, and existing null organization semantics. The current authorization policy intentionally treats some null/global cases as in-scope and has unit tests for that contract.

## Findings

### P1 — Outbox workers kept transactions open during external I/O (remediated)

**Evidence:** `EmailOutboxWorker.ProcessBatchAsync` begins a transaction before selecting rows and sends each email before committing the batch ([EmailOutboxWorker.cs](../Backend/Hosting/EmailOutboxWorker.cs)). `AttachmentCleanupWorker.ProcessBatchAsync` similarly performs blob deletion before committing its transaction ([AttachmentCleanupWorker.cs](../Backend/Hosting/AttachmentCleanupWorker.cs)).

**Impact:** SMTP and blob calls can take seconds or fail slowly. During that time, database connections and row locks remain held. Email batches are processed sequentially, so a batch can keep the transaction open across multiple network timeouts. This raises lock duration and connection-pool pressure as work volume or API instance count grows.

**Remediation:** Both workers now claim due rows and persist a lease in a short transaction, commit before provider I/O, then record success/retry with compare-and-set completion. Existing integration coverage is listed in the implementation record; Phase 8 expands failure-path and contract coverage.

**Acceptance evidence:** Add integration coverage proving that another worker can claim unrelated rows during slow I/O, that a crashed worker's lease is recovered, and that successful external work is recorded safely after the claim transaction has ended.

### P1 — General worker failures were silently swallowed (remediated)

**Evidence:** Both hosted-service loops catch `Exception` without logging or emitting a health signal ([EmailOutboxWorker.cs](../Backend/Hosting/EmailOutboxWorker.cs), [AttachmentCleanupWorker.cs](../Backend/Hosting/AttachmentCleanupWorker.cs)). The outbox records row-level retry state, but that does not expose failures that occur before or outside row processing, such as database connection failures.

**Impact:** A worker can repeatedly fail while the API remains healthy, with no operational signal to distinguish idle work from broken work. Troubleshooting depends on inspecting database state and may miss failures that never reach a row update.

**Remediation:** Sanitized structured logs, aggregate `WorkerStatus`, `/api/health/workers`, and OpenTelemetry instruments are implemented. Phase 8 adds a test collector and executable alert-rule checks; production routing and threshold acceptance remain external.

**Acceptance evidence:** Simulate database and provider failures; verify sanitized logs and observable unhealthy/degraded worker state while the API continues to serve requests.

### P2 — The sign-in Graph/HIS sync did not apply profile fields (remediated)

**Evidence:** `StaffProfileSyncService` applies HIS-owned profile fields for linked OpenID users on `/api/auth/me`, using the stored employee code when no Graph token is sent. Local-auth queries and reconciles HIS data before issuing OTP. SalaryManager entity code is preferred over the line-manager code for `User.managerId` and the existing pending-approval notification path.

**Impact:** HIS owns employee name/code, department, position, branch/organization, employment status/type, termination date, and the resolved SalaryManager relationship. The application owns role, `isActive`, identity links, team membership, workflow permissions, declarations, and approval history. The opt-in flag has been removed; configured HIS reconciliation runs as part of sign-in.

**Recommended change:** Continue verifying this path against production-like HIS and Entra staging, including failure behavior, SalaryManager identity resolution, and notification delivery. Do not update role, `isActive`, identity links, or unrelated application data from HIS.

**Acceptance evidence:** Contract tests for matching, mismatched, missing, and unavailable Graph/HIS records, plus a database assertion for each field that is expected to change.

### P1 — First-time Entra login could not provision or safely link a local user (remediated)

**Historical evidence:** The supplied 403 log matched the earlier code path: `AuthController.Me` required a local user before calling staff sync, while retired Node allowed `/api/auth/me` alone to invoke verified Graph/HIS onboarding. Other protected routes continued to require a provisioned account.

**Remediation:** `AuthController.Me` now checks for a local link and invokes `StaffProfileSyncService.ProvisionAsync` only for an authenticated unknown subject on `/api/auth/me`. Provisioning validates Graph `oid`, uses Graph `employeeId` for the allow-listed HIS lookup, safely links one eligible same-organization employee or creates a least-privilege `teamMember`, and keeps every other route fail-closed.

**Verification evidence:** The implementation record reports `StaffProfileSyncTests` for create/link/idempotence/conflict/concurrency plus `ApiHostTests` proving the route boundary and rejected-token behavior. Real Entra/Graph/HIS configuration and SPA consent/recovery remain staging acceptance, not proven by fixture tests.

### P2 — Local-auth rate-limit behavior changed across the port (remediated)

**Historical evidence:** Node used independent 10-per-15-minute start and verify IP buckets and reset both after successful verification, reset completion, and enrollment. The first ASP.NET port shared one policy across all five routes and did not reset after success.

**Remediation and verification:** `LocalAuthAttemptLimiter` now has separate start/verify buckets and success-reset behavior. `LocalAuthAttemptLimiterTests` and the latest documented controller-level coverage verify independence and resets. State is process-local, matching the retired limiter's instance scope; deployments with multiple API instances should account for that behavior when setting operational expectations.

### P2 — HIS manager resolution no longer provisioned the manager account (remediated)

**Historical evidence:** The old port only linked an existing local manager, unlike Node's verified HIS-driven approver creation/update behavior. That could leave employee manager relationships unresolved and alter workflow assignment/notifications.

**Remediation and verification:** The current profile sync provisions or updates a same-organization approver from the verified HIS manager record, preserves admin role, and rejects unsafe inactive/ambiguous/cross-org/email-conflict matches. The implementation record reports tests for provisioning, conflict cases, and concurrent creation. Production HIS data and actual workflow routing remain external acceptance.

### P2 — Recovered worker leases did not consume the bounded attempt budget (remediated)

**Historical evidence:** The ASP.NET port initially incremented attempts only after completed failures, allowing repeated abandoned claims to bypass the retry ceiling.

**Remediation and verification:** Both claim queries now increment `attemptCount` atomically, including recovered leases, and stop claiming at the cap. `WorkerOutboxTests` covers repeated abandoned claims and a successful final allowed claim. The email path remains at-least-once across an external send/database-acknowledgement crash boundary.

### P2 — SMTP implicit-TLS configuration was not honored (resolved by explicit protocol retirement)

**Historical evidence:** Node supported implicit TLS via `SMTP_SECURE=true`; the initial ASP.NET sender only supported STARTTLS, while the sample environment still suggested the old option was active.

**Remediation and verification:** The current application rejects `SMTP_SECURE=true` and port 465 with a clear startup message, and the obsolete setting has been removed from `.env.example`. STARTTLS remains certificate-validated and is covered by SMTP sender configuration/failure tests and the browser suite using the trusted .NET inbox certificate. Deployments that previously required implicit TLS must move to a supported STARTTLS relay.

### P2 — Compose dropped the HIS branch-to-organization mapping (remediated)

**Historical evidence:** Compose initially omitted `STAFF_BRANCH_ORG_MAP`, so containerized HIS profile sync and local-auth provisioning could not map branch values to local organizations.

**Remediation and verification:** Compose now forwards the setting. `StaffOrganizationMap` is the shared validated parser used by profile sync and local provisioning; malformed maps are rejected and the mapping is required when staff sync is enabled. `StaffOrganizationMapTests` and the implementation record verify configuration behavior. A live deployment still needs its approved branch mappings and external HIS acceptance.

### P2 — Downstream Graph/HIS and Entra behavior remains provider-unverified

**Evidence:** The implementation validates issuer, audience, signature, lifetime, client, and delegated scope, and validates the Graph object ID before making the HTTPS/allow-listed HIS request. The API and SPA tests use local fixtures or mocks. The identity contract lists staging Entra verification as outstanding.

**Impact:** Source and fixture evidence cannot establish real tenant metadata, registered reply/logout URIs, Graph delegated consent, `azp`/`scp` claim shape for the configured app registrations, production JWKS rotation, or real HIS allow-list behavior.

**Recommended change:** Keep the current fail-closed token boundary. Phase 8 requires comprehensive deterministic contract tests for provider responses, failure handling, configuration validation, and SPA login recovery. Before production acceptance, verify actual Entra registrations, redirect/logout URLs, consent, conditional access, key rotation, and live HIS behavior in staging. Never use a fixture as evidence of provider configuration.

**Acceptance evidence:** Record tenant/app registration identity (without secrets), tested redirect URLs and scopes, token claim checks, user cases, request IDs, and staging outcome in the release acceptance record.

### P2 — Retired provider and storage verification tools have no current equivalent

**Evidence:** The retired Node scripts provided separate operator checks: `verify-smtp.ts` checked configuration, DNS, TCP connectivity, SMTP greeting/TLS/auth, and offered an explicit opt-in test send; `inspect-staff-api.mjs` made bounded HTTPS HIS lookups and inspected response shape; `verify-oidc-config.ts` compared backend/SPA settings and checked Entra discovery/JWKS, redirect/scope configuration, and a noninteractive authorization response; `verify-email-database.ts` read-only checked the outbox procedure signature and required columns; and `verify-azurite.ts` checked local attachment-storage connectivity. The current repository has .NET fixtures for OIDC, HIS, and SMTP plus migration/backup scripts, but no operator CLI that probes configured external providers or verifies Azurite and the live email database contract. `dev.bat` checks whether Azurite's TCP port is open, which does not validate the blob API, connection string, or configured container. `docs/ASP.NET-MIGRATION-PLAN.md` already records these scripts as operator checks to retain, yet `docs/SETUP.md` and `docs/OPERATIONS.md` contain no replacement commands.

**Impact:** Local fixture success cannot establish that the configured Entra tenant, HIS endpoint, SMTP relay, or email outbox schema is reachable and correctly configured. Without stage-specific preflight, operators have to reproduce the checks manually and can mistake a mock-provider pass for real deployment acceptance.

**Recommended change:** Restore these as read-only-by-default .NET CLI or PowerShell diagnostics under Phase 15. Keep diagnostics separate from the API and from fixtures. SMTP send must require an explicit flag and recipient; HIS must match the retired Node `inspect-staff-api.mjs` behavior by printing the response shape and full body for an explicit lookup while hiding auth values; OIDC diagnostics must not redeem authorization codes or emit tokens; database inspection must never enqueue email; Azurite verification should perform a non-destructive authenticated service/container check rather than only testing a port. Keep verified TLS, configured host allow-lists, bounded timeouts, and clear fixture-versus-staging evidence labels.

**Acceptance evidence:** Fixture-backed tests cover successful checks and representative configuration, timeout, TLS, redirect, auth, malformed-response, schema-drift, and Azurite authorization failures. Documentation gives exact commands and states which checks are read-only, which (if any) contact live providers, and what they cannot prove. Staging results are recorded separately without secrets or PII.

### P2 — Windows Event Log write failures can obscure request failures locally

**Evidence:** During local route diagnostics, the Windows Event Log provider reported access denied while the exception middleware attempted to log an endpoint exception. The secondary `AggregateException` obscured the original exception in the local console output. Error logging occurs in `ExceptionMappingMiddleware`; request completion logging occurs in `RequestContextMiddleware`.

**Impact:** On Windows environments without permission to write to the `.NET Runtime` event source, an error path may produce noisy secondary failures and make the original request failure harder to diagnose. This was observed in the local development environment; it is not evidence that all deployments have the same provider configuration.

**Recommended change:** Configure Development logging to use console/debug providers without requiring Event Log privileges, or ensure provider failures cannot escape the logging pipeline. Keep the production logging provider and access policy explicit in deployment configuration.

**Acceptance evidence:** Run a Development error-path request under a standard non-elevated Windows account and confirm the original sanitized error is returned while diagnostic output remains available.

### P2 — Logging parity and reachability diagnostics are not verified end to end

**Evidence:** ASP.NET has console/debug providers in Development, request completion logging in `RequestContextMiddleware`, sanitized error logging in `ExceptionMappingMiddleware`, and warning logs in its workers. The retired Node baseline additionally recorded explicit startup/shutdown and safe authentication stage/outcome/reason events. The reported Vite diagnostic said its target matched `GHE_BACKEND_URL` on port 3001, but the actual backend listener remained on port 5175 because `dotnet run` applied the launch profile after `ASPNETCORE_URLS` was set. Thus the request did not reach ASP.NET. The diagnostic compared configuration values but did not verify an open listener.

**Remediation and remaining verification:** `dev.bat` now passes `--no-launch-profile` so its `ASPNETCORE_URLS=http://localhost:3001` setting is honored. The Vite diagnostic now clarifies that matching `GHE_BACKEND_URL` only confirms configuration equality, not that a process is listening. Preserve structured request-completion logging (method, status, elapsed time, request ID) and safe authentication diagnostic events. Keep URLs/query strings, request/response bodies, tokens, claims, employee identifiers, email addresses, credentials, and raw upstream messages out of logs. Verify the corrected local startup end to end; if a request reaches the backend and still produces no completion event, diagnose the logger/provider pipeline separately.

**Acceptance evidence:** A `WebApplicationFactory`/capturing-provider test observes a successful request completion event, auth failure reason code, sanitized exception event, and worker failure event, all with request correlation and no sensitive values. A development configuration check verifies Vite proxy target and backend URL compatibility and produces a clear diagnostic for a mismatch. A corrected local request reaches the backend and emits its completion event.

### P2 — Best-effort failures and generic API errors can hide actionable causes

**Evidence:** Some paths intentionally suppress failures to preserve the primary operation. For example, `NotificationService.QueueNotificationSafelyAsync` rolls back an email enqueue savepoint and catches both PostgreSQL and general exceptions without logging a reason or recording a durable enqueue-failure signal. HIS/Graph profile enrichment maps multiple HTTP, transport, timeout, malformed-payload, and mapping outcomes to `null`/skipped results; those outcomes are intentionally optional for sign-in, but current callers and diagnostics do not consistently distinguish them. `ExceptionMappingMiddleware` maps many uncaught client errors to `{"error":"Invalid request"}` and unexpected failures to `{"error":"Internal server error"}`, so the request ID is useful for correlation but the response may not tell a caller what safe next action to take. These patterns are not all defects: some fallback behavior is deliberate, and detailed provider/database messages must not be exposed to clients.

**Impact:** Workflow decisions may succeed while notification enqueue silently fails; optional upstream enrichment may appear as a successful sync without indicating that it was skipped; and clients/operators can have difficulty separating invalid input, unavailable dependencies, configuration problems, and unexpected server faults. Conversely, returning raw exception/provider detail would disclose sensitive information.

**Recommended change:** Inventory every broad catch, ignored return, nullable fallback, and best-effort side effect. For each, classify it as expected fallback, retryable failure, terminal failure, or programming/system failure; document whether the primary request succeeds; and ensure an appropriate safe signal exists in logs, metrics, durable state, or an explicit response. For notification enqueue, preserve transaction isolation but emit a sanitized event with request/declaration correlation where safe, event type, stable error class/SQLSTATE, and whether retry/reconciliation is possible; never log recipient or template content. For HIS/Graph, retain optional sign-in behavior but return an explicit internal outcome (updated, unchanged, skipped with reason) and expose only a safe status/code in diagnostics/profile metadata if the existing API contract permits. For HTTP errors, keep stable machine-readable error codes and request IDs, add field-level validation details where safe, and provide actionable but non-sensitive messages for known dependency/configuration cases. Keep unexpected 500 bodies generic and keep stack traces, SQL text, secrets, tokens, PII, and raw upstream messages in neither client responses nor routine logs.

**Acceptance evidence:** Tests inject failures into notification enqueue, HIS/Graph, database access, validation, and unexpected code paths. They assert the primary operation's documented success/failure semantics, a sanitized observable signal for every swallowed failure, stable error code/status/request ID for client-visible failures, useful validation messages, and no sensitive values in logs or responses. A static review/test inventory accounts for all broad catches in services, workers, middleware, and controllers; each remaining silent fallback has an explicit rationale and test.

## Strengths and constraints to preserve

- The API and deployment-time migration job have separate ownership; API startup does not silently mutate schema.
- Migration names and checksums are validated before applying new SQL, protecting established database history.
- Authorization derives roles and record scope from local persisted data. Controller authorization is supplemented by service-level scope checks.
- SQL is parameterized. Multi-step declaration, workflow, and file operations use explicit PostgreSQL transactions and row locks where invariants require them.
- The attachment storage interface gives the system a provider seam without coupling file authorization to blob URL handling.
- The project intentionally uses one backend assembly. Current evidence does not show that splitting it into multiple deployable services would reduce coupling; a service split would add deployment and data-consistency costs.
- Stable public declaration IDs are separated from numeric relational keys; this is part of the API compatibility contract.
- Manager relationships have one persisted `User.managerId`; historical manager names live in declaration snapshots.
- Audit retention, identity-link history, exact money precision, and append-only rules are encoded in PostgreSQL, not only in UI behavior.
- Provider roles are not treated as application permissions; the local user row is re-read for authorization.

## Verification status

| Check | Status | Evidence/limit |
|---|---|---|
| Source review of host, authentication, persistence, workers, integrations, and core database constraints | Complete | Read current implementation, embedded migration stream, API/identity/schema docs, fixtures, and relevant tests. |
| OIDC design-to-code review | Complete at source/test level | MSAL and API validation path traced. Tenant registration, live Graph consent, and real provider key rotation remain unverified. |
| Application user-journey review | Partial by design | Backend and auth route contracts reviewed; no browser-visible workflow is claimed as verified by this backend architecture audit. |
| Disposable local PostgreSQL catalog inspection | Passed (read-only) | 30 completed migrations, 31 public tables/views, 28 foreign keys, and 25 checks. Does not prove populated production data compatibility. |
| Local Development Swagger/OpenAPI smoke check | Passed after route correction | `/swagger`, `/swagger/`, and `/openapi/v1.json` returned HTTP 200 on port 5175. This is a narrow local check, not a full API journey. |
| Backend, frontend, browser, migration-ownership, and disposable restore CI | Passed | Latest recorded CI run 48233310919 at `22842b68`; see implementation record. Does not establish live provider or production operations acceptance. |
| Follow-up automated contracts requested in Phase 8 | Planned | Add deterministic Graph/HIS and SMTP contract cases, executable telemetry alert-rule tests, and backup/restore failure-path checks. |
| Production Entra/Graph/HIS, SMTP, storage, and operational acceptance | Not verified | Requires approved staging providers and production-like configuration, live collector routing, and production backup/restore evidence. |

## Remediation order

The order below deliberately puts data invariants and durable work ownership before operational hardening. Do not combine the proposed database constraints or worker rewrite into one large release: each phase has its own failure modes and rollback boundary.

### Phase 0 — Confirm policy and deployment boundaries

1. Use the legacy Node organization rules in the matrix below as the compatibility baseline. Have the database/domain owner confirm proposed deviations and decide whether each invariant belongs in a database constraint or an authoritative write service.
2. Restore the legacy `/api/auth/me` profile synchronization behavior unless the product owner explicitly approves a behavior change.
3. Use the retired workers' polling, batch, lease, retry, and attempt defaults as initial compatibility values. Operations still needs to set health semantics and alert thresholds from service objectives and actual volumes. Keep `/api/health` as liveness; decide whether separate readiness/health should expose database and worker status.
4. Keep production data-preserving. No table rebuild, public declaration ID change, migration-history rewrite, password/token cutover, or bulk data cleanup is in scope for this plan.

**Exit criteria:** decisions are recorded in this plan or explicitly marked deferred with an owner; no unresolved null/global rule is encoded as a universal tenant constraint.

### Phase 1 — Enforce organization relationship invariants

**Relationship review matrix**

| Relationship | Current representation | Design decision required |
|---|---|---|
| User → Organization | `User.organizationId` FK | Legacy allows `NULL` organization for global HR/admin users. Preserve unless access policy changes. |
| User → Department | Independent `User.departmentId` and `User.organizationId` FKs | Legacy resolves departments by both name and effective organization; normal global-user writes do not link an organization-scoped department. Enforce at every write boundary or with a constraint preserving null/global cases. |
| User → Team → Department | `User.teamId` FK and `Team.departmentId` FK | The Node baseline did not enforce a composite team/department/organization invariant. Define the intended rule before adding constraints. |
| User → Manager | `User.managerId` self-FK | Legacy requires equal organizations when both parties are scoped. A null organization on either side, or an unresolved manager, is allowed. |
| Declaration → Declarer | Separate `Declaration.organizationId` and `declarerUserId` FKs | Legacy derives scope from caller; non-admins cannot spoof another organization. Admins may choose an organization, including for another declarer; the Node route did not enforce declarer/scope equality. Confirm this admin workflow before constraining it. |
| Declaration → Counterparty | Counterparty may have null organization | Legacy resolves by exact organization, including `NULL`; it never reuses another organization's same-name counterparty. Global rows are allowed. |
| Declaration read scope | Declaration organization may be `NULL` | Legacy treats a row as outside scope only when both caller and declaration are scoped and differ; null/global cases remain in-scope under that policy. |
| Workflow HR assignments | Workflow rule and assignee keys are independently constrained | Legacy prefers same-org HR, then global HR, then any global approver, and finally any HR approver. The last fallback can cross organizations; preserve only if accepted, otherwise remove as a deliberate security-policy change. |

**Implementation steps:**

1. Inspect writers and readers in `AdminUserService`, `HisStaffProvisioningService`, `DeclarationService.Write.cs`, `DeclarationService.Mutations.cs`, workflow services, `Tools/GheFixtures`, and integration test setup. Capture each current validation and its user-facing error. Keep authorization checks in services even after adding database constraints so requests receive useful 4xx responses.
2. Add read-only reconciliation queries to `Tests/Integration/PostgresSchemaTests.cs` or an operator script. Return counts and stable row identifiers for violations of confirmed rules; do not log employee names, email, or other PII. Run against a disposable database first, then a production snapshot with database-owner review.
3. Classify rows against the compatibility rules above. Do not auto-reassign users, declarations, counterparties, or workflow owners. A blanket composite FK may reject intentional NULL/global or admin-created relationships; prove semantic compatibility before adding one.
4. Add API-level checks to every active write path and align seed/fixture writers. Centralize the rule where multiple services share it; keep route/controller logic thin. Add a database-constraint error mapping for the named constraints so concurrent invalid writes become stable domain errors rather than generic 500s.
5. Add a new forward-only migration after `0026_remove_local_phone_auth.sql`; never edit an applied script. Prefer composite FKs/checks for simple same-org relationships, with supporting unique keys where PostgreSQL requires them. Use `NOT VALID` followed by a separate validation migration only when it materially reduces deployment locking; review this runner's per-migration transaction and production table size before choosing the rollout. Keep global nullable cases intentional rather than relying on accidental composite-FK null semantics.
6. If a rule cannot be represented safely with FK/check constraints, document the single authoritative service invariant and enumerate every writer. Consider a trigger only when bypassing the service boundary is a real supported path and the invariant cannot be enforced declaratively.
7. Add direct PostgreSQL negative tests for invalid relationship pairs and positive tests for every approved null/global exception. Add API cross-org tests for list, detail, update, submit/status, workflow, file download/delete, and report/export routes. Add race coverage where a relationship can change between authorization and mutation.

**Verification commands:** `dotnet test Tests/Tests.csproj -c Release --filter Category=Database`, then the full backend suite; apply the entire migration chain to a fresh PostgreSQL database and assert constraint definitions in `PostgresSchemaTests`. Shared-database verification must additionally record preflight counts, backfill/reconciliation outcomes, and validated-constraint state. Do not claim a clean compile as migration proof.

**Rollback boundary:** Before production migration, preserve a restorable database snapshot. Prefer forward correction if a constraint definition is wrong. Do not drop/rewrite migration history or silently weaken constraints during rollback; coordinate application write validation with the migration rollout.

**Exit criteria:** all approved invariants are enforced or explicitly owned by one service boundary; invalid direct SQL writes fail for database-enforced rules; allowed global/cross-org cases still work; no existing row is changed without a reviewed reconciliation.

### Phase 2 — Shorten outbox transactions and formalize leases

**Files:** `Backend/Hosting/EmailOutboxWorker.cs`, `Backend/Hosting/AttachmentCleanupWorker.cs`, outbox SQL in `Backend/Services/NotificationService.cs` and `Backend/Services/AttachmentCleanupQueue.cs`, migrations only if the existing lease columns are insufficient, and PostgreSQL integration coverage.

1. Extract a small claim operation per worker. In a short transaction, select due rows with `FOR UPDATE SKIP LOCKED`, mark them `processing`, set `lockedAt` and a unique per-claim `lockedBy` token, return only the bounded work payload, and commit before touching SMTP or blob storage. The current schema has `lockedAt`/`lockedBy`; reuse those fields if they are sufficient rather than adding a lease table by default.
2. Perform one external operation (or a deliberately bounded number) outside the transaction. Start with one-row claims to make a lease's age predictable; increase bounded concurrency only after measurement. Ensure the SMTP/Azure operation has a timeout compatible with the lease. Renew leases only if a supported operation can legitimately outlast the lease.
3. Record success/retry/failure in a short transaction with a compare-and-set predicate on row ID, `status='processing'`, and the claim token. A stale worker must not overwrite a newer worker's state. Keep exponential retry bounds and max-attempt behavior.
4. For blob deletion, preserve idempotency: deleting an already missing blob should complete cleanup. For email, retain and document at-least-once delivery; SMTP cannot guarantee exactly-once after a send succeeds but before the DB acknowledgement commits. Do not claim duplicates are eliminated.
5. Make shutdown cancellation deliberate: stop claiming new rows, bound in-flight calls, and avoid using an unbounded `CancellationToken.None` unless the operation is intentionally allowed to finish after host shutdown.
6. Add controllable fake SMTP/storage adapters or test seams to pause/fail external calls. Verify multiple workers can claim disjoint rows while one provider call is blocked; verify process failure after claim releases work after lease expiry; verify a late worker cannot update a lease it no longer owns; verify retries and terminal failure states.

**Exit criteria:** no network call occurs while a database transaction is open; claims are durable and bounded; stale recovery and compare-and-set behavior pass PostgreSQL race tests; existing retry/retention/API behavior is preserved.

### Phase 3 — Make worker failures observable without leaking data

**Files:** both hosted workers, a small shared worker-status/health abstraction if needed, health mappings in `Backend/Program.cs`, deployment/operations docs, and worker tests.

1. Replace empty catch bodies with structured logs containing worker name, safe event ID, exception type, and an allow-listed provider/SQL error code. Never log exception messages from SMTP/HIS/provider responses, message body, email address, access token, credential, or blob reference.
2. Keep row-specific transient errors in outbox fields; use an operational error counter for batch-level failures such as database connectivity. Avoid writing a new error row to the same unavailable database.
3. Track last successful poll, last batch completion, consecutive batch failures, pending/failed row counts, and lease recoveries. Expose aggregate health only; do not include queue payloads or user-identifying data.
4. Preserve `/api/health` as liveness. If operations needs readiness, add a separate readiness endpoint/health check with explicit policy for disabled optional email, unavailable blob storage, and database outages. Do not make an intentionally disabled integration look unhealthy.
5. Test disabled workers, idle queues, transient DB/provider failures, max-attempt exhaustion, recovery, and sanitized logs. Confirm an outage is visible to operators while liveness still answers.

**Exit criteria:** operators can distinguish idle, degraded, and failed workers; tests prove logs/health do not expose secrets or payloads; optional integrations follow documented readiness semantics.

### Phase 4 — Restore the legacy Graph/HIS sync contract

**Decision first:** either (A) implement profile synchronization or (B) retire the ineffective sign-in call/marker. Do not leave a successful timestamp that implies fields were refreshed when they were not.

**Option A implementation:**

1. In `StaffProfileSyncService`, retain the existing identity chain: validated API `oid` must equal Graph `/me.id`; use Graph `employeeId` only to query the approved HTTPS/allow-listed HIS host. Do not match accounts by email or display name.
2. The current SQL selects the matching `User.id` but does not compare it with `localUserId` before updating the caller's sync timestamp. Change the lookup to include the matched ID, organization, employee code, and fields approved as HIS-owned; require the matched ID to equal the authenticated `localUserId` and organization rules to match Phase 1. If it resolves to another local user, treat this as an identity conflict and do not update either account.
3. Apply the legacy field ownership: HIS owns name, employee code, department, position, branch/organization, employment status/type, termination date, and a safely resolved manager. The application owns role, `isActive`, identity link, team membership, workflow permissions, declarations, and approval history. The old flow did not use HIS email to link accounts; retain Entra contact email unless a separately approved contract changes this.
4. In one short DB transaction, update only approved changed fields and `staffProfileSyncedAt`; record an audit event if the regulated profile-change policy requires it. Do not hold the transaction open during Graph/HIS requests.
5. Give optional upstream failures an explicit outcome and safe telemetry. Define whether identity mismatch blocks `/api/auth/me` or preserves login but records a sync failure. Test that policy; avoid silently returning success for mismatches.

**Compatibility details:** the legacy flow used a separate delegated Graph token with `User.Read` for `/api/auth/me`, compared Graph `/me.id` with the validated API-token `oid`, and used Graph `employeeId` to query HIS. HIS host and branch-to-organization mapping were explicit allow-listed configuration. HIS no-match/incomplete/upstream failures were optional enrichment; identity mismatch or unsafe mapping remained blocking.

**Verification:** contract tests for Graph object mismatch, missing employee ID, HIS timeout/redirect/invalid record, local user mismatch, org mismatch, successful changed/unchanged values, disabled feature, and token redaction. Verify SPA consent scopes match this inherited contract.

### Phase 5 — Make Development logging resilient on Windows

**Files:** `Backend/Program.cs`, `Backend/appsettings.Development.json`, logging configuration/tests, and local setup docs.

1. Configure Development logging explicitly to use console/debug sinks without requiring write access to the Windows `.NET Runtime` Event Log source. Keep Production provider selection separate and explicit.
2. Do not suppress the application error log wholesale. Ensure the original sanitized exception type and request ID still reach a working sink. If generic custom providers remain possible, isolate provider failure so it cannot replace the request response.
3. Add a WebApplicationFactory test with the Development logging configuration and an intentional unhandled endpoint/test exception. Assert the response remains the sanitized JSON contract, the request ID is returned, and logging failure does not abort the connection.
4. Re-run the `/swagger`, `/openapi/v1.json`, health, and not-found smoke checks under a standard non-elevated Windows account. Confirm 404/500 response behavior and that logs remain useful.

**Exit criteria:** local Windows developers need no administrative Event Log permission; error handling retains the original failure context without returning sensitive exception data.

### Phase 6 — Complete the OIDC/Entra verification boundary

No weakening of the current provider validation is recommended. Extend evidence around the existing MSAL and JWT boundary instead.

1. Keep separate settings for authority, issuer, API audience, allowed SPA client IDs, and required delegated API scope. Verify production values against actual signed access tokens; do not put a SPA scope URI where the API audience belongs.
2. Add/extend automated token-boundary tests for wrong issuer/audience, invalid signature, expired token, unrecognized signing key, missing `oid`/`iat`, untrusted `azp`, missing required `scp`, JWKS/metadata timeout or malformed response, and resulting 401 versus retryable 503 behavior. Continue to assert disabled/unlinked local users and role changes are resolved from PostgreSQL.
3. Retain MSAL Authorization Code with PKCE, library-managed `sessionStorage`, silent API token acquisition, explicit interaction-required recovery, and sign-out cleanup. Test reload, expired session, multiple cached accounts, and logout in the browser against the ASP.NET API.
4. The legacy contract used tenant-specific `OIDC_AUTHORITY`/`OIDC_ISSUER`, API app ID as `OIDC_AUDIENCE`, SPA app ID in `OIDC_ALLOWED_CLIENT_IDS`, and exposed scope `access_as_user`; SPA scope was `api://<api-app-id>/access_as_user`. Redirect defaulted to page origin, which had to exactly match a registered URI. The only documented Graph permission was delegated `User.Read`. Verify actual registrations, redirect and post-logout URIs, audience/scope, client allowlist, consent and conditional access in staging; capture non-secret `iss`, `aud`, `azp`, `scp`, `oid`, `iat`, and expiry evidence; test disabled/unlinked accounts and key rotation; test the approved HIS hostname, TLS, redirect denial, and upstream failure behavior. These contract examples are not evidence of accepted staging/production configuration.
5. Keep fixture results and staging Entra results in separate columns of the release record. A local JWKS provider proves token plumbing only; it does not prove tenant registration or provider consent.

**Exit criteria:** automated negative token tests pass; a real staging user completes login, token renewal, API authorization, and logout; no token/secret appears in logs, browser custom storage, or API responses; downstream consent is approved.

### Phase 7 — End-to-end and documentation closeout

1. Exercise representative user journeys: sign in and load `/api/auth/me`; list/create/edit/submit a declaration; approve/return/resubmit; upload/download/delete an attachment; access audit history; view/export scoped reports; perform admin changes; verify failure recovery and cross-organization denials.
2. Run the database-only suite, full .NET suite, frontend typecheck/unit/quality/build, and Playwright suite against the ASP.NET API with PostgreSQL, Azurite, and the .NET fixtures. Record exact commands and whether any tests were skipped.
3. Verify clean PostgreSQL migration/seed/start behavior and, separately, populated-database upgrade/reconciliation. Include catalog assertions for all accepted org constraints and retained audit rows.
4. Test multiple API instances for outbox claim exclusivity and recovery. Test live Entra/Graph/HIS and SMTP only in approved staging; do not describe local fixtures as production verification.
5. Update `docs/ARCHITECTURE.md`, `docs/SCHEMA.md`, `docs/IDENTITY-CONTRACT.md`, `docs/HIS-PROFILE-SYNC.md`, `docs/SETUP.md`, and `docs/TEST-COVERAGE-GOAL.md` only after implementation evidence exists. Keep this audit as the active plan and mark each item implemented, verified, deferred, or blocked with evidence.

**Definition of done:** all P1 findings are fixed and covered by regression tests; P2 database/sync/provider questions are resolved or explicitly accepted by their owners; shared-data migrations are reconciled and rollback boundaries documented; full CI and required staging checks are recorded; current architecture docs match the runtime.

### Phase 8 — Complete all test-verifiable acceptance work

This phase is in scope and should be completed without production credentials. Use deterministic local fakes, fixtures, and disposable PostgreSQL. Tests prove application behavior and tooling behavior; they do not claim that real provider registrations or production operations are accepted.

1. **Graph/HIS contracts:** Expand `StaffProfileSyncTests` to cover successful field-by-field mapping; unchanged-profile idempotence; Graph timeout, 401, malformed response, missing `employeeId`, and `oid` mismatch; HIS no-match, 401/403, 429, 5xx, timeout, TLS/redirect rejection, malformed/ambiguous/incomplete payloads; invalid branch/department mapping; email and employee-code ownership conflict; manager missing/ambiguous/cross-org cases; optional-upstream versus blocking-identity outcomes; and token/PII-safe logs. Assert both HTTP outcome and persisted database state, including fields that must remain unchanged. Use a fake `HttpMessageHandler` or fixture endpoint and never send traffic to a live HIS from CI.
2. **Entra/OIDC and SPA recovery:** Extend `OidcTokenBoundaryTests` and browser tests around metadata/JWKS timeout, malformed metadata/key sets, rotation from old to new key, unknown key, cache refresh, clock skew/expiry, and exact `iss`/`aud`/`azp`/`scp` checks. Add SPA tests for reload, expired token, multiple cached accounts, interaction-required recovery, cancelled interaction, sign-out cleanup, and Graph consent/token acquisition failure. Assert no access token enters API response bodies, logs, or non-MSAL browser storage. Use the in-process OIDC provider only; label its evidence as fixture-level.
3. **SMTP and attachment provider contracts:** Add a local test SMTP server (or deterministic `IEmailSender` fake for unit tests plus a protocol-level test server integration) to verify successful delivery, TLS/auth configuration, connection/greeting/socket timeout, transient and permanent SMTP failure classification, retry schedule, max-attempt exhaustion, sanitized logs, shutdown cancellation, and operator recovery. Add attachment-storage contract tests for success, already-missing blob idempotence, transient/permanent failure, retry exhaustion/recovery, and cancellation. No test sends real email or accesses production storage.
4. **Telemetry and alert rules:** Add an in-process OpenTelemetry `MeterListener` or test exporter to assert worker instruments and labels for poll success/failure, queue completion, retries, exhaustion, lease recovery, and disabled configuration, without sensitive labels. Check in executable alert-rule definitions for no successful poll within a configured interval, sustained worker failure/degraded state, oldest queue age/depth, and exhausted rows. Run rule tests against synthetic metric samples for firing, recovery, and disabled optional integrations. Keep thresholds clearly marked as test defaults pending operational SLO approval; do not call the production collector verified.
5. **Backup/restore automation:** Extend `scripts/rehearse-backup-restore.sh` and its CI job to cover backup command failure, truncated/corrupt dump, restore failure, wrong database target protection, restored schema/data assertions, and migration-runner adoption of the restored database. Ensure failures stop the script, preserve the original exit code, clean only its disposable resources, and redact credentials from output. Run only against CI-created disposable databases; record the tested PostgreSQL major version. This remains a scripted rehearsal, not production restore acceptance.
6. **CI gate and evidence:** Make each case above a required CI job or required step in the existing backend/database/browser jobs. Publish concise test summaries and retain sanitized logs/artifacts. Do not add flaky live-network dependencies. Run the full .NET, frontend, Playwright, database lifecycle/migration, alert-rule, and backup/restore gates; record commit and CI run here.

**Exit criteria:** every listed contract and failure case has a deterministic automated test; alert rules pass firing/recovery fixtures; backup/restore failure modes fail safely and success restores the expected schema/data; the full required CI run is green. Real provider registration, live delivery, production alert routing/thresholds, and production backup/restore remain separate external acceptance items.

### Phase 9 — Verify Node-compatible backend diagnostics

1. Keep Development console/debug logging active at Information level and verify ASP.NET request completion events include method, status, elapsed time, and `X-Request-Id` correlation without including the URL/query string.
2. Add structured authentication diagnostics with fixed stage/outcome/reason fields for token parsing, issuer/audience/signature/client/scope validation, local-user resolution, and Graph/HIS handoff. Never include token text, claims, user identifiers, or raw provider response/error text.
3. Add structured startup/shutdown events and verify exception and worker logs reach the expected Development sink. Preserve provider-isolation behavior so logging failures cannot replace an API response.
4. Add logger-capture tests for request completion, representative authentication failures, unhandled request failures, and worker failures; assert request IDs and sensitive-data redaction. Extend the local dev startup check or documented diagnostics to compare the Vite `/api` target with the backend listening URL.
5. Reproduce the reported case with frontend proxy target `http://localhost:3001` and backend at `http://localhost:5175`, assert the diagnostic identifies the mismatch, then configure matching ports and assert `/api/auth/me` reaches the backend and emits a request log. Keep this check local/fixture-based; it must not require real Entra credentials.

**Exit criteria:** developers can distinguish proxy reachability failures from logger failures; request/auth/exception/worker events are visible in the configured sink, correlated, and sanitized; the development port mismatch has an actionable diagnostic and a regression test.

### Phase 10 — Eliminate unexplained silent failures and improve safe error guidance

1. Search service/controller/worker code for broad `catch` blocks, discarded exceptions, ignored booleans/nulls, and best-effort operations. Create a review matrix with operation, intended fallback, user-visible result, retry/reconciliation path, and observable signal. Include notification enqueue, HIS/Graph enrichment and provisioning, attachment persistence/deletion, export/document protection, and shutdown cleanup.
2. For every intentional best-effort operation, preserve the primary transaction semantics but record a sanitized structured outcome and aggregate metric or durable retry/reconciliation state. Do not turn optional email/HIS/attachment work into a user-facing failure unless the product contract requires it. Ensure cancellation during host shutdown is distinguished from an operational failure.
3. Define response behavior for expected failure classes: validation, unauthenticated/unlinked/forbidden identity, conflict, rate limit, dependency unavailable, upstream rejection, and unexpected server error. Return stable error codes and request IDs. Add field-level validation errors for correctable input; keep the generic safe 500 contract for unknown failures and avoid leaking infrastructure details.
4. Add tests for swallowed notification enqueue errors and every optional upstream fallback, verifying the main operation outcome and observable reason. Add response contract tests for representative 400/401/403/404/409/413/429/502/503/500 cases, including useful client guidance, stable codes, request correlation, and redaction of SQL, stack traces, tokens, PII, and raw provider messages.
5. Maintain an allow-listed diagnostic vocabulary. Logs/metrics may include operation name, fixed stage/reason code, safe event ID, status class/SQLSTATE, duration, retry count, and request ID where appropriate; never include payloads, employee identifiers, email addresses, tokens, credentials, raw SQL, or raw exception messages.
6. Make the catch/fallback review matrix part of code review guidance and add focused tests whenever a new broad catch or best-effort path is introduced. A broad catch with no rationale, safe signal, or test is a release blocker.

**Exit criteria:** all broad catches and silent fallbacks are accounted for; each has explicit semantics and safe observability; callers receive actionable stable errors for known correctable/dependency cases; unexpected failures remain sanitized; the full response and fault-injection suite passes.

### Phase 11 — Restore safe Entra first-login provisioning parity

**Files:** `Backend/Controllers/AuthUsersController.cs`, `Backend/Security/` identity resolution, `Backend/Services/StaffProfileSyncService.cs` (or a dedicated onboarding service), identity-link/user SQL and constraints, auth diagnostics, and backend/API tests.

1. Keep normal authentication fail-closed. Add an explicit `/api/auth/me` onboarding branch that runs only after bearer-token validation and only when the validated issuer/object ID has no local link. Do not add an unknown-user bypass to general authorization middleware or any other endpoint.
2. Refactor provisioning so it does not require a pre-existing local user ID. Separate verified identity resolution from profile enrichment, and return typed outcomes such as existing user, safely linked user, created user, optional HIS unavailable/no-match, identity mismatch, ambiguous employee, conflict, and invalid mapping. Map these to stable response codes and safe diagnostic reason codes.
3. Preserve the identity chain: the API token's validated issuer/object ID is authoritative; Graph `/me.id` must equal its object ID; Graph `employeeId` is the sole HIS lookup key; HIS is HTTPS and host-allow-listed. Do not use email, display name, or an unverified client claim to identify or link a person. The delegated Graph token remains separate from the API bearer token.
4. For account linking, require one active, eligible, currently unlinked local employee whose exact employee code and approved organization mapping match the verified HIS result. For account creation, follow the legacy minimal-profile behavior only for the explicitly permitted optional-HIS outcomes documented in `docs/HIS-PROFILE-SYNC.md`; assign `teamMember` and no workflow/admin privileges. Never overwrite role, active state, identity ownership, or existing profile values through an ambiguous match. If the precise old fallback differs from the current docs/tests, reconcile the compatibility contract before implementation.
5. Make identity-link creation and any user provisioning atomic and concurrency-safe using the unique issuer/subject constraints and a short transaction. Handle a concurrent winner by reloading the newly linked account and applying the same checks; do not create duplicate users or links. Keep Graph/HIS network I/O outside the transaction.
6. Only after a successful existing/link/create outcome, resolve the local user and continue the regular `/api/auth/me` response and optional HIS-owned profile sync. Optional HIS enrichment failures must be distinguishable from identity verification failures. Return actionable safe 403/409/503 guidance as appropriate, with request ID; do not expose provider payloads or secrets.
7. Add deterministic API/service/database tests for new user creation, unique safe linking, existing account, duplicate code, already-linked subject/person, inactive account, organization mismatch, Graph `oid` mismatch, missing employee ID, HIS 404/503/timeout, invalid/ambiguous mappings, repeated login, simultaneous first login, and rollback on partial failure. Assert role and application-owned fields remain unchanged and diagnostics contain no token, employee code, email, or raw upstream error.
8. Add route-boundary tests proving valid unknown identities can only reach the explicit `/api/auth/me` onboarding logic; all other protected routes remain 403, and invalid/expired/wrong-issuer tokens never trigger Graph/HIS calls or create records. Verify the SPA's Graph consent/token acquisition flow requests the configured delegated `User.Read` scope and has a clear recovery path when consent or Graph access is unavailable.

**Exit criteria:** a valid first-time Entra user completes `/api/auth/me` through a unique verified link or an allowed least-privilege creation path; repeated/concurrent login is idempotent; ambiguous or conflicting identities fail closed; other routes preserve default deny; no sensitive data enters logs or API errors; all automated tests pass. Real Entra/Graph/HIS acceptance remains a separate staging gate.

### Phase 12 — Resolve local-auth limiter and HIS manager protocol differences

**Files:** `Backend/Program.cs`, `Backend/Controllers/LocalAuthController.cs`, rate-limit infrastructure/tests, `Backend/Services/StaffProfileSyncService.cs`, `Backend/Services/HisStaffProvisioningService.cs`, workflow routing/notification tests, and deployment guidance for proxy/IP handling.

1. Record an explicit decision for local-auth limiter compatibility. If restoring Node behavior, define separate per-IP start and verify partitions: start covers `/local/start` and `/local/forgot-password`; verify covers `/local/verify`, `/local/forgot-password/verify`, and `/local/enroll`. Preserve the 10 requests per 15 minutes limit for each bucket.
2. On successful login verification, password-reset verification, and enrollment, reset both buckets for the request's resolved client IP, matching the legacy behavior. Failed attempts, validation failures, and merely issuing a challenge must not reset either bucket. Keep a stable 429 response and ensure requests from one IP cannot bypass policy with spoofed forwarded headers.
3. Decide whether to restore verified HIS manager provisioning or formally retain the recorded simplification. The decision must specify whether a missing HIS manager is created, the role needed to act as workflow approver, same-organization restrictions, and fallback behavior when HIS is unavailable or reports no match.
4. If restoring provisioning, extract a dedicated operation that can safely verify and map a manager record without requiring an existing local user ID. Perform HIS I/O outside the DB transaction; then atomically recheck uniqueness/email ownership, update or create an active same-organization approver account with `managerId` relationships, preserve existing admin role and application-owned account controls, and handle concurrent creation by reloading the unique winner. Do not infer identity from name/email.
5. Verify the manager `managerId` reaches the intended workflow step assignee and notification recipient. If upstream failure is optional, keep the employee login/profile outcome explicit and confirm the documented fallback does not silently route to an unauthorized or cross-organization approver.
6. Add focused limiter and database/workflow tests for every case in the two findings above. Add safe diagnostics for fixed outcome codes only; do not log IPs beyond the existing operational policy, employee codes, email, Graph/HIS payloads, or raw provider errors.
7. Update the legacy decision list and implementation record with the selected behavior and evidence. Keep real HIS acceptance separate from deterministic fixture tests.

**Exit criteria:** local-auth request budgets and resets match an explicitly approved contract; manager provisioning or its replacement fallback is explicitly approved, same-organization safe, race-tested, and verified through workflow assignment and notification behavior.

### Phase 13 — Preserve bounded outbox attempts and SMTP transport modes

**Files:** `Backend/Hosting/EmailOutboxWorker.cs`, `Backend/Hosting/AttachmentCleanupWorker.cs`, `Backend/Hosting/IEmailSender.cs` and SMTP implementation, configuration validation in `Backend/Program.cs`, `docker-compose.yml`, `.env.example`, operations/deployment docs, and worker/SMTP tests.

1. Define attempt-count semantics as a count of provider operations claimed, including expired leases, matching the retired worker behavior. Increment atomically with claim so competing workers cannot consume multiple attempts for one row. Preserve a compare-and-set claim token for completion and prevent reclaim once the cap is reached.
2. Decide how to handle a final claim that completes successfully versus one abandoned by process failure. Keep successful completion valid; exhausted abandoned work must leave a durable state and safe error code that operators can reconcile.
3. Add email and attachment tests that repeatedly claim, abandon, recover, and reclaim rows through the attempt boundary. Cover crash before provider I/O, crash after side effect but before DB acknowledgement, stale-token completion, multi-worker contention, exhausted-row health/metrics, and attachment deletion idempotence. Keep the email duplicate-delivery semantics explicit.
4. Decide whether implicit TLS remains supported. If yes, use a maintained SMTP implementation that supports both implicit TLS and STARTTLS, with certificate validation enabled. If no, remove `SMTP_SECURE` from examples/config surfaces and document the required provider migration; do not silently ignore it.
5. Wire the selected SMTP mode consistently through root `.env`, Compose, `dev.bat`, fixture setup, and runtime validation. Reject invalid combinations at startup with safe configuration messages.
6. Use the local .NET SMTP fixture with a trusted test certificate to verify each supported mode and failure behavior. Do not treat browser email capture alone as proof of protocol negotiation or real-provider acceptance.

**Exit criteria:** repeated worker crashes cannot bypass the configured attempt ceiling; last-attempt and stale-lease semantics are tested for both workers; SMTP mode is either supported end to end or explicitly removed with clear startup/configuration behavior; protocol tests pass without disabling TLS verification.

### Phase 14 — Forward and validate HIS organization mapping in Compose

**Files:** `docker-compose.yml`, HIS configuration validation/startup diagnostics, `Backend/Services/StaffProfileSyncService.cs`, `Backend/Services/HisStaffProvisioningService.cs`, deployment docs, and HIS fixture/configuration tests.

1. Forward `STAFF_BRANCH_ORG_MAP` from the root deployment environment into the ASP.NET backend container. Keep the root `.env` as the operator-facing source and do not bake organization mappings into the image.
2. Parse the mapping once through shared validated configuration. Reject malformed JSON, empty branch/short-code values, and mappings whose organization short code does not exist when HIS sync or local-auth provisioning is enabled. Keep disabled optional integrations from blocking ordinary API startup if the deployment intentionally disables them.
3. Surface a safe fixed reason code for missing/invalid mapping so optional profile sync does not look like success; keep user responses sanitized and do not include branch names or raw configuration values in logs.
4. Add configuration tests and an API/service integration test using the HIS fixture to prove the selected branch maps to the intended organization in Compose-equivalent configuration. Verify a missing/unmapped branch fails or skips exactly as documented.
5. Update `.env.example`, setup, deployment, and operations docs together if the variable's required/optional behavior changes.

**Exit criteria:** Compose passes the configured map into the API; invalid or absent required mappings are diagnosable before they cause silent field omissions or failed staff provisioning; the HIS fixture proves organization mapping end to end.

### Phase 15 — Restore operator preflight for SMTP, HIS, OIDC, email storage, and Azurite

**Files:** a new `Tools/GheDiagnostics` .NET CLI or maintained `scripts/verify-*.ps1` commands; `docs/SETUP.md`, `docs/OPERATIONS.md`, `docs/IDENTITY-CONTRACT.md`, and `docs/HIS-PROFILE-SYNC.md`; diagnostic tests using `Tools/GheFixtures` and Azurite; and the deployment acceptance record.

1. **SMTP preflight:** Read the same backend configuration as the API. Validate required values and supported TLS mode; report DNS, TCP, greeting, TLS certificate validation, and optional SMTP AUTH stages with fixed error codes and safe troubleshooting hints. Default to no email. Require `--send-test` plus an explicit recipient to test relay acceptance; never print credentials or message content.
2. **HIS preflight:** Port the retired `NodejsBackend/src/scripts/inspect-staff-api.mjs` behavior: support employee code/id, email, and name lookup parameters; print the request URL, whether auth was sent (never its value), HTTP status, content type, recursive response field paths/types, and the complete JSON response (or raw non-JSON body). The lookup is read-only and must be explicitly supplied, except for the existing `STAFF_API_EMAIL` fallback. This diagnostic intentionally prints the selected HIS record's PII to the operator console so the response can be inspected; do not run it into shared logs or CI output. Keep HTTPS, configured host allow-list, verified TLS, redirect rejection, and bounded timeout. Do not hardcode the former UAT host as a production allow-list.
3. **OIDC preflight:** Load backend and SPA configuration using their actual file precedence. Compare authority/issuer, API audience, allowed SPA clients, required delegated scope, redirect settings, and frontend scope. Probe discovery metadata/JWKS with verified TLS. A noninteractive authorization probe must state that `login_required` is expected and does not prove user consent or token issuance. Never redeem an authorization code or print tokens. Any optional Graph app-registration inspection must require separately approved credentials and keep them out of process output.
4. **Email database contract:** Add a read-only check for the configured database connection, expected `EmailOutbox` columns, and `enqueue_email_notification` procedure signature. Do not call the procedure or enqueue a row; keep schema changes in the deployment migration job.
5. **Azurite preflight:** Verify the configured connection string, authenticated blob-service call, and expected container access without uploading or deleting user data. Keep any create/delete probe in a disposable test container with an explicit opt-in.
6. Use bounded timeouts, safe stage/reason codes, nonzero exit status for failed required checks, and actionable hints. Suppress raw SMTP replies, SQL/provider errors, tokens, and credentials. HIS is the deliberate exception to response redaction: its response body and selected query are printed for the explicitly requested lookup to match the retired operator script. Distinguish invalid local configuration, provider rejection, and network outage.
7. Test diagnostics against local fixture endpoints for success, timeout, TLS failure, redirect, auth rejection, malformed OIDC metadata/JWKS, HIS response-shape errors, email database contract drift, and Azurite authorization failure. Update setup/operations instructions with exact commands and label fixture evidence separately from staging acceptance.

**Exit criteria:** SMTP, HIS, OIDC, email schema, and Azurite can be preflighted from the ASP.NET checkout; HIS reports the complete response for an explicit operator lookup as the Node script did; email schema inspection is read-only; test email and destructive storage probes are opt-in; fixture tests require no live tenant/production provider; external acceptance remains recorded as a separate staging activity.

**Parity and coverage review (2026-12-10):** compared against `main:NodejsBackend/src/scripts/inspect-staff-api.mjs`, `verify-smtp.ts`, `verify-oidc-config.ts`, `verify-email-database.ts`, and `verify-azurite.ts`. HIS remains an inspection tool: HTTP success determines the request result, while response shape and full body are displayed to diagnose missing/null fields; it does not enforce the profile-sync schema. SMTP test sending remains opt-in. Its prior `rejected_0` result was EOF incorrectly represented as an SMTP code; the command now reports the SMTP stage and uses the `ehlo_tls` negotiation after STARTTLS before AUTH or MAIL FROM. The user's `sender_rejected_503` output exposed the missing second EHLO; the fix compiles, but no repeat live send was made. OIDC's first .NET PASS was materially narrower than the Node verifier and incorrectly treated `interaction_required` as expected no-session. The implementation now ports required setting checks, backend/SPA authority/scope/allow-list/redirect comparisons, scope format and GUID audience comparison, client-secret detection, PKCE request parameters, callback validation, authorization error classification, and optional Graph registration verification. Operator documentation maps stages and limits. Email DB inspection is documented as column/procedure-name verification only; Azurite checks service/container access without blob mutation. The CLI build is the requested implementation verification; test suite execution remains separate.

## Legacy decisions and remaining owner inputs

The retired Node.js backend and its docs answer several behavior questions. Treat these as the ASP.NET compatibility contract unless an owner approves a deliberate change:

- `/api/auth/me` synchronizes HIS-owned profile fields and can perform verified first-login provisioning/linking. The onboarding exception is limited to this route; other protected routes remain fail-closed. Phase 11 records the tests and the remaining real Entra/Graph/HIS acceptance boundary.
- Local-auth routes use distinct start and verify IP budgets and reset both after successful verification/reset/enrollment, matching the retired route protocol. Phase 12 records the process-local limiter scope and tests.
- HIS manager resolution provisions or refreshes a same-organization approver account from the verified manager record, preserving an existing admin role and rejecting unsafe matches. Phase 12 records the implementation and tests.
- Email and attachment workers increment attempts at claim time, including recovered leases, so repeated abandoned claims reach the configured retry ceiling. Email remains at-least-once across a send/acknowledgement crash boundary; Phase 13 records the recovery semantics.
- ASP.NET supports certificate-validated STARTTLS and explicitly rejects `SMTP_SECURE=true`/port 465. Implicit TLS support was retired as an explicit configuration decision; Phase 13 records the behavior.
- Compose forwards `STAFF_BRANCH_ORG_MAP`, and the shared parser validates the map used for HIS-to-organization resolution; Phase 14 records the mapping tests.
- Organization semantics are in the Phase 1 matrix: scoped manager equality when both are scoped; organization-scoped department resolution; nullable global users/counterparties and unscoped declarations; exact-organization counterparty lookup; caller-derived declaration scope with admin override; and the historical HR fallback that can choose cross-organization HR. Confirm only the flagged policy choices before enforcing new database constraints.
- Retired worker defaults were email poll 5 seconds, batch 10 (maximum 20), lease 15 minutes, five attempts, exponential retry from 30 seconds capped at one hour; attachment cleanup used poll 5 seconds, batch 10, lease 15 minutes, five attempts, retry from 5 seconds capped at six hours. Both used short claim transactions, external I/O after commit, compare-and-set completion, and sanitized structured logs. These are implementation defaults, not measured service objectives or alert thresholds.
- Identity config was tenant/app-registration driven: API audience was the API app ID; the allowed client was the SPA app ID; exposed API scope was `access_as_user`; Graph delegated `User.Read` served profile sync. Redirect defaulted to page origin and required an exact registered URI. The old UAT HIS hostname and `BET` branch mapping were examples, not production approvals.
- The old deployment guide used additive forward-only migrations and application/config rollback; application rollback did not require schema rollback. It recommended database backups but did not specify migration-specific table sizes, lock budget, maintenance window, RPO/RTO, or a tested restore point.

The following remain deployment/owner inputs because source and automated tests cannot establish them:

- Operations owner: production health/metrics and paging thresholds for queue age/depth, last successful poll, exhausted rows, and provider/database failures, based on service objectives and observed volumes. Phase 8 will test example rule behavior but cannot select accepted production SLOs or prove routing.
- Identity/deployment owner: accepted staging/production tenant and app IDs, exact redirect/post-logout URLs, Graph consent, HIS hosts/credentials, and branch-to-organization mappings.
- Database/deployment owner: production table sizes and anomaly counts; acceptable lock duration; migration window; backup snapshot and restore point; and production restore acceptance. Phase 8 tests the rehearsal script against disposable databases; set limits and verify the real restore path in the target environment.

## Implementation record (2026-12-08)

Owner decisions applied: the retired backend's behavior is the compatibility baseline; `/api/auth/me` profile synchronization is restored; worker defaults use the retired values; `/api/health` stays liveness; all migration work is additive and data-preserving.

| Phase | Status | Evidence |
|---|---|---|
| 0 - Policy and deployment boundaries | Decided | Legacy rules used as the baseline (see the matrix above); null/global cases preserved. |
| 1 - Organization invariants | Implemented | Forward migration `0027_organization_integrity.sql`: composite unique keys, `User_departmentId_organizationId_fkey`, `User_global_department_check`, and the `User_manager_organization_check` trigger. Negative/positive cases are covered in `PostgresSchemaTests.Organization_integrity_constraints_reject_invalid_direct_writes`, and the middleware maps the named constraints to a stable 400. The migration was applied to a seeded PostgreSQL 18 database with no reconciliation needed. Preflight query (read-only): `SELECT count(*) FROM "User" u JOIN "Department" d ON d.id = u."departmentId" WHERE u."organizationId" IS DISTINCT FROM d."organizationId" AND u."organizationId" IS NOT NULL;` plus `SELECT count(*) FROM "User" WHERE "organizationId" IS NULL AND "departmentId" IS NOT NULL;` and `SELECT count(*) FROM "User" u JOIN "User" m ON m.id = u."managerId" WHERE u."organizationId" IS NOT NULL AND m."organizationId" IS NOT NULL AND m."organizationId" <> u."organizationId";`. |
| 2 - Outbox transaction length | Implemented | Both workers claim with a short transaction (`FOR UPDATE SKIP LOCKED`, per-claim `lockedBy` token), perform provider I/O after the commit, and complete with a compare-and-set in a second short transaction. Lease recovery, bounded retries, and the documented at-least-once email semantics are preserved. `WorkerOutboxTests` covers exclusive claims, no locks across the send, stale-lease recovery, CAS rejection, and bounded retry/exhaustion; `WorkerLoopTests` drives two concurrent hosted-service loops to prove every row is delivered exactly once, plus disabled-sender, cancellation, and provider-failure behavior. |
| 3 - Worker observability | Implemented | Sanitized structured warnings (worker name, error/SQLSTATE, exception type), `WorkerStatus`/`WorkerStatusRegistry` counters, and `GET /api/health/workers` aggregate health. `WorkerStatusTests` covers healthy/degraded/disabled transitions and the OpenTelemetry meter counters (`Ghe.Workers`), so a collector can alert on stalled or failing workers. |
| 4 - Graph/HIS sync contract | Implemented with manager-provisioning deviation under review | `StaffProfileSyncService` applies HIS-owned fields (name, employee code, department, position, organization, branch, employment status/type, termination date, and an existing manager link) in one short transaction after upstream I/O, keeps role/`isActive`/identity links untouched, validates Graph `oid`, employee-code and email ownership, and treats HIS no-match/incomplete/upstream failures as optional enrichment. A missing manager is not fetched and created as an approver as it was in Node; Phase 12 now tracks this as an explicit compatibility/security decision. |
| 5 - Development logging | Implemented | Explicit provider selection (console/debug in Development; console plus Windows Event Log elsewhere) and logging-provider isolation in `ExceptionMappingMiddleware`; `ExceptionMappingMiddlewareTests` proves a throwing provider cannot replace the sanitized 500 contract. |
| 6 - OIDC/Entra boundary | Implemented (fixtures) | `OidcTokenBoundaryTests` covers wrong issuer/audience/signature/lifetime/key, missing `oid`/`iat`, untrusted client, missing scope, bad algorithm, and provider-unreachable 503 against an in-process throwaway provider. Real tenant registration, consent, and key rotation remain staging-only work. |
| 7 - Closeout | Implemented in CI; external acceptance open | Backend/frontend/browser suites run in CI. Serialized response contracts (`ResponseContractTests`), seed invariants (`SeedFixtureTests`), 200-declaration latency baseline (`LatencyBaselineTests`), backup/restore rehearsal, and worker-loop coverage run in CI. Latest recorded run is 48233310919 at `22842b68`. |
| 8 - Test-verifiable acceptance | Implemented | `StaffProfileSyncTests` covers field mapping, idempotence, Graph 401/malformed/missing employee id/timeout/oid mismatch, HIS 401/403/429/5xx/timeout/malformed/ambiguous/incomplete, unmapped branch, safe manager resolution for missing/ambiguous codes, email and employee-code ownership conflicts, and redacted diagnostics. `OidcTokenBoundaryTests` adds key rotation (cache refresh, retired key rejected) beside the issuer/audience/signature/expiry/unknown-key/oid/iat/client/scope/algorithm/provider-unavailable cases. Executable alert rules (`WorkerAlertRules`) cover no-successful-poll, sustained failure, stale queue, exhausted rows, and disabled-integration silence, evaluated from synthetic snapshots and surfaced by `/api/health/workers`. The backup/restore rehearsal now refuses non-disposable targets and CI proves corrupt dumps are rejected; the SMTP delivery path is covered by the browser suite against the real .NET inbox (a protocol-level success test needs a trusted test CA). |
| 9 - Logging and reachability diagnostics | Implemented | Request completion keeps method/status/elapsed/request ID without the URL; authentication failures emit fixed stage/outcome/reason codes (`AuthDiagnostics`) for token validation and local identity lookup; startup/shutdown events are logged; workers log sanitized cycle failures. `ApiSmokeTests` captures the configured Development logger and asserts a request-completion event, an authentication failure reason, request correlation, and no token/URL leakage; `WorkerLoopTests` asserts the worker failure log omits the exception message. The Vite `/api` proxy target is compared with `GHE_BACKEND_URL` by `src/config/devEndpoints.ts` (logged at dev-server start, unit-tested for match/mismatch/malformed cases); its match message now clarifies that this is configuration-only. `dev.bat` now uses `--no-launch-profile`, preventing the 5175 launch profile from overriding the intended 3001 listener. Local output confirms the API now listens on 3001 and logs request/auth outcomes. |
| 10 - Silent failures and informative errors | Implemented | Broad-catch inventory: the only `catch (Exception)` sites are the migration job (rethrows as failure), advisory-lock release (logs the exception type), the two worker loops (sanitized log + worker status), the request boundary middleware, and notification savepoint handling; all other catches are typed (HTTP/JSON/timeout/unique-violation/404/409) and produce typed outcomes. Notification enqueue failures now record `Ghe.Notifications` counters with event and error class, while the workflow transaction still commits. Graph/HIS enrichment logs fixed outcome/reason codes without PII. Error bodies add a stable `code` (`{ error, code }`) and model-state failures add safe field-level `details`; unexpected failures stay generic `internal_error`. `ExceptionMappingMiddlewareTests` covers 400/401/403/404/409/429/502/503/413 and the generic 500 with request correlation and no leaked exception text. |
| 11 - Entra first-login provisioning parity | Implemented | `/api/auth/me` now onboards a validated subject with no local link through `StaffProfileSyncService.ProvisionAsync`: Graph `oid` must match, Graph `employeeId` is the only HIS key, a unique active same-organization employee is linked (role/active preserved) or a least-privilege `teamMember` is created atomically with the provider link. Every other route keeps the default deny. `StaffProfileSyncTests` covers create, link, idempotence, inactive, email conflict, HIS no-match, Graph mismatch, and concurrent first login. Remaining: a route-boundary host test and SPA Graph-consent recovery are not automated (staging item). |
| 12 - Local-auth limits and HIS manager provisioning | Implemented | `LocalAuthAttemptLimiter` restores separate 10/15-minute start and verify buckets per connection IP with reset on successful verify, reset completion, and enrollment (unit-tested with a fake clock; state is per instance like the retired limiter). Manager resolution now provisions/updates a same-organization approver account from the verified HIS record (admin role preserved, inactive/ambiguous/cross-org/email-conflict cases resolve to no link), with tests for provisioning and inactive managers. |
| 13 - Outbox attempt bounds and SMTP TLS mode | Implemented | Claims now increment `attemptCount` atomically for both workers (including recovered leases) and the claim predicate stops at the cap; completion no longer increments. Tests prove repeated abandoned claims reach the ceiling and a final successful claim is accepted. Implicit SMTP TLS is explicitly retired: `SMTP_SECURE=true` and port 465 fail startup with a clear message, and `SMTP_SECURE` is removed from `.env.example`. STARTTLS remains certificate-validated (browser suite against the .NET SMTP fixture). |
| 14 - Compose HIS organization mapping | Implemented | `docker-compose.yml` forwards `STAFF_BRANCH_ORG_MAP`; `StaffOrganizationMap` is the single validated parser used by profile sync and local provisioning (malformed JSON/empty values rejected at startup, required when `HIS_BASE_URL` is configured, unit-tested). Unmapped branches surface fixed reason codes rather than silent skips. |
| 15 - Provider/storage preflight diagnostics | Implemented; HIS parity corrected; SMTP protocol sequencing corrected (CLI build passed, suite not run for these corrections) | `Tools/GheDiagnostics` restores the retired operator checks as read-only .NET commands: `smtp` (config, DNS, TCP, greeting, EHLO/STARTTLS, certificate-validated TLS, a required second EHLO after TLS, optional AUTH, opt-in `--send-test --to`, and separate sender/recipient/DATA/final-acceptance codes; EOF is reported as `*_no_response`, never `rejected_0`), `his` (Node-compatible lookup parameters, request/status/content-type, recursive field paths/types, and full JSON/raw response body for an explicit lookup), `oidc` (backend/SPA settings comparison, discovery/JWKS probe, noninteractive authorization probe that never redeems a code or prints tokens), `email-db` (read-only `EmailOutbox` column and enqueue-procedure signature check), and `azurite` (authenticated service/container reads only). The HIS response intentionally includes employee data for operator diagnosis; tokens remain hidden. `--ca` adds one private CA without relaxing hostname checks. The SMTP `sender_rejected_503` run exposed that the diagnostic omitted the post-STARTTLS EHLO required to renegotiate SMTP extensions; the client now performs and reports that step before AUTH or MAIL FROM. `DiagnosticsTests` was updated to assert the requested HIS payload is printed while credentials are hidden; the suite was not executed during these compatibility corrections. Docs/SETUP.md and docs/OPERATIONS.md list the commands. Staging results remain a separate external record. |
| Tools-conformance validation (2026-12-10) | Implemented | The app's startup validation now matches the operator preflight standard: `OIDC_REQUIRED_SCOPE` must be a delegated scope name (`[A-Za-z0-9._-]+`) and `OIDC_AUDIENCE`/`OIDC_ALLOWED_CLIENT_IDS` reject placeholder values (shared placeholder rule with `Tools/GheDiagnostics`); SMTP validation moved into `SmtpConfiguration` (STARTTLS only, port 465 and `SMTP_SECURE=true` rejected, credentials must be paired when a relay is configured, no relay keeps email disabled). Unit tests cover each accepted/rejected case. |
| Follow-up test gaps (2026-12-09) | Implemented | (1) Graph/HIS clients disable automatic redirects and a redirect contract case proves the profile is preserved; (2) `ApiHostTests` runs the real host on a disposable database and proves an unknown subject is denied elsewhere but onboards through `/api/auth/me`, while a rejected token never reaches Graph; (3) the same host serves a fixture endpoint through a registered `EndpointDataSource` that raises the organization constraint, proving the 400 `{ error, code }` mapping end to end; (4) `/api/health/workers` shape and disabled-integration state are asserted over HTTP; (5) local-auth start/verify budgets, shared recovery bucket, and success reset are asserted through the controller; (6) manager provisioning now covers email conflict, cross-organization branch, and concurrent provisioning; (7) SMTP sender configuration/failure classification is unit-tested (successful STARTTLS delivery remains covered by the browser suite with the CI-trusted certificate). |

Remaining external owner inputs: production alert thresholds and collector routing; accepted staging/production identity and HIS configuration; live SMTP/provider acceptance; production database lock/window limits and restore acceptance. Phase 8 automated coverage does not substitute for those environment-specific checks.
