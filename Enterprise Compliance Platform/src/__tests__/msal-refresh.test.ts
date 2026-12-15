import { describe, it, expect, vi, beforeEach } from "vitest";

// Real adapter under test; only the MSAL library is mocked.
const mocks = vi.hoisted(() => ({
  acquireTokenSilent: vi.fn(),
  acquireTokenRedirect: vi.fn(),
  getActiveAccount: vi.fn(),
  initialize: vi.fn(),
  loginRedirect: vi.fn(),
  logoutRedirect: vi.fn(),
  handleRedirectPromise: vi.fn(),
  getAllAccounts: vi.fn(() => []),
  setActiveAccount: vi.fn(),
}));

vi.mock("@azure/msal-browser", () => ({
  InteractionRequiredAuthError: class InteractionRequiredAuthError extends Error {
    constructor(message = "interaction_required") {
      super(message);
      this.name = "InteractionRequiredAuthError";
    }
  },
  PublicClientApplication: class {
    acquireTokenSilent = mocks.acquireTokenSilent;
    acquireTokenRedirect = mocks.acquireTokenRedirect;
    getActiveAccount = mocks.getActiveAccount;
    initialize = mocks.initialize;
    loginRedirect = mocks.loginRedirect;
    logoutRedirect = mocks.logoutRedirect;
    handleRedirectPromise = mocks.handleRedirectPromise;
    getAllAccounts = mocks.getAllAccounts;
    setActiveAccount = mocks.setActiveAccount;
  },
}));

async function loadMsal() {
  vi.resetModules();
  return import("../app/auth/msal");
}

describe("MSAL silent-acquisition recovery", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    sessionStorage.clear();
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "false");
    vi.stubEnv("VITE_ENTRA_CLIENT_ID", "test-client");
    vi.stubEnv("VITE_ENTRA_AUTHORITY", "https://login.microsoftonline.com/test-tenant/v2.0");
    vi.stubEnv("VITE_ENTRA_API_SCOPE", "api://test-client/access_as_user");
    mocks.getActiveAccount.mockReturnValue({ username: "a@b.c" });
  });

  it("returns the silent token when acquisition succeeds", async () => {
    const { getApiToken } = await loadMsal();
    mocks.acquireTokenSilent.mockResolvedValue({ accessToken: "silent-token" });
    await expect(getApiToken()).resolves.toBe("silent-token");
    expect(mocks.acquireTokenRedirect).not.toHaveBeenCalled();
  });

  it("still acquires a Graph token for Microsoft users when local employee login is enabled", async () => {
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "true");
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    vi.resetModules();
    mocks.acquireTokenSilent.mockResolvedValue({ accessToken: "graph-token" });
    const { getGraphAccessToken } = await import("../app/auth/msal");
    await expect(getGraphAccessToken()).resolves.toBe("graph-token");
    expect(mocks.acquireTokenSilent).toHaveBeenCalledWith({ scopes: ["User.Read"], account: { username: "a@b.c" } });
  });

  it("initializes Microsoft sign-in after a rejected local session has been cleared", async () => {
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "true");
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    vi.resetModules();
    mocks.initialize.mockResolvedValue(undefined);
    mocks.handleRedirectPromise.mockResolvedValue(null);
    mocks.getActiveAccount.mockReturnValue(null);
    mocks.getAllAccounts.mockReturnValue([]);
    mocks.loginRedirect.mockResolvedValue(undefined);
    const { signIn } = await import("../app/auth/msal");
    await signIn();
    expect(mocks.initialize).toHaveBeenCalledTimes(1);
    expect(mocks.loginRedirect).toHaveBeenCalledTimes(1);
  });

  it("ignores and removes an old E2E token when dummy-user mode is disabled", async () => {
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "false");
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    vi.resetModules();
    sessionStorage.setItem("e2e.auth.token", "token-from-the-test-provider");
    mocks.acquireTokenSilent.mockResolvedValue({ accessToken: "entra-api-token" });
    const { getApiToken } = await import("../app/auth/msal");
    await expect(getApiToken()).resolves.toBe("entra-api-token");
    expect(sessionStorage.getItem("e2e.auth.token")).toBeNull();
  });

  it("does not implicitly select among multiple cached accounts", async () => {
    const { initializeIdentity, signIn } = await loadMsal();
    const accountA = { username: "a@test.com" } as never;
    const accountB = { username: "b@test.com" } as never;
    mocks.getActiveAccount.mockReturnValue(null);
    mocks.getAllAccounts.mockReturnValue([accountA, accountB]);
    mocks.handleRedirectPromise.mockResolvedValue(null);
    await initializeIdentity();
    expect(mocks.setActiveAccount).not.toHaveBeenCalled();
    mocks.loginRedirect.mockResolvedValue(undefined);
    await signIn();
    expect(mocks.loginRedirect).toHaveBeenCalledWith(expect.objectContaining({ prompt: "select_account" }));
  });

  it("leaves the dev landing page available for quick login when Entra config is absent", async () => {
    vi.stubEnv("VITE_ENTRA_CLIENT_ID", "");
    vi.stubEnv("VITE_ENTRA_AUTHORITY", "");
    vi.stubEnv("VITE_ENTRA_API_SCOPE", "");
    const { initializeIdentity } = await loadMsal();
    await expect(initializeIdentity()).resolves.toBeUndefined();
    expect(mocks.initialize).not.toHaveBeenCalled();
  });

  it("restarts interactive sign-in when silent acquisition requires interaction", async () => {
    const { getApiToken } = await loadMsal();
    const { InteractionRequiredAuthError } = await import("@azure/msal-browser");
    mocks.acquireTokenSilent.mockRejectedValue(
      new InteractionRequiredAuthError("interaction_required", "interaction required"),
    );
    await expect(getApiToken()).rejects.toThrow(/redirecting to sign-in/i);
    expect(mocks.acquireTokenRedirect).toHaveBeenCalledTimes(1);
  });

  it("rethrows non-interaction failures without redirecting", async () => {
    const { getApiToken } = await loadMsal();
    mocks.acquireTokenSilent.mockRejectedValue(new Error("network down"));
    await expect(getApiToken()).rejects.toThrow("Identity provider operation failed");
    expect(mocks.acquireTokenRedirect).not.toHaveBeenCalled();
  });
});
