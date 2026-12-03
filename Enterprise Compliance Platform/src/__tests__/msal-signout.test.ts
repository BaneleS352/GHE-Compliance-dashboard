import { beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => ({ logoutRedirect: vi.fn() }));

vi.mock("@azure/msal-browser", () => ({
  InteractionRequiredAuthError: class InteractionRequiredAuthError extends Error {},
  PublicClientApplication: class {
    logoutRedirect = mocks.logoutRedirect;
  },
}));

describe("test-session sign-out", () => {
  beforeEach(() => {
    vi.resetModules();
    vi.clearAllMocks();
    sessionStorage.clear();
  });

  it("clears both local and injected tokens when both test modes are enabled", async () => {
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "true");
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    sessionStorage.setItem("ghe.local.auth.token", "local-token");
    sessionStorage.setItem("e2e.auth.token", "injected-token");
    const { signOut } = await import("../app/auth/msal");

    signOut();

    expect(sessionStorage.getItem("ghe.local.auth.token")).toBeNull();
    expect(sessionStorage.getItem("e2e.auth.token")).toBeNull();
    expect(mocks.logoutRedirect).not.toHaveBeenCalled();
  });

  it("purges a stale e2e token when its test mode is disabled, then signs out of Microsoft", async () => {
    vi.stubEnv("VITE_ENABLE_LOCAL_AUTH", "false");
    vi.stubEnv("VITE_ENABLE_DUMMY_USERS", "false");
    vi.stubEnv("VITE_ENTRA_CLIENT_ID", "test-client-id");
    vi.stubEnv("VITE_ENTRA_AUTHORITY", "https://login.test/tenant");
    vi.stubEnv("VITE_ENTRA_API_SCOPE", "api://test-client-id/access_as_user");
    sessionStorage.setItem("e2e.auth.token", "injected-token");
    const { signOut } = await import("../app/auth/msal");

    signOut();

    // e2eToken() purges the stale injected token as soon as dummy-users mode
    // is disabled (it must not shadow a Microsoft session), so signOut sees
    // no test session and takes the Microsoft logout path.
    expect(sessionStorage.getItem("e2e.auth.token")).toBeNull();
    expect(mocks.logoutRedirect).toHaveBeenCalledTimes(1);
  });
});
