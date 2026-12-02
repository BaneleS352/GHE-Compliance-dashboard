import { Request, Response, NextFunction } from "express";
import { createRemoteJWKSet, jwtVerify, type JWTPayload, errors as joseErrors } from "jose";
import { config } from "../config/env";
import { prisma } from "../config/prisma";
import { toDbId, toJsonId } from "../services/ids";
import { logAuthDiagnostic } from "./authDiagnostics";
import { StaffProfileSyncError, syncStaffProfile } from "../services/staffProfileSync";
import { verifyLocalAccessToken } from "../services/localIdentity";

const tenantAuthority = config.oidc.authority.replace(/\/v2\.0$/, "");
const authorityUrl = new URL(tenantAuthority);
const isLoopbackTestIssuer = ["localhost", "127.0.0.1", "[::1]"].includes(authorityUrl.hostname);
const jwks = createRemoteJWKSet(
  new URL(`${tenantAuthority}/discovery/v2.0/keys`),
  // The local test issuer creates a fresh signing key each time it starts.
  // Refresh immediately on an unknown kid there; retain jose's default
  // cooldown for Entra/other providers to limit unnecessary JWKS requests.
  isLoopbackTestIssuer ? { cooldownDuration: 0 } : undefined,
);

export interface AuthRequest extends Request {
  user?: {
    id: number;
    email: string;
    role: string;
    name: string;
    department?: string;
    position?: string;
    lineManager?: string | null;
    organizationId?: number | null;
  };
}

export type EntraClaims = JWTPayload & {
  oid?: string;
  preferred_username?: string;
  email?: string;
  name?: string;
  given_name?: string;
  family_name?: string;
  roles?: string[];
  azp?: string;
  scp?: string;
  upn?: string;
  department?: string;
  dept?: string;
  position?: string;
  jobTitle?: string;
  job_title?: string;
  organization?: string;
  organizationName?: string;
  organization_name?: string;
  companyName?: string;
  company?: string;
  orgName?: string;
  org_name?: string;
  manager?: string;
  managerName?: string;
  manager_name?: string;
  lineManager?: string;
  line_manager?: string;
  managerOid?: string;
  manager_oid?: string;
  managerId?: number | string;
  manager_id?: number | string;
  org?: string;
  organizationId?: number | string;
  orgId?: number | string;
  employeeNumber?: string | number;
  employee_number?: string | number;
  employeeId?: string | number;
  employee_id?: string | number;
  teamMemberNumber?: string | number;
  groups?: string[];
};

function jwtValidationFailureReason(error: unknown): string {
  if (error instanceof joseErrors.JWSSignatureVerificationFailed) return "signature_invalid";
  if (error instanceof joseErrors.JWTExpired) return "token_expired";
  if (error instanceof joseErrors.JWTClaimValidationFailed) {
    if (error.claim === "iss") return error.reason === "mismatch" || error.reason === "check_failed" ? "issuer_mismatch" : "issuer_invalid";
    if (error.claim === "aud") return error.reason === "mismatch" || error.reason === "check_failed" ? "audience_mismatch" : "audience_invalid";
    if (error.claim === "exp") return "expiration_claim_invalid";
    if (error.claim === "iat") return "issued_at_claim_invalid";
    return "required_claim_validation_failed";
  }
  if (error instanceof joseErrors.JWTInvalid) return "token_format_invalid";
  return "jwt_validation_failed";
}

export async function authenticate(req: AuthRequest, res: Response, next: NextFunction, syncStaffOnLogin = false): Promise<void> {
  const authHeader = req.headers.authorization;
  if (!authHeader || !authHeader.startsWith("Bearer ")) {
    logAuthDiagnostic(res, "bearer_header", "failure", "missing_or_malformed");
    res.status(401).json({ error: "Missing or invalid authorization header" });
    return;
  }

  const token = authHeader.slice("Bearer ".length).trim();
  if (!token) {
    logAuthDiagnostic(res, "bearer_header", "failure", "empty_token");
    res.status(401).json({ error: "Missing or invalid authorization header" });
    return;
  }

  let staffManagerDisplayName: string | null = null;

  if (config.localAuth.enabled) {
    try {
      const payload = await verifyLocalAccessToken(token);
      const subject = typeof payload.oid === "string" ? payload.oid : "";
      if (!subject) { res.status(401).json({ error: "Local token is missing its subject" }); return; }
      const dbUser = await prisma.user.findFirst({ where: { id: toDbId(subject), localAuthEnabled: true }, select: { id: true, name: true, email: true, role: true, position: true, organizationId: true, isActive: true, departmentRef: { select: { name: true } } } });
      if (!dbUser || !dbUser.isActive) { res.status(403).json({ error: "Local account is not provisioned or is disabled" }); return; }
      req.user = { id: toJsonId(dbUser.id), email: dbUser.email, role: dbUser.role, name: dbUser.name, department: dbUser.departmentRef?.name ?? undefined, position: dbUser.position ?? undefined, organizationId: dbUser.organizationId === null ? null : toJsonId(dbUser.organizationId) };
      next();
      return;
    } catch {
      // Local auth is additive in development: an Entra/test-provider token
      // must continue through the normal provider validation below.
    }
  }

  try {
    const { payload } = await jwtVerify<EntraClaims>(token, jwks, {
      issuer: config.oidc.issuer,
      audience: config.oidc.audience,
      algorithms: ["RS256"],
      requiredClaims: ["exp", "iat", "oid"],
    });
    if (!payload.oid || typeof payload.oid !== "string") {
      logAuthDiagnostic(res, "required_claims", "failure", "oid_missing");
      res.status(401).json({ error: "Token is missing the Entra object identifier" });
      return;
    }
    if (!payload.azp || !config.oidc.allowedClientIds.includes(payload.azp)) {
      logAuthDiagnostic(res, "client_allowlist", "failure", "client_not_allowed");
      res.status(401).json({ error: "Token was issued to an untrusted client application" });
      return;
    }
    const scopes = typeof payload.scp === "string" ? payload.scp.split(/\s+/) : [];
    if (!scopes.includes(config.oidc.requiredScope)) {
      logAuthDiagnostic(res, "delegated_scope", "failure", "required_scope_missing");
      res.status(401).json({ error: "Token does not include the required delegated API scope" });
      return;
    }
    const decoded = { providerSubject: payload.oid.toLowerCase() };
    try {
      let dbUser = await prisma.user.findUnique({ where: { providerSubject: decoded.providerSubject }, select: { id: true, name: true, email: true, role: true, position: true, organizationId: true, providerSubject: true, providerIssuer: true, isActive: true, departmentRef: { select: { name: true } } } });
      if (!dbUser) {
        if (!syncStaffOnLogin || !config.staffProfile.enabled || isLoopbackTestIssuer) {
          logAuthDiagnostic(res, "local_identity_lookup", "failure", "identity_not_provisioned");
          res.status(403).json({ error: "Authenticated user is not provisioned in the application" });
          return;
        }
      }
      if (syncStaffOnLogin && config.staffProfile.enabled && !isLoopbackTestIssuer) {
        try {
          await syncStaffProfile({
            providerSubject: decoded.providerSubject,
            claims: payload,
            graphAccessToken: req.get("X-Microsoft-Graph-Token"),
            onManagerNameResolved: (name) => { staffManagerDisplayName = name; },
            onProfileSyncSkipped: (reason, upstreamStatus) => logAuthDiagnostic(
              res,
              "staff_profile_sync",
              "failure",
              upstreamStatus ? `${reason}_${upstreamStatus}` : reason,
            ),
          });
        } catch (error) {
          if (error instanceof StaffProfileSyncError) {
            logAuthDiagnostic(res, "staff_profile_sync", "failure", error.reason);
            const temporary = [
              "disabled", "configuration", "unavailable", "graph_profile_unavailable",
              "his_auth_rejected", "his_rate_limited", "his_server_error", "his_http_error",
              "his_network_error", "his_timeout", "his_tls_error",
            ].includes(error.reason);
            const errorMessage = error.reason === "his_auth_rejected"
              ? "HIS rejected the configured service credentials; check AUTH_TOKEN and its header/scheme settings"
              : error.reason === "his_rate_limited"
              ? "HIS is rate limiting profile lookups; retry later"
              : error.reason === "his_tls_error"
              ? "The backend could not verify the HIS TLS certificate"
              : error.reason === "his_timeout"
              ? "HIS did not respond before the profile lookup timed out"
              : error.reason.startsWith("his_")
              ? "HIS profile lookup failed; check backend connectivity and the HIS service"
              : temporary
              ? "Staff profile synchronization is temporarily unavailable"
              : "Your staff profile could not be matched in HIS; contact your application administrator";
            res.status(temporary ? 503 : 403).json({
              error: errorMessage,
              code: `staff_profile_${error.reason}`,
            });
            return;
          }
          throw error;
        }
        dbUser = await prisma.user.findUnique({ where: { providerSubject: decoded.providerSubject }, select: { id: true, name: true, email: true, role: true, position: true, organizationId: true, providerSubject: true, providerIssuer: true, isActive: true, departmentRef: { select: { name: true } } } });
        if (!dbUser) throw new Error("staff profile was not persisted");
      }
      if (!dbUser) {
        logAuthDiagnostic(res, "local_identity_lookup", "failure", "identity_not_provisioned");
        res.status(403).json({ error: "Authenticated user is not provisioned in the application" });
        return;
      }
      if (!dbUser.isActive) {
        logAuthDiagnostic(res, "local_identity_lookup", "failure", "account_disabled");
        res.status(403).json({ error: "Application account is disabled" });
        return;
      }
      // Resolve only by immutable subject, then bind that subject to the
      // configured single issuer. Email is mutable display data only.
      if (dbUser.providerSubject !== decoded.providerSubject || dbUser.providerIssuer !== config.oidc.issuer) {
        logAuthDiagnostic(res, "local_identity_lookup", "failure", "provider_link_mismatch");
        res.status(403).json({ error: "Provider identity does not match the linked application user" });
        return;
      }
      const dbDept = dbUser.departmentRef?.name;
      const user = {
        id: toJsonId(dbUser.id), email: dbUser.email, role: dbUser.role, name: dbUser.name,
        department: dbDept ?? undefined, position: dbUser.position ?? undefined,
        lineManager: staffManagerDisplayName,
        organizationId: dbUser.organizationId === null ? null : toJsonId(dbUser.organizationId),
      };
      req.user = user;
    } catch {
      logAuthDiagnostic(res, "local_identity_lookup", "failure", "database_unavailable");
      res.status(503).json({ error: "Auth service unavailable" });
      return;
    }
    logAuthDiagnostic(res, "authentication", "success");
    next();
  } catch (error) {
    if (error instanceof joseErrors.JWKSNoMatchingKey) {
      // The JWKS endpoint was reachable, but it does not publish the key that
      // signed this token. This is an invalid/stale token, not an outage.
      logAuthDiagnostic(res, "jwks_verification", "failure", "signing_key_not_found");
      res.status(401).json({ error: "Token signing key is not recognized; sign in again" });
      return;
    }
    if (error instanceof joseErrors.JWKSTimeout || error instanceof joseErrors.JWKSInvalid) {
      logAuthDiagnostic(res, "jwks_verification", "failure", error instanceof joseErrors.JWKSTimeout ? "provider_keys_timeout" : "provider_keys_invalid");
      res.status(503).json({ error: "Identity provider keys are temporarily unavailable" });
      return;
    }
    if (error instanceof TypeError || (error instanceof Error && /fetch|network|timeout|socket|ECONN/i.test(error.message))) {
      logAuthDiagnostic(res, "jwks_verification", "failure", "provider_unreachable");
      res.status(503).json({ error: "Identity provider is temporarily unavailable" });
      return;
    }
    logAuthDiagnostic(res, "jwt_validation", "failure", jwtValidationFailureReason(error));
    res.status(401).json({ error: "Invalid or expired token" });
  }
}

/** `/api/auth/me` is the login boundary: synchronize HIS data once per app load. */
export function authenticateAndSyncStaff(req: AuthRequest, res: Response, next: NextFunction): Promise<void> {
  return authenticate(req, res, next, true);
}

export function authorize(...roles: string[]) {
  return (req: AuthRequest, res: Response, next: NextFunction): void => {
    if (!req.user) {
      res.status(401).json({ error: "Not authenticated" });
      return;
    }
    if (!roles.includes(req.user.role)) {
      res.status(403).json({ error: "Insufficient permissions" });
      return;
    }
    next();
  };
}
