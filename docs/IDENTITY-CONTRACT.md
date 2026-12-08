# Identity and Authorization Contract

## Provider tokens

Production API requests use an Entra OpenID Connect access token in the
`Authorization: Bearer` header. The SPA uses MSAL Authorization Code with PKCE.
The ASP.NET bearer handler validates signature, configured issuer, audience,
token lifetime, required `iat` and `oid`, an allowed client in `azp`, and the
required delegated scope in `scp`. Missing or invalid credentials return
`401`; transient provider/JWKS failures return a sanitized `503`.

Configure:

- `OIDC_AUTHORITY`: provider authority and metadata/JWKS base.
- `OIDC_ISSUER`: expected issuer; defaults to `OIDC_AUTHORITY`.
- `OIDC_AUDIENCE`: exact API audience claim.
- `OIDC_ALLOWED_CLIENT_IDS`: comma-separated SPA client IDs permitted in
  `azp`.
- `OIDC_REQUIRED_SCOPE`: required delegated scope from `scp`.

Entra v2 tokens commonly use the API registration's client ID as `aud`; verify
the actual access token and app registration rather than copying the SPA scope
URI into `OIDC_AUDIENCE`.

## Application user and permissions

`ICurrentUserContext` resolves the validated provider `oid` to the local
PostgreSQL `User` row. Provider email, display name, and role claims are not
authorization sources. An unprovisioned or disabled application account is
denied; the API does not create Entra users on ordinary requests. Local role,
active state, organization, department, manager, workflow assignment, and
record-scope rules come from PostgreSQL and are checked by the API.

`GET /api/auth/me` returns the local profile. If a Graph token is explicitly
provided in `X-Microsoft-Graph-Token` and optional staff sync is enabled, the
profile sync service runs; see [HIS-PROFILE-SYNC.md](HIS-PROFILE-SYNC.md) for
the current implementation boundary. Admin identity linking is an explicit,
audited workflow; email/name matching is not an account-linking process.

## Nonproduction local authentication

Employee-code/password/OTP authentication is available only when
`LOCAL_AUTH_ENABLED=true` outside Production. Startup rejects this option in
Production. Local bearer tokens are cryptographically validated and then
resolved to the active local account; role/profile token claims do not grant
permissions. Local-auth enrollment/provisioning may use HIS but cannot grant
an application role or reactivate a disabled account.

## Test identities

The .NET tool `Tools/GheFixtures` provides the throwaway OIDC/JWKS provider,
seed, SMTP capture inbox, and HIS stub for development and CI. It runs on
loopback by default and must use isolated test data. Never configure its
issuer, signing key, seeded accounts, or test-token endpoint in production.

## Token revocation and client storage

The API validates signed access tokens locally against configured metadata and
keys. Disabling the local `User` account takes effect on each authenticated
request; revoking a provider session does not immediately invalidate an
already-issued token. Tenant operators must set an appropriate token lifetime.
The SPA uses the MSAL-managed `sessionStorage` cache and clears its session on
sign-out.

## Configuration checklist

Before staging, verify the authority and issuer match the tenant metadata, the
API audience matches the signed token's `aud`, the SPA client ID is allow-listed,
the delegated scope matches `scp`, the local user is linked to the correct
immutable provider subject, and Production has `LOCAL_AUTH_ENABLED=false`.
OpenAPI is available only in Development. Correlate API diagnostics with the
sanitized `X-Request-Id`; never include bearer tokens or provider credentials
in support logs.
