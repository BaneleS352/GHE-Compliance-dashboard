# HIS Staff Profile Integration

## Current implementation

There are two HIS sign-in paths in the ASP.NET API:

- **Entra sign-in:** `GET /api/auth/me` runs `StaffProfileSyncService` for
  every existing linked account. With a Graph access token, the service
  validates the Graph object ID against the authenticated `oid` and uses the
  Graph employee ID. Without one, it uses the employee code already linked to
  the local account. It requests the corresponding HIS record from the
  configured `HIS_BASE_URL` (`employeeId`, then `employeeCode`). For a
  unique, complete record it applies the HIS-owned fields in one short
  transaction after all upstream calls finish: name, employee code, department,
  position, organization (created or reconciled from HIS `companyName`), branch code,
  employment status/type, termination date, resolved manager, and
  `staffProfileSyncedAt` when HIS-owned fields differ. A matching profile is
  read without a write. Role, `isActive`, identity links, team membership,
  workflow data, and declarations are never written by the sync. Missing
  configuration, HIS no-match, incomplete upstream data, and upstream failures
  are optional enrichment (the verified Graph employee code is still persisted
  when possible); Graph/HIS employee-code/email identity conflicts block the
  request with a 403. The sync does not create a missing Entra user.
- **Local employee authentication:** `HisStaffProvisioningService` looks up
  the entered employee code on every sign-in attempt and creates or reconciles
  the profile before OTP is issued. It requires a valid HTTPS endpoint,
  creates or resolves the organization using HIS `companyName`, validates the returned employee record,
  resolves the department and manager, and never grants an application role or
  reactivates a disabled account based on HIS data. A matched manager profile
  is refreshed from their own verified HIS record while preserving local role
  and active status.

The local PostgreSQL user row remains authoritative for role, active status,
organization/department links, manager relationship, workflow permissions,
and declaration history. Production identity is Entra/OIDC; the local-auth
provisioning flow is not a production login path.

The current OIDC first-login path uses the Graph `employeeId` value as the
employee-code key before it can link or create a profile. On first sign-in,
the verified HIS `companyName` creates the organization when it does not yet
exist. Team Member Details in New Declaration are read-only and use the
reconciled profile; the employee code comes from the OpenID/Graph identity.
For declaration routing, `salaryManagerEmployeeCode` is the preferred HIS
search key. `salaryManagerEntityCode` is a fallback for older HIS responses, while
`managerEmployeeCode` identifies the separate line manager and is never used
as the approval recipient. Pending declaration notifications go to the linked
SalaryManager through the existing workflow notification path.
For UAT or initial deployment, set `HR_APPROVER_EMPLOYEE_CODE=HS0350` to route
HR steps to the configured central approver regardless of department label or
company organization. The matching HIS-backed account must first sign in so
its profile exists. An active account matching the configured employee code
automatically receives approver access; no stored role change is required. The
code must match exactly one active account; if not, HR-step submission fails
closed instead of selecting another person. This deployment setting is not
part of dummy fixture seed data.
Active staff accounts referenced by another employee's HIS
`salaryManagerEmployeeCode` relationship automatically receive approver access
as well. Their stored role remains unchanged. They see the Approver navigation
in Normal view, while workflow queues and decisions remain limited to steps
assigned to them.
For additional administrators who keep their existing team-member or approver
role, set `ADMIN_EMPLOYEE_CODES=22680` (comma-separated for multiple HIS
employee codes). These active accounts retain their ordinary role and landing
screen, and can switch between that interface and Admin view from the top bar.
The setting grants admin API permissions without promoting the stored role; it
is deployment configuration and does not alter dummy fixture seed data.
Staging acceptance remains required; see
[TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md).

## Security boundaries

- The API token establishes the Entra subject. The Graph token is sent only to
  Microsoft Graph, and only in the `/api/auth/me` sync flow.
- HIS URLs must use HTTPS, contain no embedded credentials/query/fragment, and
  match `HIS_ALLOWED_HOSTS` when an allow-list is configured.
- HIS employee codes are not used as application role or authorization claims.
- Manager links use the local `User.managerId` foreign key; names are not
  account-link identifiers. `salaryManagerEmployeeCode` is queried through
  the configured HIS employee search endpoint and validated against its
  returned employee code.
- Do not log bearer tokens, raw Graph/HIS responses, or credentials.

## Configuration

```dotenv
STAFF_API_ENDPOINT=https://approved-his-host.example/api/Staff/SearchEmployees
STAFF_API_ALLOWED_HOSTS=approved-his-host.example
AUTH_TOKEN=
```

`companyName` is the source of truth for the local organization name. A new
organization is created on first staff sign-in for a company; its short code is
generated from that name. `branchName` is stored separately as the employee's
branch value and never determines the organization. Migration `0029` removes
only unreferenced organization placeholders. Organizations linked to users,
declarations, workflow rules, or counterparties remain intact so
historical data is preserved.

The ASP.NET Compose configuration maps `STAFF_API_ENDPOINT` and
`STAFF_API_ALLOWED_HOSTS` to `HIS_BASE_URL` and `HIS_ALLOWED_HOSTS`, and maps
`AUTH_TOKEN` to `HIS_TOKEN`. Store real credentials in a secret manager. For
local-auth provisioning, set `LOCAL_AUTH_ENABLED=true` only in a nonproduction
environment and verify the HIS company value in the staff record.

## Release acceptance

Staging must verify authorized Graph consent, exact identity matching,
allow-list and redirect behavior, HIS success/no-match/error cases, manager
resolution, organization mapping, and the intended local profile update
contract. Until that acceptance and any required profile-write implementation
are recorded, do not describe production HIS profile synchronization as
complete.
