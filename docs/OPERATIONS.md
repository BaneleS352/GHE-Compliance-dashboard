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

## Preflight diagnostics

`Tools/GheDiagnostics` provides read-only operator checks (exit 0 = pass,
1 = a stage failed, 2 = usage/configuration). Configuration comes from the
process environment, then `.env` and the frontend `.env.local`/`.env`; secret
values are never printed. The HIS check intentionally prints the selected
response body and lookup URL for diagnosis, so do not capture that command in
shared logs or CI output.

```powershell
dotnet run --project Tools/GheDiagnostics -- smtp
dotnet run --project Tools/GheDiagnostics -- smtp --send-test --to you@example.com   # opt-in send
dotnet run --project Tools/GheDiagnostics -- his --employee-code 204478
dotnet run --project Tools/GheDiagnostics -- oidc
dotnet run --project Tools/GheDiagnostics -- email-db
dotnet run --project Tools/GheDiagnostics -- azurite
```

- `smtp` validates configuration, DNS, TCP, greeting, STARTTLS, certificate-validated TLS, optional AUTH, and (only with `--send-test --to`) relay acceptance. Send failures identify sender/recipient/DATA/delivery and report a closed connection as `*_no_response`, not as a fabricated SMTP code. Implicit TLS is rejected.
- `his` performs a bounded lookup using `--employee-code`, `--employee-id`, `--email`, and/or `--name` (the existing `--employee` option aliases `--employee-id`). It prints the request URL, auth-header presence, HTTP status, content type, response field paths/types, and full response body like the retired Node `staff:inspect` script. The body can contain employee data; auth values are hidden.
- `oidc` compares backend/SPA settings, probes discovery and JWKS, and runs a noninteractive authorization probe. It never redeems a code or prints tokens; `login_required` only proves the client/redirect/scope are recognized.
- `email-db` inspects `EmailOutbox` columns and the `enqueue_email_notification` signature without calling it.
- `azurite` performs authenticated service/container reads only.
- `--ca <pem>` trusts one additional private CA for TLS; hostname verification stays enabled.

None of these prove staging or production configuration. Record live results separately.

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
