import request from "supertest";
import { beforeAll, describe, expect, it, vi } from "vitest";
import { buildApp } from "./helpers";
import { prisma } from "../config/prisma";
import { hashLocalPassword } from "../services/localAuth";
import * as emailWorker from "../services/emailOutboxWorker";

describe("local password recovery", () => {
  const app = buildApp();
  let emailBody = "";

  beforeAll(async () => {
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

  it("returns the same generic response for unknown and eligible employee IDs", async () => {
    const unknown = await request(app).post("/api/auth/local/forgot-password").send({ employeeId: "999999" });
    const known = await request(app).post("/api/auth/local/forgot-password").send({ employeeId: "1" });
    expect(unknown.status).toBe(202);
    expect(known.status).toBe(202);
    expect(unknown.body.message).toBe(known.body.message);
    expect(typeof unknown.body.challengeId).toBe("string");
    expect(typeof known.body.challengeId).toBe("string");
  });

  it("starts employee-ID login with an email OTP and masked email hint", async () => {
    const started = await request(app).post("/api/auth/local/start").send({ employeeId: "1", password: "RecoveryTestPassword!2026" });
    expect(started.status).toBe(202);
    expect(started.body.emailHint).toMatch(/^••••/);
    expect(emailBody).toContain("emailSubject");
    expect(emailBody).toContain("GHE employee sign-in verification code");
  });

  it("accepts the captured OTP once and returns a local session after reset", async () => {
    const started = await request(app).post("/api/auth/local/forgot-password").send({ employeeId: "1" });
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
});
