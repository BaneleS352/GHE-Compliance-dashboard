import { test, expect, type Page } from "@playwright/test";
import { USERS, AppPage, NewDeclarationPage, apiGet, apiRequest, uniqueFixture } from "./common-helpers";

async function createLowValueDeclaration(page: Page, counterparty: string): Promise<string> {
  const app = new AppPage(page);
  const decl = new NewDeclarationPage(page);
  await app.login(USERS.nomvula.email);
  await app.sidebar("New Declaration");
  await decl.autoFilled(USERS.nomvula.name, USERS.sipho.name);
  await decl.completeLowValueGift(counterparty, `Automated gift from ${counterparty}`);
  await decl.submit();
  const id = await decl.getId();
  expect(id).toMatch(/^GHE-/);
  await decl.closeModal();
  return id;
}

test.beforeEach(async ({ context }) => {
  await context.addInitScript(() => {
    try { localStorage.clear(); } catch { /* storage may be unavailable */ }
  });
});

test.describe("Queue and dashboard interactions", () => {
  test.skip(({ isMobile }) => isMobile, "Runs in the desktop Playwright project");

  test("the Overdue only toggle narrows the queue to SLA-breaching declarations", async ({ page }) => {
    const app = new AppPage(page);
    const counterparty = uniqueFixture("E2E Overdue Supplies");
    const freshId = await createLowValueDeclaration(page, counterparty);

    await app.login(USERS.sipho.email);
    await app.sidebar("Approval Queue");
    const fullPage = { userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] };
    await app.assertWholePage(fullPage);

    const queue = await apiGet<{ items: Array<{ declaration: { id: string; submitted: string } }>; total: number }>(page, "/api/workflows/queue");
    const config = await apiGet<{ slaEscalationDays: number }>(page, "/api/admin/config/public");
    const daysSince = (value: string) => Math.floor((Date.now() - new Date(value).getTime()) / 86400000);
    const overdueTotal = queue.items.filter((item) => daysSince(item.declaration.submitted) >= config.slaEscalationDays).length;

    const showing = page.getByText(/^Showing \d+ declarations$/);
    await expect(showing).toHaveText(`Showing ${queue.total} declarations`);

    await page.getByRole("button", { name: "Overdue only", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(page.getByRole("button", { name: "Overdue: On", exact: true })).toBeVisible();
    await expect(showing).toHaveText(`Showing ${overdueTotal} declarations`);

    await app.search(freshId);
    await app.assertWholePage({ ...fullPage, landmarks: ["Approval Queue", "No declarations match your filters."] });
    await expect(page.getByRole("table").getByRole("row").filter({ hasText: freshId })).toHaveCount(0);
    await expect(page.getByRole("table").getByText("No declarations match your filters.", { exact: true })).toBeVisible();

    await page.getByRole("button", { name: "Overdue: On", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(page.getByRole("button", { name: "Overdue only", exact: true })).toBeVisible();
    await expect(page.getByRole("table").getByRole("row").filter({ hasText: freshId })).toBeVisible();
  });

  test("queue loading and failure states are visible and recover", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.sipho.email);

    let release!: () => void;
    const gate = new Promise<void>((resolve) => { release = resolve; });
    await page.route("**/api/workflows/queue", async (route) => {
      const response = await route.fetch();
      await gate;
      await route.fulfill({ response });
    });
    try {
      await app.sidebar("Approval Queue");
      await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Loading queue…"] });
      await expect(page.getByText("Loading queue…", { exact: true })).toBeVisible();
      release();
      await expect(page.getByText(/actionable approvals awaiting your review/)).toBeVisible();
      await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] });
    } finally {
      release();
      await page.unroute("**/api/workflows/queue");
    }

    await page.route("**/api/workflows/queue", async (route) => {
      await route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error: "Injected queue outage" }) });
    });
    try {
      await app.sidebar("Dashboard");
      await app.sidebar("Approval Queue");
      await expect(page.getByText("Failed to load queue:")).toBeVisible();
    } finally {
      await page.unroute("**/api/workflows/queue");
    }

    await app.sidebar("Dashboard");
    await app.sidebar("Approval Queue");
    await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] });
    await expect(page.getByText(/actionable approvals awaiting your review/)).toBeVisible();
  });

  test("Back from an approval detail returns to the queue", async ({ page }) => {
    const app = new AppPage(page);
    const freshId = await createLowValueDeclaration(page, uniqueFixture("E2E Back Supplies"));

    await app.login(USERS.sipho.email);
    await app.sidebar("Approval Queue");
    await app.clickReviewFor(freshId);

    await expect(page.getByRole("button", { name: "Back", exact: true })).toBeVisible();
    await expect(page.getByRole("heading", { name: "Change History" })).toBeVisible();

    await page.getByRole("button", { name: "Back", exact: true }).click();
    await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] });
    await expect(page.getByText(/actionable approvals awaiting your review/)).toBeVisible();

    await app.search(freshId);
    await expect(page.getByRole("table").getByRole("row").filter({ hasText: freshId })).toBeVisible();
  });

  test("the dashboard surfaces overdue declarations and reconciles department insights", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.sipho.email);
    await app.sidebar("Dashboard");

    const declarations = await apiGet<Array<{ status: string; submitted: string; department: string }>>(page, "/api/declarations");
    const config = await apiGet<{ slaEscalationDays: number }>(page, "/api/admin/config/public");
    const cutoff = Date.now() - config.slaEscalationDays * 86400000;
    const overdue = declarations
      .filter((d) => ["Pending", "Escalated"].includes(d.status) && new Date(d.submitted).getTime() < cutoff)
      .sort((a, b) => new Date(a.submitted).getTime() - new Date(b.submitted).getTime());

    const panelHeading = page.getByText("Overdue 7+ Days", { exact: true });
    await expect(panelHeading).toBeVisible();

    if (overdue.length > 0) {
      await expect(page.getByText("All caught up!")).toHaveCount(0);
      await expect(page.getByRole("button", { name: new RegExp(overdue[0].id) })).toBeVisible();
    } else {
      await expect(page.getByText("All caught up!")).toBeVisible();
    }

    const departmentTable = page.getByRole("table");
    const totalLine = page.locator("p").filter({ hasText: "Total Declarations" });
    await expect(totalLine).toHaveText(new RegExp(`^${declarations.length}\\s+Total Declarations$`));

    const marketingCount = declarations.filter((d) => d.department === "Marketing").length;
    if (marketingCount > 0) {
      const marketingRow = departmentTable.getByRole("row").filter({ hasText: "Marketing" });
      await expect(marketingRow).toBeVisible();
      await expect(marketingRow.getByRole("cell").nth(1)).toHaveText(String(marketingCount));
    }
  });
});
