# Operations

## Health endpoints

| Endpoint | Purpose | Disclosure |
|---|---|---|
| `GET /api/health` | Liveness | Status and timestamp only |
| `GET /api/health/workers` | Aggregate background-worker health and firing alert names | Worker name, state, timestamps, counters, oldest queue age, exhausted rows. No payloads, recipients, storage references, or user data |

Worker states: `starting` (no poll yet), `healthy`, `degraded` (the last cycle failed), `disabled` (optional integration intentionally off).

## Worker metrics (`Ghe.Workers` meter)

| Instrument | Meaning |
|---|---|
| `ghe.workers.polls.succeeded` / `ghe.workers.polls.failed` | Completed / failed poll cycles, tagged `worker` |
| `ghe.workers.rows.completed` / `ghe.workers.rows.failed` | Outbox rows delivered / failed, tagged `worker` |
| `ghe.workers.leases.recovered` | Stale worker leases returned to the queue |
| `ghe.workers.disabled` | Worker start skipped because the integration is disabled |
| `ghe.workers.queue.oldest` | Age in seconds of the oldest queued row per poll |
| `ghe.workers.rows.exhausted` | Rows that exhausted their retry budget |

Notification enqueue metrics live under the `Ghe.Notifications` meter:
`ghe.notifications.enqueue.succeeded`, `ghe.notifications.enqueue.failed` (tagged
`event` and `error_class`), and `ghe.notifications.enqueue.skipped` (tagged
`reason`). A failed enqueue never undoes the workflow decision.

## Alert rules

The executable definitions are in `Backend/Hosting/WorkerAlertRules.cs` and are
returned by `/api/health/workers` as rule names. Thresholds are **test defaults**
until an operations owner approves SLO-based values.

| Rule | Fires when | Default |
|---|---|---|
| `worker_no_successful_poll` | An enabled worker has no successful poll inside the window | 2 minutes |
| `worker_sustained_failure` | Consecutive failed cycles | 3 |
| `worker_queue_stale` | Oldest queued row age | 15 minutes |
| `worker_rows_exhausted` | Rows exhausted their retry budget | any row |

Disabled optional integrations never fire alerts. If a Prometheus-style
collector is added, the equivalent expressions over the metrics above can
mirror these rules; the collector itself is not configured in this repository.

## Operator recovery

- Exhausted email rows stay in `EmailOutbox` with `status = 'failed'` for reconciliation. After fixing the cause, reset `status = 'pending'`, `attemptCount = 0`, and `nextAttemptAt = now()`.
- Exhausted attachment cleanup rows stay in `AttachmentCleanupOutbox` with `status = 'retry'` and `attemptCount = 5`. The source blob still exists; reset the same fields to retry the idempotent delete.
- Stale leases (`processing` older than the lease) are recovered automatically on the next worker cycle.

## Backup and restore

`scripts/rehearse-backup-restore.sh <source-url> <target-url>` dumps, restores,
and compares catalog and ledger counts; CI runs it against disposable
databases and then proves the migration runner treats the restored database as
current. It is a rehearsal, not production restore acceptance: production
backup retention, restore point, and RTO/RPO remain deployment-owner inputs.
