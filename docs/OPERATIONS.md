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
process environment, then the root `.env`, `Enterprise Compliance Platform/.env.local`,
and `Enterprise Compliance Platform/.env` (later files override earlier files;
environment variables override all files). Secret values are never printed.
The HIS check intentionally prints the selected response body and lookup URL
for diagnosis, so do not capture that command in shared logs or CI output.

```powershell
dotnet run --project Tools/GheDiagnostics -- smtp
dotnet run --project Tools/GheDiagnostics -- smtp --send-test --to you@example.com   # opt-in send
dotnet run --project Tools/GheDiagnostics -- his --employee-code 204478
dotnet run --project Tools/GheDiagnostics -- oidc
dotnet run --project Tools/GheDiagnostics -- email-db
dotnet run --project Tools/GheDiagnostics -- azurite
```

- `smtp` validates configuration, DNS, TCP, greeting, STARTTLS, certificate-validated TLS, optional AUTH, and (only with `--send-test --to`) relay acceptance. Send failures identify sender/recipient/DATA/delivery and report a closed connection as `*_no_response`, not as a fabricated SMTP code. Implicit TLS is rejected.
- After TLS, SMTP extensions are renegotiated with EHLO before AUTH or MAIL FROM. A `sender_rejected_503` points to a command-sequencing problem at the SMTP relay; check the `ehlo_tls` stage from the updated CLI first. Other `sender_rejected_<code>` results mean the relay explicitly rejected MAIL FROM; review the configured sender and relay policy. The stage code does not expose the server's response text.
- `his` performs a bounded lookup using `--employee-code`, `--employee-id`, `--email`, and/or `--name` (the existing `--employee` option aliases `--employee-id`). It prints the request URL, auth-header presence, HTTP status, content type, response field paths/types, and full response body like the retired Node `staff:inspect` script. The body can contain employee data; auth values are hidden.
- `oidc` performs the checks in the table below. It never redeems a code or prints tokens. `login_required_expected` means a no-session error was returned to the configured callback; it does not prove interactive login, consent, token issuance, API audience/role claims, or backend token acceptance. `interaction_required`, consent errors, unexpected callbacks, and other provider errors fail the authorization stage.

| OIDC output | What the .NET command currently checks | What PASS does not establish |
|---|---|---|
| `authority`, `issuer`, `audience`, `allowed_clients`, `required_scope` | Required backend settings are present and non-placeholder; URLs are valid HTTPS or loopback HTTP in Development; issuer/authority relationship is checked. | Tenant-side registration correctness or a real token's claims. |
| `spa_client`, `spa_authority`, `authority_alignment`, `spa_scope_format`, `scope_alignment`, `spa_client_allowlist`, `redirect_uri`, `redirect_origin` | SPA client and authority are configured; authority and required delegated scope align; scope uses a fully qualified resource form; SPA client is allow-listed; redirect is valid and may be compared to `--app-origin`. | Entra portal registration state or user-specific policy. `redirect_origin` is checked only when `--app-origin` is supplied. |
| `api_audience` | When scope resource is `api://<GUID>`, compares that GUID with `OIDC_AUDIENCE`. | Token version/claims for custom resource URIs or tenant API registration settings. |
| `spa_secret` | Fails if either recognized SPA client-secret variable is set. | Secrets supplied under unrecognized names or injected at build/deploy outside these env files. |
| `entra_api_registration` | Skips without `ENTRA_GRAPH_ACCESS_TOKEN`; with one, checks Graph for v2 access-token version, matching Application ID URI, and enabled delegated scope. | Graph consent/permission setup when skipped; token issuance or API runtime behavior. |
| `discovery`, `jwks` | Discovery issuer and HTTPS/loopback JWKS URL are checked; JWKS must contain keys with `kid` and `kty`. | Key algorithm suitability, signature validation, key rotation behavior, or acceptance of a real access token. Redirect following is disabled. |
| `authorize: login_required_expected` | Sends a PKCE `prompt=none` request and validates that the callback matches the configured redirect and carries a no-session error. A matching authorization code is reported as accepted but is never read or redeemed. | Consent or token issuance for an authenticated user, API audience/role claims, or backend acceptance. `interaction_required` and consent-required fail instead of being treated as no-session success. |

The Node verifier remains the behavior reference. The .NET script now ports its configuration checks, PKCE authorization probe, response classification, and optional Graph registration check. Run `dotnet run --project Tools/GheDiagnostics -- oidc --app-origin <spa-origin>` to compare the registered redirect origin to the actual SPA origin. `BACKEND_ENVIRONMENT=Production` makes loopback HTTP invalid and removes the development redirect default.
- `email-db` opens the configured PostgreSQL database and inspects the `public.EmailOutbox` required column names plus the `public.enqueue_email_notification` procedure argument names. It does not check column types, constraints, grants, database role, function behavior, or worker delivery, and it never calls the procedure. Schema changes remain the deployment migration job's responsibility.
- `azurite` authenticates to the configured blob service and checks access/existence for the configured container using read operations only. It does not upload/download/delete a blob, prove attachment-level permissions, or confirm API upload/download behavior. The not-found hint says the API creates the container on first upload; the diagnostic itself will not create it.
- `--ca <pem>` trusts one additional private CA for TLS; hostname verification stays enabled.

These checks answer whether a specific configured endpoint is reachable and whether a limited contract probe succeeds. A PASS is not end-to-end acceptance: it does not establish that the running API process loaded the same configuration, that permissions are correct for every operation, or that the complete business flow works. Run them from the relevant network/environment, record the environment and time separately, then verify the actual application path. Fixture success, local development success, and staging/production acceptance are distinct evidence; do not label one as another.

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
