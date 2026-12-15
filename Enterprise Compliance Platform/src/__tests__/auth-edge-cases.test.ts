import { describe, it, expect, vi, beforeEach } from "vitest";
import { authenticate, canAccessScreen, fetchCurrentUser, isIdentityAuthenticated, logoutFromIdentityProvider } from "../app/auth/authService";
import { activeAccount, signIn, signOut, getApiToken, getGraphAccessToken, hasLocalEmployeeSession, clearLocalEmployeeToken } from "../app/auth/msal";
import { reportClientError } from "../services/clientTelemetry";

vi.mock("../app/auth/msal", () => ({
  activeAccount: vi.fn(() => null),
  signIn: vi.fn(),
  signOut: vi.fn(),
  getApiToken: vi.fn(),
  getGraphAccessToken: vi.fn(),
  hasLocalEmployeeSession: vi.fn(() => false),
  clearLocalEmployeeToken: vi.fn(),
  initializeIdentity: vi.fn(),
}));

vi.mock("../services/clientTelemetry", () => ({ reportClientError: vi.fn() }));

beforeEach(() => {
  vi.restoreAllMocks();
  vi.clearAllMocks();
  vi.mocked(getApiToken).mockResolvedValue("msal-test-token");
  vi.mocked(getGraphAccessToken).mockResolvedValue("msal-graph-test-token");
  vi.mocked(hasLocalEmployeeSession).mockReturnValue(false);
});

describe("Auth — MSAL adapter contract", () => {
  it("authenticate() starts provider sign-in (no passwords)", async () => {
    await authenticate();
    expect(signIn).toHaveBeenCalledTimes(1);
  });

  it("isIdentityAuthenticated reflects the MSAL account", () => {
    vi.mocked(activeAccount).mockReturnValue(null);
    expect(isIdentityAuthenticated()).toBe(false);
    vi.mocked(activeAccount).mockReturnValue({ username: "a@b.c" } as never);
    expect(isIdentityAuthenticated()).toBe(true);
  });

  it("logout clears the provider session", () => {
    logoutFromIdentityProvider();
    expect(signOut).toHaveBeenCalledTimes(1);
  });

  it("API calls carry the MSAL bearer token", async () => {
    const spy = vi.spyOn(globalThis, "fetch").mockResolvedValue({
      ok: true, status: 200,
      json: () => Promise.resolve({ id: 1, email: "admin@hb.co.za", role: "admin" }),
      headers: new Headers(),
    } as Response);
    await fetchCurrentUser();
    const [, options] = spy.mock.calls[0] as [string, { headers: Record<string, string> }];
    expect(options.headers.Authorization).toBe("Bearer msal-test-token");
    expect(options.headers["X-Microsoft-Graph-Token"]).toBe("msal-graph-test-token");
  });

  it("fetchCurrentUser returns null on a 401", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue({ ok: false, status: 401, json: () => Promise.resolve({ error: "Unauthorized" }), headers: new Headers() } as Response);
    await expect(fetchCurrentUser()).resolves.toBeNull();
  });

  it("clears a rejected local session so it cannot mask a later Microsoft login", async () => {
    vi.mocked(hasLocalEmployeeSession).mockReturnValue(true);
    vi.spyOn(globalThis, "fetch").mockResolvedValue({ ok: false, status: 401, json: () => Promise.resolve({ error: "Invalid or expired token" }), headers: new Headers() } as Response);
    await expect(fetchCurrentUser()).resolves.toBeNull();
    expect(clearLocalEmployeeToken).toHaveBeenCalledTimes(1);
    expect(reportClientError).not.toHaveBeenCalled();
  });

  it("fetchCurrentUser returns the refreshed server user", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue({ ok: true, status: 200, json: () => Promise.resolve({ id: 1, name: "Updated User", email: "u@test.com", role: "teamMember" }), headers: new Headers() } as Response);
    await expect(fetchCurrentUser()).resolves.toMatchObject({ id: 1, name: "Updated User" });
  });

  it("no raw token is persisted in localStorage by the auth flow", async () => {
    localStorage.clear();
    await fetchCurrentUser();
    expect(localStorage.getItem("ghe.auth.token")).toBeNull();
  });

  it("only admin can access admin screens", () => {
    const admin = { role: "admin" } as never;
    const approver = { role: "approver" } as never;
    const member = { role: "teamMember" } as never;
    expect(canAccessScreen(admin, "admin-users")).toBe(true);
    expect(canAccessScreen(approver, "admin-users")).toBe(false);
    expect(canAccessScreen(member, "admin-users")).toBe(false);
    expect(canAccessScreen(null, "admin-users")).toBe(false);
  });

  it("approver can access approval queue", () => {
    const approver = { role: "approver" } as never;
    const member = { role: "teamMember" } as never;
    expect(canAccessScreen(approver, "approval-queue")).toBe(true);
    expect(canAccessScreen(member, "approval-queue")).toBe(false);
  });

  it("effective Salary Manager approver can access approval screens without an approver role", () => {
    const salaryManager = { role: "teamMember", isApprover: true } as never;
    expect(canAccessScreen(salaryManager, "approver-dashboard")).toBe(true);
    expect(canAccessScreen(salaryManager, "approval-queue")).toBe(true);
    expect(canAccessScreen(salaryManager, "approval-detail")).toBe(true);
    expect(canAccessScreen(salaryManager, "admin-users")).toBe(false);
  });

  it("configured admin code grants admin screen access without changing the normal role", () => {
    const employeeAdmin = { role: "teamMember", isAdmin: true } as never;
    const legacyAdmin = { role: "admin" } as never;
    const adminApprover = { role: "admin", isApprover: true } as never;
    expect(canAccessScreen(employeeAdmin, "admin-dashboard")).toBe(true);
    expect(canAccessScreen(employeeAdmin, "admin-users")).toBe(true);
    expect(canAccessScreen(employeeAdmin, "approval-queue")).toBe(false);
    expect(canAccessScreen(legacyAdmin, "approval-queue")).toBe(false);
    expect(canAccessScreen(adminApprover, "approval-queue")).toBe(true);
  });

  it("any authenticated role can access new-declaration", () => {
    const member = { role: "teamMember" } as never;
    const approver = { role: "approver" } as never;
    expect(canAccessScreen(member, "new-declaration")).toBe(true);
    expect(canAccessScreen(approver, "new-declaration")).toBe(true);
  });

  it("unauthenticated users can only reach landing/login", () => {
    expect(canAccessScreen(null, "landing")).toBe(true);
    expect(canAccessScreen(null, "login")).toBe(true);
    expect(canAccessScreen(null, "new-declaration")).toBe(false);
  });
});
