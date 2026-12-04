import request from "supertest";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";
import { buildApp } from "./helpers";
import { prisma } from "../config/prisma";
import { hashLocalPassword } from "../services/localAuth";
import * as emailWorker from "../services/emailOutboxWorker";

// /local/start provisions from HIS before it issues an OTP, and the fixture
// admin has no live HIS record. Serve the exact row the route consumes so the
// recovery flow is exercised without an upstream dependency; everything else
// in staffProfileSync (error class, syncStaffProfile) stays real.
vi.mock("../services/staffProfileSync", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../services/staffProfileSync")>();
  return {
    ...actual,
    provisionStaffFromHIS: vi.fn(async () => {
      const { prisma: db } = await import("../config/prisma");
      return db.user.findUniqueOrThrow({ where: { id: 1n } });
    }),
  };
});

describe("local password recovery", () => {
  const app = buildApp();
  let emailBody = "";
  let originalUser: { localAuthEnabled: boolean; isActive: boolean; passwordHash: string | null; passwordEnrollmentRequired: boolean };

  beforeAll(async () => {
    const user = await prisma.user.findUniqueOrThrow({ where: { id: 1n }, select: { localAuthEnabled: true, isActive: true, passwordHash: true, passwordEnrollmentRequired: true } });
    originalUser = user;
    vi.spyOn(emailWorker, "createSmtpTransport").mockReturnValue({
      sendMail: vi.fn(async (message) => {
        emailBody = JSON.stringify({ toEmail: message.to, emailSubject: message.subject, emailBody: message.text });
        return { messageId: "smtp-test-message" };
      }),
      close: vi.fn(),
    } as unknown as ReturnType<typeof emailWorker.createSmtpTransport>);
    await prisma.user.update({
      where: { id: 1n },
      data: {
        localAuthEnabled: true,
        isActive: true,
        passwordHash: await hashLocalPassword("RecoveryTestPassword!2026"),
        passwordEnrollmentRequired: false,
      },
    });
  });

  afterAll(async () => {
    if (originalUser) await prisma.user.update({ where: { id: 1n }, data: originalUser });
    vi.restoreAllMocks();
  });

  it("returns the same generic response for unknown and eligible employee codes", async () => {
    const unknown = await request(app).post("/api/auth/local/forgot-password").send({ employeeCode: "NO-SUCH-CODE" });
    const known = await request(app).post("/api/auth/local/forgot-password").send({ employeeCode: "adm-001" });
    expect(unknown.status).toBe(202);
    expect(known.status).toBe(202);
    expect(unknown.body.message).toBe(known.body.message);
    expect(typeof unknown.body.challengeId).toBe("string");
    expect(typeof known.body.challengeId).toBe("string");
  });

  it("starts employee-code login with an email OTP sent to the matched account", async () => {
    const started = await request(app).post("/api/auth/local/start").send({ employeeCode: "ADM-001", password: "RecoveryTestPassword!2026" });
    expect(started.status).toBe(202);
    expect(started.body.emailHint).toMatch(/^••••/);
    expect(JSON.parse(emailBody)).toMatchObject({ toEmail: "admin@test.com", emailSubject: "GHE employee sign-in verification code" });
  });

  it("accepts the captured OTP once and returns a local session after reset", async () => {
    const started = await request(app).post("/api/auth/local/forgot-password").send({ employeeCode: "ADM-001" });
    const message = JSON.parse(emailBody) as { emailBody: string };
    const code = message.emailBody.match(/code is (\d{6})/)?.[1] ?? "";
    const completed = await request(app).post("/api/auth/local/forgot-password/verify").send({
      challengeId: started.body.challengeId,
      code,
      newPassword: "RecoveryResetPassword!2026",
    });
    expect(completed.status).toBe(200);
    expect(typeof completed.body.accessToken).toBe("string");
    const session = await request(app)
      .get("/api/auth/me")
      .set("Authorization", `Bearer ${completed.body.accessToken}`);
    expect(session.status).toBe(200);
    expect(session.body).toMatchObject({ id: 1, email: "admin@test.com", role: "admin" });
    const replay = await request(app).post("/api/auth/local/forgot-password/verify").send({
      challengeId: started.body.challengeId,
      code,
      newPassword: "RecoveryResetPassword!2026",
    });
    expect(replay.status).toBe(401);
  });

  it("completes first-time employee-code enrollment from the emailed OTP", async () => {
    await prisma.user.update({
      where: { id: 1n },
      data: { passwordHash: await hashLocalPassword("RecoveryTestPassword!2026"), passwordEnrollmentRequired: true },
    });
    const started = await request(app).post("/api/auth/local/start").send({ employeeCode: "ADM-001", password: "RecoveryTestPassword!2026" });
    expect(started.status).toBe(202);
    const { emailBody: body } = JSON.parse(emailBody) as { emailBody: string };
    const code = body.match(/code is (\d{6})/)?.[1] ?? "";
    const verified = await request(app).post("/api/auth/local/verify").send({ challengeId: started.body.challengeId, code });
    expect(verified.body).toMatchObject({ enrollmentRequired: true, enrollmentToken: started.body.challengeId });
    const enrolled = await request(app).post("/api/auth/local/enroll").send({ enrollmentToken: verified.body.enrollmentToken, newPassword: "EmployeeEnrolledPassword!2026" });
    expect(enrolled.status).toBe(200);
    expect(typeof enrolled.body.accessToken).toBe("string");
    await prisma.user.update({ where: { id: 1n }, data: { passwordEnrollmentRequired: false } });
  });
});
