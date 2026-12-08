# HIS Staff Profile Integration

## Current implementation

There are two separate HIS flows in the ASP.NET API:

- **Entra sign-in:** `GET /api/auth/me` may send the Graph access token to the
  optional `StaffProfileSyncService` when `STAFF_PROFILE_SYNC_ENABLED=true`.
  The service validates the Graph object ID against the authenticated `oid`,
  reads the Graph employee ID, and requests the corresponding HIS record from
  the configured `HIS_BASE_URL` (`employeeId`, then `employeeCode`). For a
  unique, complete record it applies the HIS-owned fields in one short
  transaction after all upstream calls finish: name, employee code, department,
  position, organization (from `STAFF_BRANCH_ORG_MAP`), branch code,
  employment status/type, termination date, resolved manager, and
  `staffProfileSyncedAt`. Role, `isActive`, identity links, team membership,
  workflow data, and declarations are never written by the sync. Missing
  configuration, HIS no-match, incomplete upstream data, and upstream failures
  are optional enrichment (the verified Graph employee code is still persisted
  when possible); Graph/HIS employee-code/email identity conflicts block the
  request with a 403. The sync does not create a missing Entra user.
- **Local employee authentication:** `HisStaffProvisioningService` provisions
  an employee record from HIS only when the nonproduction local-auth flow is
  enabled. It requires a valid HTTPS endpoint and an explicit branch-to-org
  mapping, validates the returned employee record, resolves the department
  and manager, and never grants an application role or reactivates a disabled
  account based on HIS data.

The local PostgreSQL user row remains authoritative for role, active status,
organization/department links, manager relationship, workflow permissions,
and declaration history. Production identity is Entra/OIDC; the local-auth
provisioning flow is not a production login path.

The older sections of this document described a Node implementation that
created Entra profiles and refreshed HIS-owned fields during `/me`. Those
claims do not describe the current ASP.NET code and are intentionally not
carried forward. Full Graph/HIS staging behavior and field synchronization
remain acceptance work; see [TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md).

## Security boundaries

- The API token establishes the Entra subject. The Graph token is sent only to
  Microsoft Graph, and only in the `/api/auth/me` sync flow.
- HIS URLs must use HTTPS, contain no embedded credentials/query/fragment, and
  match `HIS_ALLOWED_HOSTS` when an allow-list is configured.
- HIS employee codes are not used as application role or authorization claims.
- Manager links use the local `User.managerId` foreign key; names are not
  account-link identifiers.
- Do not log bearer tokens, raw Graph/HIS responses, or credentials.

## Configuration

```dotenv
STAFF_PROFILE_SYNC_ENABLED=false
STAFF_API_ENDPOINT=https://approved-his-host.example/api/Staff/SearchEmployees
STAFF_API_ALLOWED_HOSTS=approved-his-host.example
AUTH_TOKEN=
STAFF_BRANCH_ORG_MAP={}
```

The ASP.NET Compose configuration maps `STAFF_API_ENDPOINT` and
`STAFF_API_ALLOWED_HOSTS` to `HIS_BASE_URL` and `HIS_ALLOWED_HOSTS`, and maps
`AUTH_TOKEN` to `HIS_TOKEN`. Store real credentials in a secret manager. For
local-auth provisioning, set `LOCAL_AUTH_ENABLED=true` only in a nonproduction
environment and configure branch mappings for existing organizations.

## Release acceptance

Staging must verify authorized Graph consent, exact identity matching,
allow-list and redirect behavior, HIS success/no-match/error cases, manager
resolution, organization mapping, and the intended local profile update
contract. Until that acceptance and any required profile-write implementation
are recorded, do not describe production HIS profile synchronization as
complete.
