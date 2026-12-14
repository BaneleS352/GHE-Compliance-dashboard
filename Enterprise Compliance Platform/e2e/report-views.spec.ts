import { test, expect } from "@playwright/test";
import { AppPage, USERS } from "./common-helpers";

test.beforeEach(async ({ context }) => {
  await context.addInitScript(() => {
    try { localStorage.clear(); } catch { /* storage may be unavailable */ }
  });
});

test.describe("Report views – desktop", () => {
  test("counterparty concentration and SLA views render their data", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.admin.email);
    await app.sidebar("Reports");
    const pageContract = { userName: USERS.admin.name, navigation: ["Dashboard", "Approval Queue", "Users", "Workflows", "Config", "Reports", "Approval Options"], landmarks: ["Operational Management Reports"] };
    await app.assertWholePage(pageContract);
    await expect(page.getByRole("heading", { name: "Operational Management Reports", exact: true })).toBeVisible();

    await page.getByRole("button", { name: "Counterparty Concentration Report", exact: true }).click();
    await app.assertWholePage(pageContract);
    const heading = page.getByRole("heading", { name: "Counterparty Concentration Report", exact: true });
    await expect(heading).toBeVisible();
    const table = heading.locator("xpath=../..").getByRole("table");
    await expect(table.getByRole("row").nth(1)).toBeVisible();

    await expect(page.getByRole("heading", { name: "Approval SLA", exact: true })).toBeVisible();
    await expect(page.getByRole("heading", { name: "Status Breakdown", exact: true })).toBeVisible();
  });

  test("an empty date range shows the empty state in each report table", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.admin.email);
    await app.sidebar("Reports");
    const pageContract = { userName: USERS.admin.name, navigation: ["Dashboard", "Approval Queue", "Users", "Workflows", "Config", "Reports", "Approval Options"], landmarks: ["Operational Management Reports"] };
    await app.assertWholePage(pageContract);

    await page.getByLabel("Start Date", { exact: true }).fill("2099-01-01");
    await app.assertCurrentPage();
    await page.getByLabel("End Date", { exact: true }).fill("2099-01-02");
    await app.assertWholePage({ ...pageContract, landmarks: ["No records for the selected range."] });

    await expect(page.getByText("No records for the selected range.").first()).toBeVisible();
  });

  test("a reversed date range surfaces the report error", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.admin.email);
    await app.sidebar("Reports");
    const pageContract = { userName: USERS.admin.name, navigation: ["Dashboard", "Approval Queue", "Users", "Workflows", "Config", "Reports", "Approval Options"], landmarks: ["Operational Management Reports"] };
    await app.assertWholePage(pageContract);

    await page.getByLabel("Start Date", { exact: true }).fill("2099-01-02");
    await app.assertCurrentPage();
    await page.getByLabel("End Date", { exact: true }).fill("2099-01-01");
    await app.assertWholePage({ ...pageContract, landmarks: ["Failed to generate report"] });

    await expect(page.getByText("Failed to generate report", { exact: true })).toBeVisible();
  });
});
