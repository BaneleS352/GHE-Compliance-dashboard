# PostgreSQL Schema

## Ownership and migration model

PostgreSQL is the only supported application database. The schema source of
truth is the embedded SQL stream in `Backend/Database/Migrations/*.sql`.
`Backend/Database/PostgresMigrationRunner.cs` applies that stream only when the
deployment job is explicitly invoked with `--migrate`; API startup never
changes the schema. The migration ledger table retains its historical
`_prisma_migrations` name for compatibility, but Prisma is not a runtime or
schema-authoring dependency.

The runner validates migration names and checksums. It refuses to apply to a
nonempty database without a recognized migration ledger. Run it with a
separate DDL-capable credential; the API should use a runtime credential
without schema-change rights.

## Domain relationships

- `Organization` owns organization-scoped `Department`, `Team`, `User`, and
  `Counterparty` records where applicable.
- `User.managerId` is the only persisted manager relationship. `lineManager`
  is a display value derived from the related user. Declaration snapshots keep
  historical manager names.
- `Declaration.id` is the public `GHE-YYYY-NNNNNN` text reference. Its internal
  numeric `declarationPk` is used by normalized child rows.
- Declaration snapshot/detail, workflow instance/steps, file joins, and audit
  rows preserve the declaration's identity and lifecycle. Audit history is
  append-only and can survive draft deletion.
- `WorkflowRule` and `WorkflowRuleStep` define routing. Workflow instance steps
  record actual assignments and decisions.
- `SystemConfig` stores thresholds and validated notification-template data.
- `EmailOutbox` and `AttachmentCleanupOutbox` persist retryable work. PostgreSQL
  row locks and leases coordinate workers across API instances.
- Uploaded file metadata and declaration links are stored in PostgreSQL; blob
  bytes use the current Azurite adapter behind authenticated API routes.

See the migration SQL for exact columns, indexes, checks, foreign keys, and
`ON DELETE` behavior. This overview is not a substitute for the DDL.

## Important constraints

- Declaration monetary values and thresholds use exact `numeric(19,2)` values;
  API boundaries reject unsupported precision instead of rounding it.
- Declaration type, lifecycle status, priority, nonnegative value, and workflow
  step status/role use database checks as well as API validation.
- User email uniqueness is normalized for case and surrounding whitespace.
  Employee numbers and department codes are unique within their organization
  scope, with the documented global-user behavior for null organization IDs.
- Counterparty names are unique within a non-null organization. PostgreSQL's
  ordinary unique semantics permit same-name global rows with null organization.
- Workflow approval/status and worker lease updates are performed in
  transactions to preserve state under concurrent requests.
- `User.managerId` is a self-referencing foreign key. Declaration identity
  snapshots are historical evidence and are not rewritten from later profile
  changes.

For migration history and normalization decisions, see
[DATABASE-NORMALIZATION-GOAL.md](DATABASE-NORMALIZATION-GOAL.md) and
[ASP.NET-MIGRATION-PLAN.md](ASP.NET-MIGRATION-PLAN.md). For runtime verification,
see [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md).
