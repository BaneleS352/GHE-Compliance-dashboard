import { expect, test, type Page } from "@playwright/test";
import { AppPage, NewDeclarationPage, USERS, login, uniqueFixture } from "./common-helpers";

interface ApiResult<T> {
  status: number;
  body: T;
}

type ApiMethod = "GET" | "POST" | "PUT" | "PATCH" | "DELETE";

interface ApiInit {
  method?: ApiMethod;
  body?: unknown;
}

interface DeclarationApi {
  id: string;
  status: string;
  description: string;
  counterparty: string;
  workflowSteps?: Array<{ role: string; status: string }>;
}

interface WorkflowInstanceApi {
  declarationId: string;
  steps: Array<{ role: string; status: string; decision: string | null }>;
}

interface AuditEventApi {
  action: string;
}

async function apiRequest<T>(page: Page, path: string, init: ApiInit = {}, providedToken?: string): Promise<ApiResult<T>> {
  return page.evaluate(async ({ requestPath, requestInit, token }) => {
    const bearer = token ?? sessionStorage.getItem("e2e.auth.token");
    if (!bearer) throw new Error("No E2E bearer token is available");
    const response = await fetch(requestPath, {
      method: requestInit.method ?? "GET",
      headers: { "Content-Type": "application/json", Authorization: `Bearer ${bearer}` },
      ...(requestInit.body === undefined ? {} : { body: JSON.stringify(requestInit.body) }),
    });
    const text = await response.text();
    let body: unknown = null;
    if (text) {
      try {
        body = JSON.parse(text) as unknown;
      } catch {
        body = text;
      }
    }
    return { status: response.status, body: body as T };
  }, { requestPath: path, requestInit: init, token: providedToken });
}

async function apiGet<T>(page: Page, path: string, token?: string): Promise<T> {
  const result = await apiRequest<T>(page, path, {}, token);
  expect(result.status, `${path} returned ${result.status}: ${JSON.stringify(result.body)}`).toBe(200);
  return result.body;
}

async function sessionToken(page: Page): Promise<string> {
  const token = await page.evaluate(() => sessionStorage.getItem("e2e.auth.token"));
  if (!token) throw new Error("No E2E bearer token is available");
  return token;
}

/** Creates and submits a low-value declaration through the UI; returns its id. */
async function submitLowValueDeclaration(page: Page, counterparty: string, description: string): Promise<string> {
  const app = new AppPage(page);
  const declaration = new NewDeclarationPage(page);
  await app.login(USERS.nomvula.email);
  await app.sidebar("New Declaration");
  await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
  await declaration.completeLowValueGift(counterparty, description);
  await declaration.submit();
  const id = await declaration.getId();
  expect(id).toMatch(/^GHE-/);
  await declaration.closeModal();
  return id;
}

test.beforeEach(async ({ context }) => {
  await context.addInitScript(() => {
    try { localStorage.clear(); } catch { /* storage may be unavailable */ }
  });
});

test.describe("Adversarial flows – desktop", () => {
  test("cross-organization and non-owner access are denied", async ({ page }) => {
    await login(page, USERS.nomvula.email);
    const own = await apiRequest<DeclarationApi>(page, "/api/declarations/GHE-2025-0011");
    const foreignOwner = await apiRequest<{ error: string }>(page, "/api/declarations/GHE-NPN-0001");
    expect(own.status).toBe(200);
    // A team member is owner-restricted before any organization check.
    expect(foreignOwner.status).toBe(403);
    expect(foreignOwner.body.error).toBe("Cannot view another user's declaration");

    await login(page, USERS.sipho.email);
    // An approver is not owner-restricted, so the organization boundary applies.
    const otherOrg = await apiRequest<{ error: string }>(page, "/api/declarations/GHE-NPN-0001");
    expect(otherOrg.status).toBe(403);
    expect(otherOrg.body.error).toBe("Cannot view declaration from another organization");

    const foreignDraftDelete = await apiRequest<{ error: string }>(
      page, "/api/declarations/GHE-2024-0040", { method: "DELETE" });
    expect(foreignDraftDelete.status).toBe(403);
    expect(foreignDraftDelete.body.error).toBe("Cannot delete another user's declaration");
  });

  test("a submitted declaration cannot be edited, deleted, or submitted again", async ({ page }) => {
    const counterparty = uniqueFixture("E2E Adversarial Lock Supplies");
    const id = await submitLowValueDeclaration(page, counterparty, `Lock checks for ${counterparty}`);

    const edit = await apiRequest<{ error: string }>(
      page, `/api/declarations/${id}`, { method: "PUT", body: { description: "mutated" } });
    const deleteAttempt = await apiRequest<{ error: string }>(
      page, `/api/declarations/${id}`, { method: "DELETE" });
    const resubmit = await apiRequest<{ error: string }>(
      page, `/api/declarations/${id}/submit`, { method: "PATCH" });

    const audit = await apiGet<AuditEventApi[]>(page, `/api/declarations/${id}/audit`);
    const instance = await apiGet<WorkflowInstanceApi>(page, `/api/workflows/instances/${id}`);
    expect(edit.status).toBe(400);
    expect(edit.body.error).toBe("Only drafts or returned declarations can be edited");
    expect(deleteAttempt.status).toBe(400);
    expect(deleteAttempt.body.error).toBe("Only draft declarations can be deleted");
    expect(resubmit.status).toBe(400);
    expect(resubmit.body.error).toBe("Only drafts or returned declarations can be submitted");
    expect(audit.filter((event) => event.action === "submitted")).toHaveLength(1);
    expect(instance.steps).toHaveLength(1);
  });

  test("concurrent approval requests produce exactly one decision", async ({ page }) => {
    const counterparty = uniqueFixture("E2E Adversarial Race Supplies");
    const id = await submitLowValueDeclaration(page, counterparty, `Approval race for ${counterparty}`);

    await login(page, USERS.sipho.email);
    const token = await sessionToken(page);
    const statuses = await page.evaluate(async ({ declarationId, bearer }) => {
      const approve = () => fetch("/api/workflows/approve", {
        method: "POST",
        headers: { "Content-Type": "application/json", Authorization: `Bearer ${bearer}` },
        body: JSON.stringify({ declarationId, decision: "accept", notes: "concurrent" }),
      }).then((response) => response.status);
      return Promise.all([approve(), approve()]);
    }, { declarationId: id, bearer: token });

    expect(statuses.filter((status) => status === 200)).toHaveLength(1);
    expect(statuses.filter((status) => status !== 200)).toHaveLength(1);
    expect(statuses.every((status) => status === 200 || [401, 403, 409].includes(status))).toBe(true);

    const instance = await apiGet<WorkflowInstanceApi>(page, `/api/workflows/instances/${id}`);
    expect(instance.steps.filter((step) => step.status === "approved")).toHaveLength(1);
  });

  test("returned declaration resubmitted with a higher value gains the HR step", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Adversarial Escalation Supplies");
    const description = `Escalation journey for ${counterparty}`;

    await app.login(USERS.nomvula.email);
    await app.sidebar("New Declaration");
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.completeLowValueGift(counterparty, description);
    await declaration.submit();
    const id = await declaration.getId();
    await declaration.closeModal();

    await app.login(USERS.sipho.email);
    await app.sidebar("Approval Queue");
    await app.clickReviewFor(id);
    await app.pickDecision("Return");
    await app.submitDecision();

    await app.login(USERS.nomvula.email);
    await app.sidebar("My Declarations");
    await app.clickEditResubmitFor(id);
    await declaration.waitForDraftDescription(description);
    // Clear the formatted value first and type like a user, then read it back.
    const valueInput = page.locator("#value");
    await valueInput.click();
    await valueInput.press("ControlOrMeta+a");
    await valueInput.press("Delete");
    await valueInput.pressSequentially("1500", { delay: 30 });
    const valueAfterTyping = await valueInput.inputValue();
    expect(valueAfterTyping, `value field after typing: ${valueAfterTyping}`).toMatch(/^1[\s.,]*500/);
    await declaration.substantiation("Higher-value substantiation for the escalation journey");
    const pageErrors: string[] = [];
    page.on("pageerror", (error) => pageErrors.push(error.message));
    await page.click('button:has-text("Submit Declaration")');
    // Capture whichever outcome appears first so a failure reports the real
    // message instead of a bare timeout.
    const success = page.getByText("Declaration Submitted");
    const toast = page.locator("[data-sonner-toast]");
    let appeared = true;
    try {
      await expect
        .poll(async () => (await success.count()) > 0 || (await toast.count()) > 0, { timeout: 20000 })
        .toBe(true);
    } catch {
      appeared = false;
    }
    if (!appeared || (await success.count()) === 0) {
      const invalid = await page.evaluate(() =>
        Array.from(document.querySelectorAll('[aria-invalid="true"]')).map((element) => ({
          id: element.id,
          error: document.getElementById(element.getAttribute("aria-describedby") ?? "")?.textContent ?? "",
        })));
      const buttons = await page.locator('button:has-text("Submit Declaration")').evaluateAll(
        (nodes) => nodes.map((node) => ({
          disabled: (node as HTMLButtonElement).disabled,
          visible: (node as HTMLElement).offsetParent !== null,
        })));
      throw new Error(
        `resubmit failed: valueField=${JSON.stringify(valueAfterTyping)} ` +
        `invalid=${JSON.stringify(invalid)} ` +
        `buttons=${JSON.stringify(buttons)} ` +
        `alerts=${JSON.stringify(await page.locator('[role="alert"]').allInnerTexts())} ` +
        `toasts=${JSON.stringify(await toast.allInnerTexts())} ` +
        `pageErrors=${JSON.stringify(pageErrors)}`);
    }
    await declaration.closeModal();

    const instance = await apiGet<WorkflowInstanceApi>(page, `/api/workflows/instances/${id}`);
    expect(instance.steps.map((step) => step.role)).toContain("hr");
  });

  test("user content cannot inject markup or script", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Adversarial Markup Supplies");

    await app.login(USERS.nomvula.email);
    await app.sidebar("New Declaration");
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.completeLowValueGift(
      `<img src=x onerror="window.__xss=1"> ${counterparty}`,
      `<script>window.__xss=1</script>Markup payload for ${counterparty}`);
    await declaration.submit();
    const id = await declaration.getId();
    await page.getByRole("button", { name: "View Declaration", exact: true }).click();

    const injected = await page.evaluate(() => ({
      flag: (window as unknown as { __xss?: number }).__xss ?? null,
      img: document.querySelectorAll('img[src="x"]').length,
      script: Array.from(document.querySelectorAll("script")).filter((node) => node.textContent?.includes("__xss")).length,
    }));
    expect(injected).toEqual({ flag: null, img: 0, script: 0 });

    const stored = await apiGet<DeclarationApi>(page, `/api/declarations/${id}`);
    expect(stored.counterparty).not.toContain("<img");
    expect(stored.description).not.toContain("<script>");
    expect(stored.description).toContain("Markup payload");
  });

  test("report filters reject invalid or reversed dates", async ({ page }) => {
    await login(page, USERS.admin.email);
    const reversed = await apiRequest<{ error: string }>(
      page, "/api/reports/list?startDate=2026-07-16&endDate=2026-07-15");
    const invalid = await apiRequest<{ error: string }>(
      page, "/api/reports/list?startDate=not-a-date");

    expect(reversed.status).toBe(400);
    expect(reversed.body.error).toBe("Report startDate must not be later than endDate.");
    expect(invalid.status).toBe(400);
    expect(invalid.body.error).toBe("Report dates must be valid ISO dates or timestamps.");
  });

  test("admin status overrides refuse inconsistent transitions", async ({ page }) => {
    await login(page, USERS.admin.email);
    const toDraft = await apiRequest<{ error: string }>(
      page, "/api/declarations/GHE-2025-0011/status", { method: "PATCH", body: { status: "Draft" } });
    const toPending = await apiRequest<{ error: string }>(
      page, "/api/declarations/GHE-2024-0040/status", { method: "PATCH", body: { status: "Pending" } });

    expect(toDraft.status).toBe(400);
    expect(toDraft.body.error).toContain("Cannot reset a declaration with workflow history to Draft");
    expect(toPending.status).toBe(400);
    expect(toPending.body.error).toContain("Cannot set Pending without an outstanding workflow approval step");
  });

  test("list and search parameters are bounded", async ({ page }) => {
    await login(page, USERS.nomvula.email);
    const huge = await apiGet<DeclarationApi[]>(page, "/api/declarations?limit=1000&offset=-5");
    const hostile = await apiGet<DeclarationApi[]>(
      page, `/api/declarations?search=${encodeURIComponent("%_' OR 1=1 --")}`);
    expect(huge.length).toBeLessThanOrEqual(100);
    expect(Array.isArray(hostile)).toBe(true);
  });
});
