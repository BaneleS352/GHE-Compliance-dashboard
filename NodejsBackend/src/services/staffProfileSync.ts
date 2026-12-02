import { config } from "../config/env";
import { prisma } from "../config/prisma";
import { resolveDepartmentId } from "./normalization";
import type { EntraClaims } from "../middleware/auth";

const REQUEST_TIMEOUT_MS = 10_000;
type StaffRecord = {
  employeeCode?: unknown;
  fullName?: unknown;
  fUllName?: unknown;
  email?: unknown;
  departmentName?: unknown;
  fK_DepartmemntID?: unknown;
  employmentStatus?: unknown;
  employmentType?: unknown;
  jobTitle?: unknown;
  managerEmployeeCode?: unknown;
  managerFullName?: unknown;
  branchName?: unknown;
  terminationDate?: unknown;
};

type StaffEnvelope = { success?: unknown; data?: unknown };

export class StaffProfileSyncError extends Error {
  constructor(readonly reason: "disabled" | "configuration" | "unavailable" | "his_auth_rejected" | "his_rate_limited" | "his_server_error" | "his_http_error" | "his_network_error" | "his_timeout" | "his_tls_error" | "not_found" | "ambiguous" | "his_identity_mismatch" | "identity_mismatch" | "employee_identifier_missing" | "graph_token_missing" | "graph_permission_denied" | "graph_profile_unavailable" | "branch_unmapped" | "invalid_response", readonly upstreamStatus?: number) {
    super(reason);
    this.name = "StaffProfileSyncError";
  }
}

function hisTransportFailure(error: unknown): "his_network_error" | "his_timeout" | "his_tls_error" {
  const outer = error && typeof error === "object" ? error as { name?: unknown; cause?: unknown; code?: unknown } : {};
  const cause = outer.cause && typeof outer.cause === "object" ? outer.cause as { name?: unknown; code?: unknown } : {};
  if (outer.name === "TimeoutError" || outer.name === "AbortError" || cause.name === "TimeoutError") return "his_timeout";
  const code = String(cause.code ?? outer.code ?? "");
  if (/^(CERT|ERR_TLS|UNABLE_TO_VERIFY|DEPTH_ZERO|SELF_SIGNED)/i.test(code)) return "his_tls_error";
  return "his_network_error";
}

function text(value: unknown): string {
  return typeof value === "string" || typeof value === "number" ? String(value).trim() : "";
}

function normalizeEmail(value: string): string {
  return value.trim().toLowerCase();
}

function validEmail(value: string): string | null {
  const email = normalizeEmail(value);
  return /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email) ? email : null;
}

async function getGraphEmployeeIdentifier(graphToken: string | undefined, expectedObjectId: string): Promise<string> {
  const token = graphToken?.trim();
  if (!token) throw new StaffProfileSyncError("graph_token_missing");
  if (token.length > 20_000 || /[\r\n]/.test(token)) throw new StaffProfileSyncError("graph_token_missing");
  if (process.env.NODE_TLS_REJECT_UNAUTHORIZED === "0") throw new StaffProfileSyncError("configuration");

  let response: Response;
  try {
    response = await fetch("https://graph.microsoft.com/v1.0/me?$select=id,employeeId", {
      headers: { accept: "application/json", authorization: `Bearer ${token}` },
      redirect: "error",
      signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS),
    });
  } catch {
    throw new StaffProfileSyncError("graph_profile_unavailable");
  }
  if (response.status === 401 || response.status === 403) throw new StaffProfileSyncError("graph_permission_denied");
  if (!response.ok) throw new StaffProfileSyncError("graph_profile_unavailable");

  let profile: { id?: unknown; employeeId?: unknown };
  try { profile = await response.json() as { id?: unknown; employeeId?: unknown }; }
  catch { throw new StaffProfileSyncError("invalid_response"); }
  if (text(profile.id).toLowerCase() !== expectedObjectId.toLowerCase()) {
    throw new StaffProfileSyncError("identity_mismatch");
  }
  const employeeId = text(profile.employeeId);
  if (!employeeId) throw new StaffProfileSyncError("employee_identifier_missing");
  return employeeId;
}

function parseRecord(raw: unknown): StaffRecord {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) throw new StaffProfileSyncError("invalid_response");
  const record = raw as StaffRecord;
  return record;
}

async function fetchStaffBy(employeeId: string, queryParameter: "employeeCode" | "employeeId"): Promise<StaffRecord | null> {
  if (!config.staffProfile.enabled) throw new StaffProfileSyncError("disabled");
  if (process.env.NODE_TLS_REJECT_UNAUTHORIZED === "0") throw new StaffProfileSyncError("configuration");
  let endpoint: URL;
  try { endpoint = new URL(config.staffProfile.endpoint); } catch { throw new StaffProfileSyncError("configuration"); }
  if (endpoint.protocol !== "https:" || !config.staffProfile.allowedHosts.includes(endpoint.hostname.toLowerCase()) || endpoint.username || endpoint.password) {
    throw new StaffProfileSyncError("configuration");
  }
  if (!employeeId) throw new StaffProfileSyncError("employee_identifier_missing");
  endpoint.searchParams.set(queryParameter, employeeId);

  const headers: Record<string, string> = { accept: "application/json, */*" };
  if (config.staffProfile.token) {
    const scheme = config.staffProfile.tokenScheme;
    const value = scheme && !/^\S+\s/.test(config.staffProfile.token)
      ? `${scheme} ${config.staffProfile.token}`
      : config.staffProfile.token;
    headers[config.staffProfile.tokenHeader] = value;
  }
  let response: Response;
  try {
    response = await fetch(endpoint, { headers, redirect: "error", signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS) });
  } catch (error) {
    throw new StaffProfileSyncError(hisTransportFailure(error));
  }
  if (response.status === 404) return null;
  if (response.status === 401 || response.status === 403) throw new StaffProfileSyncError("his_auth_rejected");
  if (response.status === 429) throw new StaffProfileSyncError("his_rate_limited");
  if (response.status >= 500) throw new StaffProfileSyncError("his_server_error");
  if (response.status === 400 || response.status === 422) return null;
  if (!response.ok) throw new StaffProfileSyncError("his_http_error", response.status);
  let body: StaffEnvelope;
  try { body = await response.json() as StaffEnvelope; } catch { throw new StaffProfileSyncError("invalid_response"); }
  if (body.success !== true) return null;
  const records = Array.isArray(body.data) ? body.data : body.data && typeof body.data === "object" ? [body.data] : [];
  if (records.length === 0) return null;
  if (records.length !== 1) throw new StaffProfileSyncError("ambiguous");
  return parseRecord(records[0]);
}

async function fetchStaff(employeeCode: string): Promise<StaffRecord> {
  // The configured UAT contract uses `employeeId`; some deployments expose
  // the same lookup as `employeeCode`. Try the documented parameter first,
  // then the alternate name. Both use only Graph's verified employee ID, and
  // the response employeeCode is checked against it below.
  for (const parameter of ["employeeId", "employeeCode"] as const) {
    const record = await fetchStaffBy(employeeCode, parameter);
    if (record) return record;
  }
  throw new StaffProfileSyncError("not_found");
}

async function fetchVerifiedStaff(employeeCode: string): Promise<StaffRecord> {
  const record = await fetchStaff(employeeCode);
  const returnedCode = staffField(record, "employeeCode");
  if (!returnedCode || returnedCode.toUpperCase() !== employeeCode.trim().toUpperCase()) {
    throw new StaffProfileSyncError("his_identity_mismatch");
  }
  return record;
}

function staffField(record: StaffRecord, ...keys: (keyof StaffRecord)[]): string {
  for (const key of keys) {
    const value = text(record[key]);
    if (value) return value;
  }
  return "";
}

async function resolveOrganization(branchName: string) {
  const orgShortCode = config.staffProfile.branchOrganizationMap[branchName.trim().toUpperCase()];
  if (!orgShortCode) throw new StaffProfileSyncError("branch_unmapped");
  const organization = await prisma.organization.findUnique({ where: { shortCode: orgShortCode } });
  if (!organization) throw new StaffProfileSyncError("branch_unmapped");
  return organization;
}

async function resolveManager(employeeCode: string, organizationId: bigint): Promise<bigint | null> {
  if (!employeeCode) return null;
  const matches = await prisma.user.findMany({
    where: { teamMemberNumber: { equals: employeeCode, mode: "insensitive" }, organizationId },
    select: { id: true, name: true, email: true, role: true, isActive: true, localAuthEnabled: true, passwordHash: true, passwordEnrollmentRequired: true },
    take: 2,
  });
  if (matches.length > 1) return null;

  let record: StaffRecord;
  try {
    record = await fetchVerifiedStaff(employeeCode);
  } catch {
    // Keep an already linked account usable during a temporary HIS failure.
    return matches[0]?.isActive ? matches[0].id : null;
  }

  const name = staffField(record, "fullName", "fUllName");
  const email = validEmail(staffField(record, "email"));
  const departmentName = staffField(record, "departmentName");
  const position = staffField(record, "jobTitle");
  const branchName = staffField(record, "branchName");
  if (!name || !email || !departmentName || !position || !branchName) return matches[0]?.isActive ? matches[0].id : null;

  let managerOrganization;
  try { managerOrganization = await resolveOrganization(branchName); }
  catch { return matches[0]?.isActive ? matches[0].id : null; }
  if (managerOrganization.id !== organizationId) return null;
  const departmentId = await resolveDepartmentId(departmentName, organizationId);
  if (!departmentId) return matches[0]?.isActive ? matches[0].id : null;

  const existing = matches[0];
  if (existing && !existing.isActive) return null;
  const emailOwner = await prisma.user.findUnique({ where: { email }, select: { id: true } });
  if (emailOwner && emailOwner.id !== existing?.id) return null;

  const localLoginEnabled = config.localAuth.enabled;
  const managerData = {
    name,
    email,
    teamMemberNumber: employeeCode,
    departmentId,
    position,
    organizationId,
    staffBranchCode: branchName,
    staffEmploymentStatus: staffField(record, "employmentStatus") || null,
    staffEmploymentType: staffField(record, "employmentType") || null,
    staffProfileSyncedAt: new Date(),
    role: existing?.role === "admin" ? "admin" : "approver",
    ...(localLoginEnabled ? { localAuthEnabled: true, ...(!existing?.passwordHash ? { passwordEnrollmentRequired: true } : {}) } : {}),
  };
  if (existing) {
    const updated = await prisma.user.update({ where: { id: existing.id }, data: managerData, select: { id: true } });
    return updated.id;
  }

  try {
    const created = await prisma.user.create({
      data: { ...managerData, isActive: true, ...(localLoginEnabled ? { passwordEnrollmentRequired: true } : {}) },
      select: { id: true },
    });
    return created.id;
  } catch (error) {
    if ((error as { code?: string })?.code !== "P2002") throw error;
    const raced = await prisma.user.findMany({ where: { teamMemberNumber: { equals: employeeCode, mode: "insensitive" }, organizationId }, select: { id: true, isActive: true }, take: 2 });
    return raced.length === 1 && raced[0].isActive ? raced[0].id : null;
  }
}

/** Find or create a local-login profile from a uniquely matched HIS record. */
export async function provisionStaffFromHIS(employeeCodeInput: string) {
  const record = await fetchVerifiedStaff(employeeCodeInput.trim());
  const employeeCode = staffField(record, "employeeCode");
  const name = staffField(record, "fullName", "fUllName");
  const email = validEmail(staffField(record, "email"));
  const departmentName = staffField(record, "departmentName");
  const position = staffField(record, "jobTitle");
  const branchName = staffField(record, "branchName");
  if (!employeeCode || !name || !email || !departmentName || !position || !branchName) throw new StaffProfileSyncError("invalid_response");
  const organization = await resolveOrganization(branchName);
  const departmentId = await resolveDepartmentId(departmentName, organization.id);
  if (!departmentId) throw new StaffProfileSyncError("invalid_response");
  const matches = await prisma.user.findMany({ where: { teamMemberNumber: { equals: employeeCode, mode: "insensitive" }, organizationId: organization.id }, take: 2 });
  if (matches.length > 1) throw new StaffProfileSyncError("ambiguous");
  const existing = matches[0];
  if (existing && !existing.isActive) throw new StaffProfileSyncError("identity_mismatch");
  const emailOwner = await prisma.user.findUnique({ where: { email }, select: { id: true } });
  if (emailOwner && emailOwner.id !== existing?.id) throw new StaffProfileSyncError("identity_mismatch");
  const managerCode = staffField(record, "managerEmployeeCode");
  const data = {
    name, email, teamMemberNumber: employeeCode, departmentId, position,
    organizationId: organization.id, staffBranchCode: branchName,
    staffEmploymentStatus: staffField(record, "employmentStatus") || null,
    staffEmploymentType: staffField(record, "employmentType") || null,
    staffProfileSyncedAt: new Date(),
    ...(managerCode ? { managerId: await resolveManager(managerCode, organization.id) } : {}),
    ...(config.localAuth.enabled ? { localAuthEnabled: true, ...(!existing?.passwordHash ? { passwordEnrollmentRequired: true } : {}) } : {}),
  };
  const termination = staffField(record, "terminationDate");
  if (termination && !/^0001-01-01(?:T00:00:00(?:\.0+)?)?Z?$/i.test(termination)) {
    const parsed = new Date(termination);
    Object.assign(data, { staffTerminationDate: Number.isNaN(parsed.getTime()) ? null : parsed });
  } else Object.assign(data, { staffTerminationDate: null });
  if (existing) return prisma.user.update({ where: { id: existing.id }, data });
  try {
    return await prisma.user.create({ data: { ...data, role: "teamMember", isActive: true } });
  } catch (error) {
    if ((error as { code?: string })?.code === "P2002") throw new StaffProfileSyncError("identity_mismatch");
    throw error;
  }
}

/**
 * Synchronize only HIS-owned fields. Entra issuer/object id owns identity;
 * local role and isActive are never included in this write.
 */
export async function syncStaffProfile(input: {
  providerSubject: string;
  claims: EntraClaims;
  graphAccessToken?: string;
  onProfileSyncSkipped?: (reason: string, upstreamStatus?: number) => void;
  onManagerNameResolved?: (name: string | null) => void;
}) {
  const existing = await prisma.user.findUnique({
    where: { providerSubject: input.providerSubject },
    select: { id: true, teamMemberNumber: true, organizationId: true },
  });

  // The Graph token is used only to ask Graph for the profile of its own
  // signed-in user. Match Graph's immutable object id to the already-validated
  // API token before trusting employeeId; never accept a browser-supplied code.
  const queryByCode = await getGraphEmployeeIdentifier(input.graphAccessToken, input.providerSubject);
  let record: StaffRecord;
  try {
    record = await fetchStaff(queryByCode);
  } catch (error) {
    if (!(error instanceof StaffProfileSyncError) || !isOptionalProfileFailure(error.reason)) throw error;

    // HIS profile enrichment is optional, but Graph's verified employeeId is
    // still the source for Team Member Code. Persist it even when HIS has no
    // matching record yet; later /me requests retry the enrichment.
    input.onProfileSyncSkipped?.(error.reason, error.upstreamStatus);
    if (existing) {
      try {
        return await prisma.user.update({ where: { id: existing.id }, data: { teamMemberNumber: queryByCode } });
      } catch (updateError) {
        if ((updateError as { code?: string })?.code === "P2002") throw new StaffProfileSyncError("identity_mismatch");
        throw updateError;
      }
    }
    throw error;
  }
  const employeeCode = staffField(record, "employeeCode");
  if (!employeeCode || employeeCode !== queryByCode) throw new StaffProfileSyncError("his_identity_mismatch");

  const name = staffField(record, "fullName", "fUllName");
  const email = validEmail(staffField(record, "email"));
  const departmentName = staffField(record, "departmentName");
  const position = staffField(record, "jobTitle");
  const branchName = staffField(record, "branchName");
  if (!name || !email || !employeeCode || !departmentName || !position || !branchName) {
    throw new StaffProfileSyncError("invalid_response");
  }

  const organization = await resolveOrganization(branchName);
  const departmentId = await resolveDepartmentId(departmentName, organization.id);
  if (!departmentId) throw new StaffProfileSyncError("invalid_response");
  const managerCode = staffField(record, "managerEmployeeCode");
  const managerName = staffField(record, "managerFullName") || null;
  const managerId = await resolveManager(managerCode, organization.id);
  const managerWasProvided = Boolean(managerCode);
  input.onManagerNameResolved?.(managerName);

  const dateValue = staffField(record, "terminationDate");
  const terminationDate = dateValue && !/^0001-01-01(?:T00:00:00(?:\.0+)?)?Z?$/i.test(dateValue) ? new Date(dateValue) : null;
  const employmentStatus = staffField(record, "employmentStatus") || null;
  const employmentType = staffField(record, "employmentType") || null;

  const profileData = {
    name,
    teamMemberNumber: employeeCode,
    departmentId,
    position,
    organizationId: organization.id,
    staffBranchCode: branchName,
    staffEmploymentStatus: employmentStatus,
    staffEmploymentType: employmentType,
    staffProfileSyncedAt: new Date(),
    staffTerminationDate: terminationDate && !Number.isNaN(terminationDate.getTime()) ? terminationDate : null,
    ...(managerWasProvided ? { managerId } : existing && existing.organizationId !== organization.id ? { managerId: null } : {}),
  };

  if (existing) {
    if (existing.teamMemberNumber?.toUpperCase() !== employeeCode.toUpperCase()) throw new StaffProfileSyncError("identity_mismatch");
    const owner = await prisma.user.findUnique({ where: { email }, select: { id: true } });
    if (owner && owner.id !== existing.id) throw new StaffProfileSyncError("identity_mismatch");
    return prisma.user.update({ where: { id: existing.id }, data: { ...profileData, email } });
  }

  const codeMatches = await prisma.user.findMany({ where: { teamMemberNumber: { equals: employeeCode, mode: "insensitive" }, organizationId: organization.id }, take: 2 });
  if (codeMatches.length > 1) throw new StaffProfileSyncError("ambiguous");
  if (codeMatches.length === 1) {
    const linked = codeMatches[0];
    if (!linked.isActive || (linked.providerSubject && linked.providerSubject !== input.providerSubject)) throw new StaffProfileSyncError("identity_mismatch");
    const owner = await prisma.user.findUnique({ where: { email }, select: { id: true } });
    if (owner && owner.id !== linked.id) throw new StaffProfileSyncError("identity_mismatch");
    return prisma.user.update({ where: { id: linked.id }, data: { ...profileData, email, providerSubject: input.providerSubject, providerIssuer: config.oidc.issuer } });
  }

  // Create only after a unique, complete, identity-matched HIS result exists.
  // P2002 means another account already owns this email/employee code; never
  // attach the Entra subject automatically in that case.
  try {
    return await prisma.user.create({
      data: {
        ...profileData,
        email,
        role: "teamMember",
        isActive: true,
        providerSubject: input.providerSubject,
        providerIssuer: config.oidc.issuer,
      },
    });
  } catch (error) {
    if ((error as { code?: string })?.code === "P2002") throw new StaffProfileSyncError("identity_mismatch");
    throw error;
  }
}

function isOptionalProfileFailure(reason: StaffProfileSyncError["reason"]): boolean {
  return reason !== "identity_mismatch" && reason !== "disabled";
}
