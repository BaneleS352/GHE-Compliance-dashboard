# Database Schema

**Schema owner:** the ASP.NET deployment-time migration job
**File:** `Backend/Database/Migrations/*.sql` (embedded SQL, applied by `PostgresMigrationRunner`)
**Provider:** PostgreSQL (only). All internal keys are BIGINT identity columns;
`Declaration.id` stays the public `GHE-YYYY-NNNNNN` text reference with an
internal numeric `declarationPk` that normalized children reference.
Numeric ids are exposed as JSON numbers (see `services/ids.ts`).

## Entity Relationship Diagram (Text)

```
Organization ──(1:N)──> Department ──(1:N)──> Team ──(1:N)──> User
User ──(self-FK managerId)──> User
User ──(1:N)──> Declaration  (declarerUserId / currentApproverUserId, SetNull)
Declaration ──(1:1)──> DeclarationSnapshot / DeclarationDetail (immutable history)
Declaration ──(1:N)──> DeclarationFile ──(N:1)──> UploadedFile (join-only)
Declaration ──(1:1)──> WorkflowInstance ──(1:N)──> WorkflowInstanceStep
WorkflowRule ──(1:N)──> WorkflowRuleStep
Counterparty ──(1:N)──> Declaration; Counterparty ──(1:N)──> CounterpartyContact
SystemConfig (1 record) configures thresholds
```

## Models

### User
| Field | Type | Notes |
|-------|------|-------|
| id | BigInt @id | Numeric user key (JWT `id`, API ids) |
| name | String | |
| email | String @unique | Global identity/login email; a migration-managed unique index also enforces `lower(trim(email))` |
| providerSubject | String? @unique | Entra `oid` claim bound only through audited identity linking |
| providerIssuer | String? | Issuer associated with the provider subject |
| role | String | "admin", "approver", "teamMember" (authoritative authorization source) |
| teamMemberNumber | String | Employee number (business code, not a key) |
| departmentId | BigInt? | Sole department source (`Department` FK, SetNull). The legacy `department` text column was removed in `0008_department_id_only`; display values derive from the related record. Links are not organization-constrained (master-data vocabulary); unscoped users resolve to `""` |
| position | String | User's job position |
| organizationId / teamId | BigInt? | Organization and team FKs; organizational placement remains separate from the department FK |
| managerId | BigInt? | Self-FK to User.id (SetNull); sole persisted manager relationship |
| staffBranchCode / staffEmploymentStatus / staffEmploymentType | String? | HIS-owned profile values; do not control local authorization |
| staffProfileSyncedAt / staffTerminationDate | DateTime? | Last HIS profile sync and HIS termination date |

`lineManager` remains an API display/compatibility property derived from
`managerId` → `User.name`; it is not stored on `User`. Legacy admin writes may
send a manager id or an unambiguous display name and are resolved to the FK.
Declaration snapshots separately retain `managerDisplayName` as historical
evidence.

### Declaration
| Field | Type | Notes |
|-------|------|-------|
| id | String @id | Public reference: `GHE-YYYY-NNNNNN` (never replaced) |
| declarationPk | BigInt @unique | Internal key; all child rows reference this |
| type / value / status / priority | String / Decimal(19,2) / String / String | Type and status checks from `0009`; `Low`/`Medium`/`High` priority and non-negative exact amount checks from `0012` |
| eventDate / submittedAt | DateTime? | Canonical timestamps (UTC) |
| declarerUserId / currentApproverUserId / counterpartyId / organizationId | BigInt? | Enforced FKs (SetNull / Restrict) |

The user-facing Declaration shape (employee/counterparty/approver names,
detail fields, files) is built by `declarationResponse` from
Snapshot/Detail/Counterparty/User joins. The schema file is authoritative for
exact types and defaults.

### WorkflowInstance
| Field | Type | Notes |
|-------|------|-------|
| id | BigInt @id | Numeric instance key |
| declarationPk | BigInt @unique | One-to-one numeric declaration reference |
| ruleId | BigInt? | Producing rule (SetNull) |

Each step (`WorkflowInstanceStep`, numeric `instanceId` + `declarationPk`,
unique `(instanceId, stepOrder)`, numeric `assigneeId`/`decidedById`):
```json
{
  "order": 1,
  "role": "lineManager",
  "assignee": 2,
  "assigneeName": "Sipho Approver",
  "label": "Line Manager Review",
  "status": "pending",
  "decision": null,
  "notes": "",
  "decidedAt": null
}
```

### WorkflowRule
| Field | Type | Notes |
|-------|------|-------|
| id | BigInt @id | Numeric rule key (seed rules are 1 and 2) |
| name | String | |
| condition | String | "low", "high" |
| priority | Int | Sort order |
| steps | — | `WorkflowRuleStep` rows (unique `(ruleId, order)`); no JSON column |

### SystemConfig
| Field | Type | Default |
|-------|------|---------|
| highValueThreshold | Decimal(19,2) | 1000 |
| mediumValueThreshold | Decimal(19,2) | 1000; used with the high threshold to derive priority labels, not workflow routing |
| slaEscalationDays | Int | 3 |
| maxDeclarationsPerCounterparty | Int | 5 |
| maximumValue | Decimal(19,2) | 1,000,000; declarations above this are blocked |
| emailTemplate | String | Legacy single-template field |
| notificationTemplates | String | JSON object containing the five validated event templates |

### UploadedFile
| Field | Type | Notes |
|-------|------|-------|
| id | BigInt @id | PostgreSQL identity key |
| originalName | String | |
| mimeType | String | |
| size | Int | |
| storageReference | String | Opaque Azurite blob reference; bytes are not stored on the application filesystem |

File association is join-only: `DeclarationFile` links a declaration to a
file. **File lifecycle policy (decided): unattached temporary uploads are not
supported.** Upload creates metadata + join row in one transaction. The
Prisma back-relation is optional because a foreign key cannot require a row in
the join table; `pg:test` asserts there are no orphans. Any legacy orphan is
admin-only and must be explicitly deleted; it cannot cascade from a declaration
because it has no declaration link.

When metadata is deleted, `AttachmentCleanupOutbox` records the Azurite storage
reference in the same database transaction. The API retry worker uses
`FOR UPDATE SKIP LOCKED`, capped exponential backoff, and idempotent
`deleteIfExists` operations so a transient storage failure does not silently
lose the cleanup request. If both PostgreSQL and Azurite are unavailable during
an upload rollback, the job cannot be persisted; the API logs the opaque blob
reference for manual reconciliation.

### Workflow step identity

`WorkflowInstanceStep.declarationPk` duplicates the instance's key for
reporting joins, but the composite foreign key
`WorkflowInstanceStep(instanceId, declarationPk) → WorkflowInstance(id,
declarationPk)` (migration `0007_step_identity`) proves both values identify
the same declaration. A step row cannot reference an instance of one
declaration while carrying another declaration's key; mismatched writes fail
with a foreign-key violation (proven by `pg:test`).

### Other Models
- **ApprovalOption** — Decision options (accept, org, foundation, decline, return)
- **IdentityLinkAudit** — append-only evidence and actor record for admin identity linking
- **DeclarationAuditEvent** — append-only actor, field, before/after, and timestamp history. It deliberately has no parent/user/organization FK so evidence survives deletion or retirement; `GET /api/declarations/:id/audit` applies declaration access rules, with admins able to inspect events for deleted drafts.
- **EmailOutbox** — idempotent SMTP delivery queue with bounded attempts and retry scheduling
- **AttachmentCleanupOutbox** — durable Azurite blob deletion queue; the API worker retries until deletion succeeds
- **Counterparty / CounterpartyContact** — organization-scoped counterparty records and related contacts

### ERD review follow-up (migration `0012_financial_precision_integrity`)

- Declaration amounts and monetary thresholds use PostgreSQL `numeric(19,2)` / Prisma `Decimal`; the migration refuses values with more than two fractional digits rather than silently rounding them.
- Declaration priority is constrained to `Low`, `Medium`, or `High`. Type and lifecycle status checks already exist in `0009_domain_checks`.
- Non-empty team-member numbers are case/space normalized and unique within an organization (or globally for users without an organization). Non-empty department codes are unique within an organization. Migration preflight fails on existing duplicates for manual reconciliation.
- `Organization.shortCode`, `User.email`, team name per department, and one-to-one declaration/workflow child keys are unique. Migration `0014_user_email_normalized_unique` additionally makes user email uniqueness case/space insensitive for direct database writers. The PostgreSQL integration gate verifies every FK join column has a leading-key index and checks the required uniqueness indexes.
- `User.managerId` is the only persisted manager relationship. Migration `0013_user_manager_fk_only` removes the duplicate text column; the `lineManager` API display is derived from the relation, and declaration snapshots preserve historical manager names. `position` remains free text until an approved title vocabulary or position-based reporting requirement exists. `UploadedFile.size` remains `Int` under the existing upload-size cap. Notification templates remain validated JSON text because the API contract stores the template object as a serialized string.
- Declaration change history is available through the role-, owner-, department-, and organization-scoped `GET /api/declarations/:id/audit` endpoint and the declaration detail history panel. Writes are recorded transactionally; audit rows intentionally survive declaration deletion.

Phase 5 retirements (recorded in the migration plan and git history): the
`Dropdowns` JSON table (now Department master data + fixed domain lists),
static `ComplianceTrendPoint`/`TypeBreakdownItem` tables (now reporting
views), `AppRole`/`UserRole` (authorization is `User.role`),
`OrganizationSetting` (config is `SystemConfig`), and the unenforced `Ref*`
lookup copies were removed.

## Notification Templates

`SystemConfig.notificationTemplates` stores the administrator-editable subject/body pair for each event: manager approval, HR approval, returned, declined, and approved. The backend validates the complete object, renders supported placeholders, and calls `public.enqueue_email_notification` to add an idempotent row to `EmailOutbox`. A separately run worker delivers queued mail through the configured SMTP relay when delivery is enabled.

## Key Business Rules

- Values at or above `highValueThreshold` use the high-value workflow and appear in the high-value report.
- HR step routing resolves through department links, deterministically ordered:
  same-organization HR link first, then a global approver carrying an HR
  link, then any global approver, then any HR-linked approver (`services/workflowService.ts`).
- Returned declarations are re-evaluated when saved/resubmitted; newly required approvers are added while valid completed approvals are preserved.
- Report date filters are inclusive.
- **Declaration status/approver ownership (decided):** `Declaration.status`
  and `currentApproverUserId` are deliberately maintained cache columns
  summarizing the workflow step rows (they power lists/reports without step
  joins). Step rows are the facts; the cache is rewritten in the SAME
  transaction as the steps on every path that (re)builds them (create sets
  Draft, submit sets Pending + first pending assignee, approve sets the
  outcome + next assignee, Returned PUT re-derives the approver from the
  rebuilt first pending step). The only exception is the guarded admin status
  override (`PATCH /:id/status`), a terminal-state escape hatch that requires
  no pending steps and leaves rows untouched. Divergence is detected by
  regression tests asserting status/approver against the step rows after
  submit, approvals, Returned edits, and overrides.
- **Organization consistency invariant (service-level, `services/orgConsistency.ts`):**
  whenever a user row carries an `organizationId` and references a manager,
  both organizations must match; a `NULL` (global) value on either side is
  always allowed. Enforced on admin user create/update (400 on violation);
  counterparty links are structurally scoped by `ensureCounterparty`, and
  declaration organization is derived from the caller (non-admin writes cannot
  spoof it). Composite database FKs stay impractical while the links are
  nullable by design, so this module plus the multi-tenant negative tests are
  the enforcement point — route query filters alone are not trusted.
- **Counterparty identity policy (decided):** counterparty names are unique per
  organization, enforced by the Prisma/PostgreSQL unique constraint on
  `(name, organizationId)`. PostgreSQL's ordinary unique semantics allow
  repeated `NULL` organization IDs, so global rows may share a name — they are
  unscoped fallback rows, not the canonical registry. Migration
  `0022_remove_duplicate_counterparty_index` drops the redundant partial index
  introduced during the older cutover. Concurrent scoped creates resolve via
  the P2002 re-read in `ensureCounterparty`; `pg:test` proves both halves
  ("scoped duplicate counterparty rejected", "global same-name counterparties
  allowed").

## Cascade behavior (Phase 5)

| Action | Result |
|--------|--------|
| Delete draft declaration | Workflow instance + step rows, snapshot, detail, file joins + file rows are removed; Azurite deletes are queued transactionally; append-only declaration audit events survive |
| Delete user | Declarations survive with `declarerUserId`/`currentApproverUserId` set to NULL (history stays in the immutable snapshot); step assignee links NULL the same way |
| Delete workflow rule | Existing `WorkflowInstance` rows survive with `ruleId` set to NULL |
| Delete counterparty | Linked declarations survive with `counterpartyId` set to NULL |

## Key Business Rules (Not Enforced by DB)

- Team members see only their own declarations in the list endpoint (enforced in-app, not in DB)
- Approvers can see all declarations (no DB constraint)
- Relationship/direction strings and the Yes/No-style
  detail fields are validated strings (zod + valid-status lists), not
  FK-backed references

## Domain integrity (enforced by DB since 0009/0012)

- `Declaration.status` ∈ Draft/Pending/Approved/Declined/Escalated/Returned
- `Declaration.type` ∈ Gift/Hospitality/Entertainment
- `Declaration.priority` ∈ Low/Medium/High and `Declaration.value` ≥ 0 with two-decimal precision
- `WorkflowInstanceStep.status` ∈ pending/approved/declined/returned/skipped
- `WorkflowInstanceStep.role` and `WorkflowRuleStep.role` ∈ lineManager/hr
- Application validation rejects these first; the CHECK constraints defend
  writers that reach past the API. `pg:test` proves invalid values fail.
