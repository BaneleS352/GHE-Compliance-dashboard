import { defineConfig, devices } from "@playwright/test";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const TEST_JWKS_URL = process.env.E2E_JWKS_URL || "http://127.0.0.1:55439";
const TEST_EMAIL_CAPTURE_URL = process.env.E2E_EMAIL_CAPTURE_URL || "http://127.0.0.1:55444";
const TEST_DATABASE_URL = process.env.E2E_PG_DATABASE_URL || process.env.DATABASE_URL || "";
const HIS_HOST = process.env.E2E_HIS_HOST === "localhost" ? "localhost" : "127.0.0.1";
const API_PORT = process.env.E2E_API_PORT || "3001";
const WEB_PORT = process.env.E2E_WEB_PORT || "5173";
const API_URL = `http://127.0.0.1:${API_PORT}`;
const WEB_URL = `http://localhost:${WEB_PORT}`;
const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");

export default defineConfig({
  testDir: "./e2e",
  timeout: 90000,
  expect: { timeout: 15000 },
  fullyParallel: false,
  retries: 1,
  workers: 1,
  globalSetup: "./e2e/global-setup.ts",
  reporter: [["list"], ["html", { open: "never" }]],
  use: {
    baseURL: WEB_URL,
    headless: true,
    screenshot: "only-on-failure",
    trace: "retain-on-failure",
    actionTimeout: 15000,
    navigationTimeout: 45000,
  },
  projects: [
    {
      name: "desktop",
      use: { ...devices["Desktop Chrome"] },
      // Table-driven flows are desktop UX; mobile card flows are covered
      // separately (see mobile-interactions.spec.ts).
      testIgnore: "mobile-interactions.spec.ts",
    },
    {
      name: "mobile",
      use: { ...devices["Pixel 5"] },
      // Desktop table/admin/report flows are covered by their own specs;
      // mobile-only card journeys live in mobile-interactions.spec.ts.
      testMatch: "mobile-interactions.spec.ts",
    },
  ],
  webServer: [
    {
      command: `dotnet run --no-launch-profile --project "${resolve(REPO_ROOT, "Backend/Backend.csproj")}" --configuration Release --no-build`,
      cwd: REPO_ROOT,
      port: Number(API_PORT),
      timeout: 30000,
      reuseExistingServer: false,
      // The API validates bearer tokens against the isolated OIDC test
      // provider and connects only to the disposable PostgreSQL database
      // prepared by e2e/global-setup.ts.
      env: {
        ASPNETCORE_ENVIRONMENT: "Development",
        ASPNETCORE_URLS: API_URL,
        DATABASE_URL: TEST_DATABASE_URL,
        // The whole browser suite reaches the API through one vite proxy, so
        // it shares a single IP partition. The production default (1000 per
        // 15 minutes) is a per-deployment budget for many real clients and
        // would throttle a 66-test serial run; this is the documented
        // single-peer-IP escape hatch and does not weaken any assertion,
        // since throttling is not under test.
        RATE_LIMIT_MAX: "100000",
        CORS_ORIGIN: WEB_URL,
        OIDC_AUTHORITY: TEST_JWKS_URL,
        OIDC_ISSUER: TEST_JWKS_URL,
        OIDC_AUDIENCE: "ghe-test-api-audience",
        OIDC_ALLOWED_CLIENT_IDS: "test-spa-client-id",
        OIDC_REQUIRED_SCOPE: "access_as_user",
        LOCAL_AUTH_ENABLED: "true",
        SMTP_HOST: "127.0.0.1",
        SMTP_PORT: process.env.E2E_SMTP_PORT || "2525",
        SMTP_FROM: "ghe-e2e@example.invalid",
        HIS_BASE_URL: `https://${HIS_HOST}:${process.env.E2E_HIS_PORT || "55446"}/staff`,
        HIS_ALLOWED_HOSTS: HIS_HOST,
        HIS_TOKEN: "ghe-e2e-test-token",
        STAFF_BRANCH_ORG_MAP: JSON.stringify({ HOLLYWOODBETS: "HB" }),
        GHE_PROTECT_PYTHON: process.env.E2E_PROTECT_PYTHON || (process.platform === "win32" ? "python" : "python3"),
        GHE_PROTECT_SCRIPT: resolve(REPO_ROOT, "Backend/DocumentProtection/protect_document.py"),
        AZURITE_CONNECTION_STRING: process.env.AZURITE_CONNECTION_STRING || "",
        AZURITE_CONTAINER: process.env.E2E_AZURITE_CONTAINER || "ghe-e2e",
      },
    },
    {
      command: `npx vite --port ${WEB_PORT}`,
      cwd: ".",
      port: Number(WEB_PORT),
      timeout: 30000,
      reuseExistingServer: false,
      env: {
        E2E_API_URL: API_URL,
        E2E_JWKS_URL: TEST_JWKS_URL,
        E2E_EMAIL_CAPTURE_URL: TEST_EMAIL_CAPTURE_URL,
        GHE_BACKEND_URL: API_URL,
        VITE_ENABLE_DUMMY_USERS: "true",
        VITE_ENABLE_LOCAL_AUTH: "true",
      },
    },
  ],
});
