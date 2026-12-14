import { test, expect, type Page } from "@playwright/test";
import { USERS, AppPage, NewDeclarationPage, uniqueFixture } from "./common-helpers";

async function createLowValueDeclaration(page: Page, counterparty: string): Promise<string> {
  const app = new AppPage(page);
  const declaration = new NewDeclarationPage(page);
  await app.login(USERS.nomvula.email);
  await app.sidebar("New Declaration");
  await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
  await declaration.completeLowValueGift(counterparty, `Automated gift from ${counterparty}`);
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

test.describe("Change History", () => {
  test.skip(({ isMobile }) => isMobile, "Runs in the desktop Playwright project");

  test("a new declaration records its creation in Change History", async ({ page }) => {
    const app = new AppPage(page);
    const counterparty = uniqueFixture("E2E History Supplies");
    const id = await createLowValueDeclaration(page, counterparty);

    await app.login(USERS.nomvula.email);
    await app.sidebar("My Declarations");
    await app.search(id);
    const row = page.getByRole("table").getByRole("row").filter({ hasText: id });
    await expect(row).toBeVisible();
    await row.getByRole("button", { name: "View", exact: true }).click();
    await app.assertWholePage({ userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["Change History"] });

    const panel = page.getByRole("heading", { name: "Change History" }).locator("..");
    await expect(panel.getByText("Declaration created")).toBeVisible();
    await expect(panel.getByText("Declaration submitted")).toBeVisible();
    await expect(panel.getByText("By Nomvula Dlamini").first()).toBeVisible();

    await panel.locator("summary").first().click();
    await app.assertCurrentPage();
    await expect(panel.locator("pre").first()).toContainText(counterparty);
  });

  test("a failed audit request is visible and recovers on the next view", async ({ page }) => {
    const app = new AppPage(page);
    const counterparty = uniqueFixture("E2E History Failure Supplies");
    const id = await createLowValueDeclaration(page, counterparty);

    await app.login(USERS.nomvula.email);
    await app.sidebar("My Declarations");
    await app.search(id);

    await page.route("**/api/declarations/*/audit", async (route) => {
      await route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error: "Injected audit outage" }) });
    });
    try {
      const row = page.getByRole("table").getByRole("row").filter({ hasText: id });
      await row.getByRole("button", { name: "View", exact: true }).click();
      await app.assertWholePage({ userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["Change history could not be loaded"] });
      await expect(page.getByText("Change history could not be loaded. Refresh the declaration to try again.")).toBeVisible();
    } finally {
      await page.unroute("**/api/declarations/*/audit");
    }

    await page.getByRole("button", { name: "Back", exact: true }).click();
    await app.assertWholePage({ userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["My Declarations"] });
    await app.search(id);
    const row = page.getByRole("table").getByRole("row").filter({ hasText: id });
    await row.getByRole("button", { name: "View", exact: true }).click();
    await app.assertWholePage({ userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["Change History"] });
    const panel = page.getByRole("heading", { name: "Change History" }).locator("..");
    await expect(panel.getByText("Declaration created")).toBeVisible();
  });
});
