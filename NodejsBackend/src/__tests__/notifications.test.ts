import { afterAll, afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PrismaClient } from "@prisma/client";
import { config } from "../config/env";
import { notificationDedupeKey, queueNotification, queueNotificationSafely } from "../services/notificationService";
import { claimEmailBatch, deliverClaimedEmail, markEmailFailed, type EmailDeliveryTransport } from "../services/emailOutboxWorker";
import request from "supertest";
import { buildApp, getApproverToken, getHrToken, getTeamToken } from "./helpers";

const prisma = new PrismaClient();
const testKeyPrefix = `email-test:${process.pid}:`;
const originalEmailDelivery = { ...config.emailDelivery };

afterAll(async () => {
  await prisma.$disconnect();
});

beforeEach(async () => {
  Object.assign(config.emailDelivery, originalEmailDelivery, { enabled: true, smtpFrom: "ghe-tests@example.test" });
  await prisma.emailOutbox.deleteMany({ where: { dedupeKey: { startsWith: testKeyPrefix } } });
  await prisma.systemConfig.update({ where: { id: "default" }, data: { notificationTemplates: JSON.stringify({
    managerApproval: { subject: "Review [Declaration ID]", body: "Hi [Approving Manager Name], [Team Member Name] submitted [Declaration ID] [Manager Approval Option]." },
    hrApproval: { subject: "HR review [Declaration ID]", body: "Hi [HR Approver Name], review [Declaration ID]." },
    declarationReturned: { subject: "Returned [Declaration ID]", body: "[Team Member Name], [Declaration ID] was returned." },
    declarationDeclined: { subject: "Declined [Declaration ID]", body: "[Team Member Name], [Declaration ID] was declined." },
    declarationApproved: { subject: "Approved [Declaration ID]", body: "[Team Member Name], [Declaration ID] was approved." },
  }) } });
});

afterEach(async () => {
  await prisma.emailOutbox.deleteMany({ where: { dedupeKey: { startsWith: testKeyPrefix } } });
  await prisma.systemConfig.update({ where: { id: "default" }, data: { notificationTemplates: "{}" } });
  Object.assign(config.emailDelivery, originalEmailDelivery);
  vi.restoreAllMocks();
});

async function enqueueTestEmail(suffix: string) {
  const dedupeKey = `${testKeyPrefix}${suffix}`;
  await prisma.$transaction((tx) => queueNotification(tx, "managerApproval", "GHE-TEST-001", 2, dedupeKey, "accept"));
  const email = await prisma.emailOutbox.findUniqueOrThrow({ where: { dedupeKey } });
  // Make this fixture unambiguously due and oldest even when other suites have
  // generated notifications in the shared test database.
  await prisma.emailOutbox.update({ where: { id: email.id }, data: { nextAttemptAt: new Date(0) } });
  return email;
}

describe("PostgreSQL email outbox notifications", () => {
  it("does not enqueue mail while delivery is disabled", async () => {
    config.emailDelivery.enabled = false;
    await prisma.$transaction((tx) => queueNotificationSafely(tx, "managerApproval", "GHE-TEST-001", 2, `${testKeyPrefix}disabled`));
    expect(await prisma.emailOutbox.count({ where: { dedupeKey: `${testKeyPrefix}disabled` } })).toBe(0);
  });

  it("renders the configured template and enqueues through the stored procedure idempotently", async () => {
    await prisma.systemConfig.update({
      where: { id: "default" },
      data: { notificationTemplates: JSON.stringify({
        managerApproval: {
          subject: "Review [Declaration ID]",
          body: "Hi [Approving Manager Name], [Team Member Name] submitted [Declaration ID] ([Manager Approval Option]).",
        },
      }) },
    });
    const dedupeKey = `${testKeyPrefix}idempotent`;
    const stableKey = notificationDedupeKey("managerApproval", "GHE-TEST-001", 91n, 2n);

    await prisma.$transaction(async (tx) => {
      await queueNotification(tx, "managerApproval", "GHE-TEST-001", 2, dedupeKey, "accept");
      await queueNotification(tx, "managerApproval", "GHE-TEST-001", 2, dedupeKey, "accept");
    });

    const [email, count] = await Promise.all([
      prisma.emailOutbox.findUniqueOrThrow({ where: { dedupeKey } }),
      prisma.emailOutbox.count({ where: { dedupeKey } }),
    ]);
    expect(stableKey).toMatch(/^[a-f0-9]{64}$/);
    expect(count).toBe(1);
    expect(email).toMatchObject({
      event: "managerApproval",
      declarationId: "GHE-TEST-001",
      recipientEmail: "sipho@test.com",
      subject: "Review GHE-TEST-001",
      status: "pending",
      attemptCount: 0,
    });
    expect(email.body).toContain("Sipho Approver");
    expect(email.body).toContain("accept");
  });

  it("does not abort a workflow transaction if the database procedure rejects a rendered message", async () => {
    await prisma.systemConfig.update({
      where: { id: "default" },
      data: { notificationTemplates: JSON.stringify({ managerApproval: { subject: "x".repeat(999), body: "Body" } }) },
    });
    const key = `${testKeyPrefix}invalid-template`;
    const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const result = await prisma.$transaction(async (tx) => {
      await queueNotificationSafely(tx, "managerApproval", "GHE-TEST-001", 2, key);
      return tx.approvalOption.count();
    });
    expect(result).toBeGreaterThan(0);
    expect(await prisma.emailOutbox.findUnique({ where: { dedupeKey: key } })).toBeNull();
    expect(consoleError).toHaveBeenCalledWith(expect.stringContaining('"event":"notification_enqueue_failed"'));
  });

  it("claims an outbox item once and records successful delivery without using a real SMTP server", async () => {
    const email = await enqueueTestEmail("success");
    const workerId = `worker:${process.pid}`;
    const [claimed] = await claimEmailBatch(workerId, 10);
    expect(claimed.id).toBe(email.id);
    expect(claimed.attemptCount).toBe(1);
    expect(await claimEmailBatch(`other:${process.pid}`, 10)).toEqual([]);

    const transport: EmailDeliveryTransport = {
      sendMail: vi.fn<EmailDeliveryTransport["sendMail"]>().mockResolvedValue({ messageId: "message-id-test" }),
    };
    await deliverClaimedEmail(claimed, workerId, transport);

    expect(transport.sendMail).toHaveBeenCalledWith(expect.objectContaining({
      to: "sipho@test.com",
      subject: "Review GHE-TEST-001",
      text: expect.stringContaining("GHE-TEST-001"),
      disableFileAccess: true,
      disableUrlAccess: true,
    }));
    await expect(prisma.emailOutbox.findUniqueOrThrow({ where: { id: email.id } })).resolves.toMatchObject({
      status: "sent",
      providerMessageId: "message-id-test",
      attemptCount: 1,
      lockedAt: null,
      lockedBy: null,
    });
  });

  it("records retry backoff and dead-letters after the bounded attempt count", async () => {
    const retryEmail = await enqueueTestEmail("retry");
    const workerId = `retry-worker:${process.pid}`;
    const now = new Date();
    const [claimed] = await claimEmailBatch(workerId, 10, now);
    await markEmailFailed(claimed, workerId, "ETIMEDOUT", now);
    const retryRow = await prisma.emailOutbox.findUniqueOrThrow({ where: { id: retryEmail.id } });
    expect(retryRow.status).toBe("retry");
    expect(retryRow.lastErrorCode).toBe("ETIMEDOUT");
    expect(retryRow.nextAttemptAt.getTime()).toBe(now.getTime() + 30_000);

    await prisma.emailOutbox.update({ where: { id: retryEmail.id }, data: { attemptCount: 4, nextAttemptAt: now } });
    const [lastClaim] = await claimEmailBatch(workerId, 10, now);
    await markEmailFailed(lastClaim, workerId, "EAUTH", now);
    await expect(prisma.emailOutbox.findUniqueOrThrow({ where: { id: retryEmail.id } })).resolves.toMatchObject({
      status: "failed",
      attemptCount: 5,
      lastErrorCode: "EAUTH",
      lockedAt: null,
      lockedBy: null,
    });
  });

  it("uses a deterministic key for the same event and workflow step", () => {
    expect(notificationDedupeKey("hrApproval", "GHE-TEST-001", 17n, 4n))
      .toBe(notificationDedupeKey("hrApproval", "GHE-TEST-001", 17n, 4n));
    expect(notificationDedupeKey("hrApproval", "GHE-TEST-001", 17n, 4n))
      .not.toBe(notificationDedupeKey("hrApproval", "GHE-TEST-001", 18n, 4n));
  });

  it("sends each workflow email to the persisted manager, next approver, or declarer as the workflow advances", async () => {
    const app = buildApp();
    const unique = `EmailRoute${process.pid}`;
    const create = async (value: number, suffix: string) => {
      const response = await request(app).post("/api/declarations").set("Authorization", `Bearer ${getTeamToken()}`).send({
        employee: "Nomvula Team", employeeId: 4, teamMemberNumber: "TM-001", lineManager: "Forged Display Name",
        position: "Brand Manager", department: "Marketing", type: "Gift", counterparty: `${unique}${suffix}`, value,
        submitted: "2026-12-01", approver: "Forged Display Name", status: "Draft", priority: "Medium",
        description: "Email routing POC", relationship: "Test", receivedGiven: "Received", from: "Supplier",
        contactPerson: "Test", biddingProcess: "No", occasion: "Business Meeting", date: "2026-12-01", instances: "1", publicOfficial: "No",
      });
      expect(response.status).toBe(201);
      return response.body.id as string;
    };
    const submit = async (id: string) => request(app).patch(`/api/declarations/${id}/submit`).set("Authorization", `Bearer ${getTeamToken()}`);
    const decide = async (id: string, token: string, decision: string) => request(app).post("/api/workflows/approve").set("Authorization", `Bearer ${token}`).send({ declarationId: id, decision, notes: "Email routing POC" });
    const rows = async (id: string) => prisma.emailOutbox.findMany({ where: { declarationId: id }, orderBy: { createdAt: "asc" } });

    const highValue = await create(1500, "High");
    expect((await rows(highValue))).toHaveLength(0); // Saving a draft does not notify.
    expect((await submit(highValue)).status).toBe(200);
    let emails = await rows(highValue);
    expect(emails).toHaveLength(1);
    expect(emails[0]).toMatchObject({ event: "managerApproval", recipientEmail: "sipho@test.com" });
    expect(emails[0].body).not.toContain("Forged Display Name");

    expect((await decide(highValue, getApproverToken(), "accept")).status).toBe(200);
    emails = await rows(highValue);
    expect(emails[1]).toMatchObject({ event: "hrApproval", recipientEmail: "lindiwe@test.com" });
    expect((await decide(highValue, getHrToken(), "accept")).status).toBe(200);
    emails = await rows(highValue);
    expect(emails[2]).toMatchObject({ event: "declarationApproved", recipientEmail: "nomvula@test.com" });

    const returned = await create(500, "Return");
    await submit(returned);
    expect((await decide(returned, getApproverToken(), "return")).status).toBe(200);
    expect(await prisma.emailOutbox.findFirstOrThrow({ where: { declarationId: returned, event: "declarationReturned" } })).toMatchObject({ event: "declarationReturned", recipientEmail: "nomvula@test.com" });

    const declined = await create(500, "Decline");
    await submit(declined);
    expect((await decide(declined, getApproverToken(), "decline")).status).toBe(200);
    expect(await prisma.emailOutbox.findFirstOrThrow({ where: { declarationId: declined, event: "declarationDeclined" } })).toMatchObject({ event: "declarationDeclined", recipientEmail: "nomvula@test.com" });
  });
});
