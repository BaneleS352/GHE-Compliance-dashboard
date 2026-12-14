import { test, expect, type Page } from "@playwright/test";
import { USERS, AppPage, apiGet, apiRequest } from "./common-helpers";

test.beforeEach(async ({ context }) => {
  await context.addInitScript(() => {
    try { localStorage.clear(); } catch { /* storage may be unavailable */ }
  });
});

test.describe("List interactions", () => {
  test.skip(({ isMobile }) => isMobile, "Runs in the desktop Playwright project");

  test("KPI cards filter the declaration list and Clear Filters restores it", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.lindiwe.email);
    await app.sidebar("All Declarations");
    const fullPage = { userName: USERS.lindiwe.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["All Declarations"] };
    await app.assertWholePage(fullPage);

    const table = page.getByRole("table");
    const statusSelect = page.locator("select").filter({ hasText: "All Status" });
    const showing = page.getByText(/^Showing \d+ declarations$/).last();

    await expect(statusSelect).toHaveValue("All");
    await expect(page.getByRole("button", { name: "Filter by Total Value", exact: true })).toHaveAttribute("aria-pressed", "true");

    const allDeclarations = await apiGet<Array<{ status: string; employeeId: number }>>(page, "/api/declarations");
    const pendingDeclarations = await apiGet<Array<{ status: string }>>(page, "/api/declarations?status=Pending");
    const visibleAllCount = allDeclarations.filter((d) => d.status !== "Draft").length;

    await page.getByRole("button", { name: "Filter by Pending", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(statusSelect).toHaveValue("Pending");
    await expect(page.getByRole("button", { name: "Filter by Pending", exact: true })).toHaveAttribute("aria-pressed", "true");
    await expect(showing).toHaveText(`Showing ${pendingDeclarations.length} declarations`);

    await page.getByRole("button", { name: "Filter by Declined", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(statusSelect).toHaveValue("Declined");

    await page.getByRole("button", { name: "Clear Filters", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(statusSelect).toHaveValue("All");
    await expect(showing).toHaveText(`Showing ${visibleAllCount} declarations`);
  });

  test("the My/All toggle scopes the declaration list", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.sipho.email);
    await app.sidebar("All Declarations");
    const fullPage = { userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["All Declarations"] };
    await app.assertWholePage(fullPage);

    await app.search("GHE-2025-0011");
    const table = page.getByRole("table");
    const otherRow = table.getByRole("row").filter({ hasText: "GHE-2025-0011" });
    await expect(otherRow).toBeVisible();

    await page.getByRole("button", { name: "My", exact: true }).click();
    await app.assertWholePage({ ...fullPage, landmarks: ["My Declarations"] });
    await expect(page.getByRole("heading", { name: "My Declarations", exact: true })).toBeVisible();
    await expect(otherRow).toHaveCount(0);

    await page.getByRole("button", { name: "All", exact: true }).click();
    await app.assertWholePage(fullPage);
    await expect(page.getByRole("heading", { name: "All Declarations", exact: true })).toBeVisible();
    await expect(otherRow).toBeVisible();
  });

  test("sortable headers reorder the list and pagination moves past ten rows", async ({ page }) => {
    const app = new AppPage(page);
    await app.login(USERS.lindiwe.email);
    await app.sidebar("All Declarations");

    const table = page.getByRole("table");
    const pageLabel = page.getByText(/^Page \d+ of \d+$/).last();
    const showing = page.getByText(/^Showing \d+ declarations$/).last();

    await expect(pageLabel).toHaveText(/^Page 1 of \d+$/);
    const total = Number((await pageLabel.textContent())?.match(/of (\d+)/)?.[1]);
    expect(total).toBeGreaterThanOrEqual(2);

    const showingText = await showing.textContent();
    const showingCount = Number(showingText?.match(/(\d+)/)?.[1]);
    expect(showingCount).toBeGreaterThan(10);

    const valueHeader = page.getByRole("columnheader", { name: /^Value/ }).last();
    await valueHeader.click();
    await app.assertCurrentPage();
    await expect(valueHeader).toContainText("▲");
    const firstRowIdAsc = (await table.locator("tbody tr").first().locator("td").first().textContent())?.trim();

    await valueHeader.click();
    await app.assertCurrentPage();
    await expect(valueHeader).toContainText("▼");
    const firstRowIdDesc = (await table.locator("tbody tr").first().locator("td").first().textContent())?.trim();
    expect(firstRowIdDesc).not.toBe(firstRowIdAsc);

    await page.getByRole("button", { name: "Next", exact: true }).last().click();
    await app.assertCurrentPage();
    await expect(pageLabel).toHaveText(/^Page 2 of \d+$/);

    await page.getByRole("button", { name: "Previous", exact: true }).last().click();
    await app.assertCurrentPage();
    await expect(pageLabel).toHaveText(/^Page 1 of \d+$/);
  });
});
