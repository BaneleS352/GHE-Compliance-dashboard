import { execFileSync, spawn } from "child_process";
import { createConnection } from "node:net";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { existsSync } from "node:fs";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);

async function assertAzuriteReady(): Promise<void> {
  const connectionString = process.env.AZURITE_CONNECTION_STRING || "";
  const endpointText = connectionString
    .split(";")
    .find((part) => part.trim().toLowerCase().startsWith("blobendpoint="))
    ?.slice("BlobEndpoint=".length) || "http://127.0.0.1:10000";
  const endpoint = new URL(endpointText);
  const port = Number(endpoint.port || 80);
  const host = endpoint.hostname.replace(/^\[|\]$/g, "");
  await new Promise<void>((resolveReady, reject) => {
    const socket = createConnection({ host, port });
    const fail = (message: string) => {
      socket.destroy();
      reject(new Error(message));
    };
    socket.setTimeout(5000);
    socket.once("connect", () => {
      socket.destroy();
      resolveReady();
    });
    socket.once("timeout", () => fail(`Timed out connecting to Azurite at ${endpointText}`));
    socket.once("error", (error: Error) => fail(`Playwright attachment tests require Azurite at ${endpointText}: ${error.message}`));
  });
}

// Playwright E2E runs against PostgreSQL (numeric identifier cutover —
// SQLite is no longer supported). Provide a dedicated database via
// E2E_PG_DATABASE_URL (CI) or DATABASE_URL (local `docker compose up -d db`).
async function globalSetup() {
  const repoRoot = resolve(__dirname, "../..");
  const pgUrl = process.env.E2E_PG_DATABASE_URL || process.env.DATABASE_URL || "";
  if (!pgUrl.startsWith("postgres")) {
    throw new Error(
      "E2E requires a PostgreSQL database: set E2E_PG_DATABASE_URL (or DATABASE_URL) to a postgres(ql) URL, e.g. via `docker compose up -d db`."
    );
  }
  const testIssuer = process.env.E2E_JWKS_URL || "http://127.0.0.1:55439";
  const emailCaptureUrl = process.env.E2E_EMAIL_CAPTURE_URL || "http://127.0.0.1:55444";
  const env = {
    ...process.env,
    DATABASE_URL: pgUrl,
    NODE_ENV: "test",
    OIDC_ISSUER: testIssuer,
    GHE_TEST_IDENTITY_SEED: "true",
    LOCAL_AUTH_ENABLED: "true",
  };
  process.env.DATABASE_URL = pgUrl;

  await assertAzuriteReady();
  const fixturesProject = resolve(repoRoot, "Tools/GheFixtures/GheFixtures.csproj");
  const migrationEnv = {
    ...env,
    ASPNETCORE_ENVIRONMENT: "Development",
    DATABASE_MIGRATION_URL: pgUrl,
  };
  execFileSync("dotnet", [
    "run", "--no-launch-profile", "--project", resolve(repoRoot, "Backend/Backend.csproj"),
    "--configuration", "Release", "--no-build", "--", "--migrate",
  ], { cwd: repoRoot, stdio: "inherit", env: migrationEnv });

  // Deterministic browser dataset + provider identity links for the
  // throwaway test issuer, written by the .NET fixture tool.
  execFileSync("dotnet", [
    "run", "--no-launch-profile", "--project", fixturesProject,
    "--configuration", "Release", "--no-build", "--", "seed",
  ], { cwd: repoRoot, stdio: "inherit", env });

  const smtpCert = process.env.GHE_E2E_SMTP_CERT;
  const smtpKey = process.env.GHE_E2E_SMTP_KEY;
  if (!smtpCert || !smtpKey || !existsSync(smtpCert) || !existsSync(smtpKey)) {
    throw new Error("E2E requires the test-only SMTP TLS certificate and key from GHE_E2E_SMTP_CERT/GHE_E2E_SMTP_KEY");
  }

  // One .NET process serves the isolated OIDC/JWKS provider, the SMTP capture
  // inbox, and the HTTPS HIS staff stub. Tokens are still validated by the
  // ASP.NET backend exactly as in production.
  const fixturesProcess = spawn("dotnet", [
    "run", "--no-launch-profile", "--project", fixturesProject,
    "--configuration", "Release", "--no-build", "--", "serve",
  ], {
    cwd: repoRoot,
    env: {
      ...env,
      GHE_E2E_SMTP_CERT: smtpCert,
      GHE_E2E_SMTP_KEY: smtpKey,
    },
    stdio: "ignore",
  });
  let launchError: Error | undefined;
  fixturesProcess.once("error", (error) => {
    launchError = error;
  });
  const jwksEndpoint = new URL("/discovery/v2.0/keys", testIssuer);
  const deadline = Date.now() + 30000;
  let providerReady = false;
  let emailReady = false;
  try {
    while (Date.now() < deadline && (!providerReady || !emailReady)) {
      if (launchError) throw launchError;
      if (fixturesProcess.exitCode !== null || fixturesProcess.signalCode !== null) {
        throw new Error(
          `Fixture host exited (code ${fixturesProcess.exitCode}, signal ${fixturesProcess.signalCode})`
        );
      }
      if (!providerReady) {
        try {
          providerReady = (await fetch(jwksEndpoint)).ok;
        } catch {
          // The provider may need a moment to start listening.
        }
      }
      if (!emailReady) {
        try {
          emailReady = (await fetch(`${emailCaptureUrl}/messages`)).ok;
        } catch {
          // The SMTP/email capture helper may need a moment to start.
        }
      }
      if (providerReady && emailReady) break;
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    if (!providerReady) {
      throw new Error(`Test JWKS provider did not start at ${jwksEndpoint}`);
    }
    if (!emailReady) throw new Error(`Test SMTP/email capture helper did not start at ${emailCaptureUrl}`);
  } catch (error) {
    fixturesProcess.kill();
    throw error;
  }

  return async () => {
    fixturesProcess.kill();
  };
}

export default globalSetup;
