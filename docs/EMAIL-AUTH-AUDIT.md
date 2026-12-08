# Employee-ID Email Authentication Audit

This is a dated audit record, not the current implementation guide. The local
employee-code/OTP flow is now implemented in ASP.NET; use
[SETUP.md](SETUP.md), [IDENTITY-CONTRACT.md](IDENTITY-CONTRACT.md), and
[TEST-COVERAGE-GOAL.md](TEST-COVERAGE-GOAL.md) for current setup and release
acceptance.

Audit date: 2026-11-23

## Scope

Employee-ID login and password recovery through the configured SMTP relay, while preserving the Microsoft/Entra login path and the existing employee-ID form.

## Verification matrix

| Requirement | Evidence | Status |
|---|---|---|
| Microsoft/Entra button remains available | Browser login screen | Verified |
| Employee-ID form remains collapsible | Browser login screen | Verified |
| Employee OTP is delivered through SMTP | `local-auth-recovery.test.ts`; `src/services/emailOutboxWorker.ts` | Covered by the SMTP transport boundary |
| Password recovery uses registered email | `routes/auth.ts`; recovery test | Verified with mocked API |
| Generic recovery response prevents enumeration | Recovery test: 3/3 focused tests | Verified |
| OTP expiry and attempt limits remain enforced | `routes/auth.ts`; `local-auth-crypto.test.ts` | Verified in code/tests |
| Successful recovery resets throttles and records audit event | `routes/auth.ts` | Verified in code |
| Phone/SMS runtime path removed | Repository reference audit; migration `0026_remove_local_phone_auth` | Verified |
| Notification outbox can deliver through SMTP | `emailOutboxWorker.ts`; `email:verify-smtp` | Verified at SMTP boundary |
| TLS verification remains enabled | `emailOutboxWorker.ts`; SMTP transport configuration | Verified |
| Real browser employee login sends and accepts an email OTP | Requires live submission | Pending confirmation |
| Real browser password enrollment/reset through the live API | Requires live OTP and live submission | Pending confirmation |

## Current known limitations

- The real browser flow has not been submitted because it sends an external email to the employee's registered address.
- SMTP is the sole external email delivery boundary.
- The old `/api/auth/local/inbox` endpoint is intentionally removed.

## Reproduction checks

The Node-era reproduction scripts were retired with the Node backend. Current
equivalents:

```powershell
# SMTP capture + OIDC/HIS fixtures (needs the test certificate)
dotnet run --project Tools/GheFixtures -- serve

# Local-auth recovery is covered by the ASP.NET suite and the Playwright journey
dotnet test Tests/Tests.csproj -c Release --filter "FullyQualifiedName~LocalAuth"
```
