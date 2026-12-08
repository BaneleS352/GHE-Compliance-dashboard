# API reference

Base URL: `http://localhost:3001`; JSON requests use `Content-Type: application/json`. Protected routes require an Entra/OpenID access token in `Authorization: Bearer <token>`. OpenAPI is enabled only in Development at `/openapi/v1.json`, with interactive Swagger UI at `/swagger`; both are disabled in Production.

## Public and health

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/health` | Liveness response |
| GET | `/api/auth/me` | authenticated; returns the current local profile and may run optional Graph/HIS sync when configured |

## User and declaration routes

| Method | Path | Access |
|---|---|---|
| GET | `/api/users/managers`, `/departments`, `/organizations`, `/:id` | authenticated |
| GET | `/api/declarations`, `/:id` | authenticated; results are organization/role scoped |
| GET | `/api/declarations/:id/audit` | declaration-scoped append-only change history; admins can also inspect retained history after a draft is deleted |
| POST | `/api/declarations` | authenticated; create draft |
| PUT/DELETE | `/api/declarations/:id` | owner/admin as enforced by route |
| PATCH | `/api/declarations/:id/submit` | declaration owner/admin |
| PATCH | `/api/declarations/:id/status` | admin-only override; workflow-backed states are checked under a declaration lock |
| GET | `/api/declarations/stats` | `admin` or `approver` |

## Workflow and files

| Method | Path | Access |
|---|---|---|
| GET | `/api/workflows/pending` | authenticated; only assigned pending work is returned |
| GET | `/api/workflows/instances/:declarationId` | authenticated and scoped |
| POST | `/api/workflows/approve` | authenticated; role and assignment are verified |
| POST | `/api/files/upload` | authenticated; multipart upload and required `declarationId` |
| GET/DELETE | `/api/files/:id` | authenticated and declaration-scoped |

Workflow decisions include `accept`, `org`, `foundation`, `decline`, and `return` as configured by approval options. Returned declarations can be edited and resubmitted; approval transitions are persisted transactionally.

## Reports and administration

Reports (`admin` or `approver`): `GET /api/reports/counterparty-concentration`, `/status-breakdown`, `/sla`, `/high-value`, `/list`, and `/export`. Report filters are query parameters such as date range, department, and status.

Admin namespaces and permissions:

- `/api/admin/dashboard` — dashboard aggregates
- `/api/admin/users` — list, read, create, update, delete users
- `/api/admin/config` — system config, approval options, and organizations are admin-only; the legacy `GET /api/admin/config/dropdowns` is also admin-only and its `PUT` route returns `410 Gone`. Regular declaration forms use the caller-scoped `/api/users/departments` endpoint for department options.
- `/api/admin/workflows/rules` — workflow rule CRUD

## Errors and conventions

Successful mutations return the affected resource or a confirmation; deletes may return `204`. Validation and authorization failures use 4xx responses. Unknown routes return `{ "error": "Not found" }`; unexpected failures return `{ "error": "Internal server error" }`. Do not rely on error message text as a stable API contract.

`OIDC_AUTHORITY`, `OIDC_AUDIENCE`, `OIDC_ALLOWED_CLIENT_IDS`, and `OIDC_REQUIRED_SCOPE` are required; `OIDC_ISSUER` defaults to the authority. The ASP.NET host listens on port 3001 in the checked-in Docker image. Configure approved origins with comma-separated `CORS_ORIGIN` values; Production denies browser origins unless explicitly configured. Email delivery is disabled by default. When enabled with SMTP settings, the API enqueues notifications and its internal hosted worker delivers them from PostgreSQL. Attachment cleanup also runs as an internal hosted worker; neither worker is a separate Node/npm process.
