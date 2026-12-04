import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";
import { config } from "../config/env";
import { prisma } from "../config/prisma";
import { syncStaffProfile } from "../services/staffProfileSync";

const subject = "9b441a7e-722c-4ba2-905e-22b48c478e92";
const issuer = config.oidc.issuer;
const email = "staff-sync-fixture@example.test";
const objectResponseEmail = "staff-sync-object@example.test";
const employeeCodes = {
  primary: "STAFF-SYNC-EMP-001",
  ambiguous: "STAFF-SYNC-EMP-002",
  mismatch: "STAFF-SYNC-EMP-003",
  notFound: "STAFF-SYNC-EMP-004",
  unavailable: "STAFF-SYNC-EMP-005",
  existingUser: "STAFF-SYNC-EMP-006",
  objectEnvelope: "STAFF-SYNC-EMP-007",
};
const managerEmployeeCode = "STAFF-SYNC-MANAGER-001";
let organizationId: bigint;
let fetchStub: ReturnType<typeof vi.fn>;
let tlsOverride: string | undefined;
let originalStaffProfileConfig: typeof config.staffProfile;

function staffRecord(overrides: Record<string, unknown> = {}) {
  return {
    employeeCode: employeeCodes.primary,
    fUllName: "Ndaedzo Mukhuba",
    email,
    departmentName: "IT Software & Development",
    fK_DepartmemntID: 0,
    employmentStatus: "Active",
    employmentType: "Permanent",
    jobTitle: "Software Technical Lead",
    managerEmployeeCode,
    managerFullName: "Test Manager",
    branchName: "BET",
    terminationDate: "0001-01-01T00:00:00",
    ...overrides,
  };
}

function mockResponses(data: unknown[], options: { employeeId?: string; graphId?: string } = {}) {
  fetchStub.mockClear();
  fetchStub.mockImplementation(async (input: URL | string) => {
    const url = new URL(String(input));
    const body = url.hostname === "graph.microsoft.com"
      ? { id: options.graphId ?? subject, employeeId: options.employeeId ?? employeeCodes.primary }
      : { success: true, data };
    return new Response(JSON.stringify(body), {
      status: 200,
      headers: { "content-type": "application/json" },
    });
  });
}

describe("HIS staff profile sync", () => {
  beforeAll(async () => {
    tlsOverride = process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    originalStaffProfileConfig = {
      ...config.staffProfile,
      allowedHosts: [...config.staffProfile.allowedHosts],
      branchOrganizationMap: { ...config.staffProfile.branchOrganizationMap },
    };
    Object.assign(config.staffProfile, {
      enabled: true,
      endpoint: "https://his-api-uat.betsolutions.net/api/Staff/SearchEmployees",
      allowedHosts: ["his-api-uat.betsolutions.net"],
      token: "test-auth-token",
      tokenHeader: "Authorization",
      tokenScheme: "Bearer",
      branchOrganizationMap: { BET: "BET" },
    });
    const organization = await prisma.organization.upsert({
      where: { shortCode: "BET" },
      update: { name: "Betsoftware" },
      create: { name: "Betsoftware", shortCode: "BET" },
    });
    organizationId = organization.id;
    await prisma.user.create({ data: {
      name: "Test Manager", email: "staff-sync-manager@example.test", role: "approver",
      teamMemberNumber: managerEmployeeCode, position: "Software Technical Lead", organizationId,
    } });
    fetchStub = vi.fn();
    vi.stubGlobal("fetch", fetchStub);
  });

  afterAll(async () => {
    vi.unstubAllGlobals();
    Object.assign(config.staffProfile, originalStaffProfileConfig);
    if (tlsOverride === undefined) delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    else process.env.NODE_TLS_REJECT_UNAUTHORIZED = tlsOverride;
    await prisma.user.deleteMany({ where: { email: { in: [email, objectResponseEmail, "staff-sync-manager@example.test", "staff-sync-ambiguous@example.test", "staff-sync-mismatch@example.test", "staff-sync-miss@example.test", "staff-sync-outage@example.test", "staff-sync-existing-outage@example.test"] } } });
    await prisma.department.deleteMany({ where: { organizationId, name: "Compliance" } });
    await prisma.$disconnect();
  });

  it("creates a first-login profile only after a unique employee-code HIS result", async () => {
    mockResponses([staffRecord()]);
    const created = await syncStaffProfile({
      providerSubject: subject,
      claims: { email, oid: subject },
      graphAccessToken: "graph-token",
    });

    // Graph identity lookup + the primary HIS lookup + the manager HIS
    // re-verification: resolveManager re-verifies the manager against HIS
    // before it will keep trusting the already-linked manager row.
    expect(fetchStub).toHaveBeenCalledTimes(3);
    const graphUrl = new URL(fetchStub.mock.calls[0][0] as string);
    expect(graphUrl.href).toBe("https://graph.microsoft.com/v1.0/me?$select=id,employeeId");
    expect(fetchStub.mock.calls[0][1].headers.authorization).toBe("Bearer graph-token");
    const requestUrl = new URL(fetchStub.mock.calls[1][0] as string);
    expect(requestUrl.searchParams.get("employeeId")).toBe(employeeCodes.primary);
    expect(requestUrl.searchParams.has("name")).toBe(false);
    const managerUrl = new URL(fetchStub.mock.calls[2][0] as string);
    expect(managerUrl.searchParams.get("employeeId")).toBe(managerEmployeeCode);
    expect(created).toMatchObject({
      providerSubject: subject,
      providerIssuer: issuer,
      email,
      name: "Ndaedzo Mukhuba",
      teamMemberNumber: employeeCodes.primary,
      position: "Software Technical Lead",
      staffBranchCode: "BET",
      staffEmploymentStatus: "Active",
      staffEmploymentType: "Permanent",
      organizationId,
      role: "teamMember",
      managerId: expect.any(BigInt),
    });
    expect(created.staffProfileSyncedAt).toBeInstanceOf(Date);
  });

  it("refreshes HIS-owned fields without changing local role or application enablement", async () => {
    const existing = await prisma.user.findUniqueOrThrow({ where: { providerSubject: subject } });
    await prisma.user.update({ where: { id: existing.id }, data: { role: "approver", isActive: false } });
    mockResponses([staffRecord({ fUllName: "Ndaedzo Updated", jobTitle: "Principal Engineer", departmentName: "Compliance" })]);

    const refreshed = await syncStaffProfile({ providerSubject: subject, claims: { email, oid: subject }, graphAccessToken: "graph-token" });

    const requestUrl = new URL(fetchStub.mock.calls[1][0] as string);
    expect(requestUrl.searchParams.get("employeeId")).toBe(employeeCodes.primary);
    expect(refreshed).toMatchObject({
      role: "approver",
      isActive: false,
      name: "Ndaedzo Updated",
      position: "Principal Engineer",
      staffEmploymentStatus: "Active",
      organizationId,
    });
    expect(refreshed.managerId).toBe(existing.managerId);
    expect(refreshed.staffProfileSyncedAt!.getTime()).toBeGreaterThanOrEqual(existing.staffProfileSyncedAt!.getTime());
  });

  it("refuses ambiguous HIS results and blocks employee-code mismatches", async () => {
    const ambiguousSubject = "d2760938-d9b2-4f67-8c9d-7a8fca3b7f56";
    const ambiguousEmail = "staff-sync-ambiguous@example.test";
    mockResponses([staffRecord(), staffRecord({ employeeCode: employeeCodes.ambiguous })], { graphId: ambiguousSubject, employeeId: employeeCodes.ambiguous });
    // Two HIS rows for one verified employee code are not a unique match, so no
    // account may be provisioned for the subject.
    await expect(syncStaffProfile({ providerSubject: ambiguousSubject, claims: { email: ambiguousEmail, oid: ambiguousSubject }, graphAccessToken: "graph-token" }))
      .rejects.toMatchObject({ reason: "ambiguous" });
    expect(await prisma.user.findUnique({ where: { providerSubject: ambiguousSubject } })).toBeNull();

    const mismatchSubject = "e38783a2-3b02-4c09-aacc-2ecbf69a04e8";
    const mismatchEmail = "staff-sync-mismatch@example.test";
    mockResponses([staffRecord({ employeeCode: "OTHER-CODE" })], { graphId: mismatchSubject, employeeId: employeeCodes.mismatch });
    await expect(syncStaffProfile({ providerSubject: mismatchSubject, claims: { email: mismatchEmail, oid: mismatchSubject }, graphAccessToken: "graph-token" }))
      .rejects.toMatchObject({ reason: "his_identity_mismatch" });
    expect(await prisma.user.findUnique({ where: { providerSubject: mismatchSubject } })).toBeNull();
  });

  it.each([
    { status: 404, subject: "c3c2c2a4-8f6e-41a9-9f3e-fb470dd8ca11", email: "staff-sync-miss@example.test", employeeId: employeeCodes.notFound, reason: "not_found" },
    { status: 503, subject: "7be768f6-d419-497a-a071-95f56efac402", email: "staff-sync-outage@example.test", employeeId: employeeCodes.unavailable, reason: "his_server_error" },
  ])("fails closed for an unprovisioned subject when HIS returns $status", async ({ status, subject: providerSubject, email: userEmail, employeeId, reason }) => {
    fetchStub.mockClear();
    fetchStub.mockImplementation(async (input: URL | string) => {
      const url = new URL(String(input));
      const graph = url.hostname === "graph.microsoft.com";
      return new Response(JSON.stringify(graph ? { id: providerSubject, employeeId } : { success: false }), {
        status: graph ? 200 : status,
        headers: { "content-type": "application/json" },
      });
    });
    const skipped = vi.fn();
    // Without an existing linked row there is nothing to preserve, so the
    // optional-failure path must not invent a minimal account.
    await expect(syncStaffProfile({
      providerSubject,
      claims: { email: userEmail, oid: providerSubject },
      graphAccessToken: "graph-token",
      onProfileSyncSkipped: skipped,
    })).rejects.toMatchObject({ reason });
    expect(skipped).toHaveBeenCalledWith(reason, undefined);
    expect(await prisma.user.findUnique({ where: { providerSubject } })).toBeNull();
  });

  it("updates an existing profile's Team Member Code from verified Graph data when HIS is unavailable", async () => {
    const providerSubject = "f2a68171-4410-4e44-b6b8-5bfcd133c550";
    const userEmail = "staff-sync-existing-outage@example.test";
    const existing = await prisma.user.create({ data: {
      name: "Existing Staff",
      email: userEmail,
      role: "teamMember",
      teamMemberNumber: "",
      position: "",
      providerSubject,
      providerIssuer: issuer,
    } });
    fetchStub.mockClear();
    fetchStub.mockImplementation(async (input: URL | string) => {
      const graph = new URL(String(input)).hostname === "graph.microsoft.com";
      return new Response(JSON.stringify(graph ? { id: providerSubject, employeeId: employeeCodes.existingUser } : { success: false }), {
        status: graph ? 200 : 503,
        headers: { "content-type": "application/json" },
      });
    });

    const refreshed = await syncStaffProfile({ providerSubject, claims: { email: userEmail, oid: providerSubject }, graphAccessToken: "graph-token" });

    expect(refreshed.id).toBe(existing.id);
    expect(refreshed.teamMemberNumber).toBe(employeeCodes.existingUser);
    expect(refreshed.position).toBe("");
  });

  it("accepts the documented single-object HIS envelope and normalizes the no-termination sentinel", async () => {
    const objectSubject = "731e983f-1d5d-4560-bcf8-c735e25bd8c8";
    fetchStub.mockClear();
    fetchStub.mockImplementation(async (input: URL | string) => {
      const url = new URL(String(input));
      const body = url.hostname === "graph.microsoft.com"
        ? { id: objectSubject, employeeId: employeeCodes.objectEnvelope }
        : { success: true, data: staffRecord({ email: objectResponseEmail, employeeCode: employeeCodes.objectEnvelope, fullName: "Object Contract User", fUllName: undefined, managerEmployeeCode: "" }) };
      return new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
    });

    const created = await syncStaffProfile({ providerSubject: objectSubject, claims: { email: objectResponseEmail, oid: objectSubject }, graphAccessToken: "graph-token" });

    expect(created.name).toBe("Object Contract User");
    expect(created.staffTerminationDate).toBeNull();
  });

  it("requires Graph to return an employeeId for the same signed-in user", async () => {
    const missingClaimSubject = "a622fa27-381c-4ceb-9bf1-85e6650f4cd9";
    mockResponses([], { graphId: missingClaimSubject, employeeId: "" });
    await expect(syncStaffProfile({ providerSubject: missingClaimSubject, claims: { email: objectResponseEmail, oid: missingClaimSubject }, graphAccessToken: "graph-token" }))
      .rejects.toMatchObject({ reason: "employee_identifier_missing" });
    expect(fetchStub).toHaveBeenCalledOnce();
    expect(await prisma.user.findUnique({ where: { providerSubject: missingClaimSubject } })).toBeNull();
  });

  it("does not query HIS if the Graph profile belongs to another Entra object", async () => {
    const mismatchSubject = "8cf4fa3f-5dc8-4ce9-9876-f1d6caa9e194";
    mockResponses([staffRecord()], { graphId: subject });
    await expect(syncStaffProfile({ providerSubject: mismatchSubject, claims: { email: objectResponseEmail, oid: mismatchSubject }, graphAccessToken: "graph-token" }))
      .rejects.toMatchObject({ reason: "identity_mismatch" });
    expect(fetchStub).toHaveBeenCalledOnce();
    expect(await prisma.user.findUnique({ where: { providerSubject: mismatchSubject } })).toBeNull();
  });
});
