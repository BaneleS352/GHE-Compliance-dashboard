import { User } from "@/types/declaration";
import { api, ApiClientError } from "@/services/httpClient";
import { activeAccount, clearLocalEmployeeToken, getGraphAccessToken, hasLocalEmployeeSession, signIn, signOut } from "./msal";
import { reportClientError } from "@/services/clientTelemetry";
export async function authenticate(): Promise<void> { await signIn(); }
export function logoutFromIdentityProvider(): void { signOut(); }
export function isIdentityAuthenticated(): boolean { return !!activeAccount(); }
export async function fetchCurrentUser(): Promise<User | null> {
  // No synthetic user: the injected e2e token is a real bearer credential
  // (httpClient attaches it via getApiToken), so /api/auth/me resolves the
  // seeded local row with its real role. A hardcoded stub here would flatten
  // every e2e persona to one role and break role-gated flows.
  const usingLocalSession = hasLocalEmployeeSession();
  try {
    const graphAccessToken = await getGraphAccessToken();
    return await api.get<User>("/api/auth/me", { graphAccessToken });
  } catch (error) {
    if (usingLocalSession && error instanceof ApiClientError && error.status === 401) {
      // Local tokens are short-lived and their development signing key is
      // process-scoped. A backend restart can invalidate a still-cached token;
      // clear it so Entra sign-in or a fresh employee-code login can proceed.
      clearLocalEmployeeToken();
      return null;
    }
    reportClientError(error, {
      feature: "identity",
      operation: "api_auth_me",
      ...(error instanceof ApiClientError ? { status: error.status, requestId: error.requestId } : {}),
    });
    if (error instanceof ApiClientError && error.status >= 500) throw error;
    return null;
  }
}
export function canAccessScreen(user: User | null, screen: string): boolean {
  if (!user) return screen === "landing" || screen === "login";
  const role = user.role;
  if (screen === "admin-reports") return role === "admin" || role === "approver" || user.isAdmin === true || user.isApprover === true;
  if (screen.startsWith("admin-")) return role === "admin" || user.isAdmin === true;
  if (["approver-dashboard", "approval-queue", "approval-detail"].includes(screen)) return role === "approver" || role === "admin" || user.isAdmin === true || user.isApprover === true;
  return ["teamMember", "approver", "admin"].includes(role);
}
