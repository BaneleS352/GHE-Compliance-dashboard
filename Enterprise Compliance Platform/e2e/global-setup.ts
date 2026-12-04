import { execFileSync, spawn } from "child_process";
import { createServer as createHttpsServer } from "node:https";
import { createConnection } from "node:net";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { existsSync, readFileSync } from "node:fs";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);
const HIS_HOST = process.env.E2E_HIS_HOST === "localhost" ? "localhost" : "127.0.0.1";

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

async function startHisFixture(certPath: string, keyPath: string): Promise<{
  close: () => Promise<void>;
}> {
  const port = Number(process.env.E2E_HIS_PORT || 55446);
  const server = createHttpsServer({
    cert: readFileSync(certPath),
    key: readFileSync(keyPath),
  }, (request, response) => {
    response.setHeader("content-type", "application/json");
    const requestUrl = new URL(request.url || "/", `https://${HIS_HOST}:${port}`);
    const employeeCode = requestUrl.searchParams.get("employeeId") || requestUrl.searchParams.get("employeeCode");
    if (request.method !== "GET" || requestUrl.pathname !== "/staff" ||
        request.headers.authorization !== "Bearer ghe-e2e-test-token") {
      response.statusCode = 404;
      response.end(JSON.stringify({ success: false, data: [] }));
      return;
    }
    const profiles: Record<string, Record<string, string>> = {
      "HB-204478": {
        employeeCode: "HB-204478",
        fullName: "Nomvula Dlamini",
        email: "nomvula@hb.co.za",
        departmentName: "Marketing",
        jobTitle: "Senior Brand Manager",
        branchName: "HOLLYWOODBETS",
        managerEmployeeCode: "HB-10001",
      },
      "HB-10001": {
        employeeCode: "HB-10001",
        fullName: "Sipho Nkosi",
        email: "sipho@hb.co.za",
        departmentName: "Marketing",
        jobTitle: "Line Manager",
        branchName: "HOLLYWOODBETS",
        managerEmployeeCode: "",
      },
    };
    const profile = employeeCode ? profiles[employeeCode] : undefined;
    if (!profile) {
      response.end(JSON.stringify({ success: false, data: [] }));
      return;
    }
    response.end(JSON.stringify({
      success: true,
      data: [{ ...profile, employmentStatus: "Active", employmentType: "Permanent" }],
    }));
  });
  await new Promise<void>((resolveListening, reject) => {
    server.once("error", reject);
    server.listen(port, HIS_HOST, resolveListening);
  });
  return {
    close: () => new Promise<void>((resolveClosed, reject) => {
      server.close((error) => error ? reject(error) : resolveClosed());
      server.closeAllConnections();
    }),
  };
}

// Playwright E2E runs against PostgreSQL (numeric identifier cutover —
// SQLite is no longer supported). Provide a dedicated database via
// E2E_PG_DATABASE_URL (CI) or DATABASE_URL (local `docker compose up -d db`).
async function globalSetup() {
  const repoRoot = resolve(__dirname, "../..");
  const backendDir = resolve(__dirname, "../../NodejsBackend");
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
    EMAIL_API: emailCaptureUrl,
  };
  process.env.DATABASE_URL = pgUrl;

  await assertAzuriteReady();
  const prismaBin = resolve(backendDir, "node_modules/prisma/build/index.js");
  const tsxBin = resolve(backendDir, "node_modules/tsx/dist/cli.mjs");
  const migrationEnv = {
    ...env,
    ASPNETCORE_ENVIRONMENT: "Development",
    DATABASE_MIGRATION_URL: pgUrl,
  };
  execFileSync("dotnet", [
    "run", "--no-launch-profile", "--project", resolve(repoRoot, "Backend/Backend.csproj"),
    "--configuration", "Release", "--no-build", "--", "--migrate",
  ], { cwd: repoRoot, stdio: "inherit", env: migrationEnv });

  // The seed remains a temporary migration fixture: it writes deterministic
  // browser data and provider identity links after the .NET migration job has
  // created the schema. It does not start or serve the Node API.
  execFileSync(process.execPath, [tsxBin, "src/seed.ts"], { cwd: backendDir, stdio: "inherit", env });

  // Until the provider itself is ported to .NET, use the Node test utility as
  // an isolated OIDC/JWKS helper. The bearer tokens are validated by ASP.NET.
  const smtpCert = process.env.GHE_E2E_SMTP_CERT;
  const smtpKey = process.env.GHE_E2E_SMTP_KEY;
  if (!smtpCert || !smtpKey || !existsSync(smtpCert) || !existsSync(smtpKey)) {
    throw new Error("E2E requires the test-only SMTP TLS certificate and key from GHE_E2E_SMTP_CERT/GHE_E2E_SMTP_KEY");
  }
  const hisFixture = await startHisFixture(smtpCert, smtpKey);
  const jwksUrl = process.env.E2E_JWKS_URL || "http://127.0.0.1:55439";
  const jwksEndpoint = new URL("/discovery/v2.0/keys", jwksUrl);
  const jwksPort = jwksEndpoint.port || (jwksEndpoint.protocol === "https:" ? "443" : "80");
  const jwksProcess = spawn(process.execPath, [tsxBin, "src/scripts/test-jwks-server.ts"], {
    cwd: backendDir,
    env: { ...env, TEST_JWKS_PORT: jwksPort },
    stdio: "ignore",
  });
  const emailProcess = spawn(process.execPath, [tsxBin, "src/scripts/local-email-emulator.ts"], {
    cwd: backendDir,
    env: {
      ...env,
      LOCAL_SMTP_PORT: process.env.E2E_SMTP_PORT || "2525",
      LOCAL_EMAIL_INBOX_PORT: new URL(emailCaptureUrl).port || "80",
      LOCAL_SMTP_TLS_CERT: smtpCert,
      LOCAL_SMTP_TLS_KEY: smtpKey,
    },
    stdio: "ignore",
  });
  let launchError: Error | undefined;
  jwksProcess.once("error", (error) => {
    launchError = error;
  });
  emailProcess.once("error", (error) => {
    launchError = error;
  });
  const deadline = Date.now() + 30000;
  let providerReady = false;
  let emailReady = false;
  try {
    while (Date.now() < deadline && (!providerReady || !emailReady)) {
      if (launchError) throw launchError;
      if (jwksProcess.exitCode !== null || jwksProcess.signalCode !== null) {
        throw new Error(
          `Test JWKS provider exited (code ${jwksProcess.exitCode}, signal ${jwksProcess.signalCode})`
        );
      }
      if (emailProcess.exitCode !== null || emailProcess.signalCode !== null) {
        throw new Error(
          `Test SMTP/email helper exited (code ${emailProcess.exitCode}, signal ${emailProcess.signalCode})`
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
    jwksProcess.kill();
    emailProcess.kill();
    await hisFixture.close();
    throw error;
  }

  return async () => {
    jwksProcess.kill();
    emailProcess.kill();
    await hisFixture.close();
  };
}

export default globalSetup;
