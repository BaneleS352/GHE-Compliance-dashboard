import { test, expect } from "@playwright/test";
import { USERS, AppPage, NewDeclarationPage, login, uniqueFixture } from "./common-helpers";

test.describe("Mobile interactions", () => {
  test.skip(({ isMobile }) => !isMobile, "Runs in the mobile Playwright project");

  test("team member can open the declaration form and see usable controls", async ({ page }) => {
    const app = new AppPage(page);
    await login(page, USERS.nomvula.email);
    await page.getByRole("button", { name: "New Declaration", exact: true }).first().click();
    await app.assertWholePage({ userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] });
    // Scope to main content: the hidden desktop sidebar duplicates labels.
    await expect(page.locator("main").getByText(/New Declaration/i).first()).toBeVisible();
    await expect(page.locator("main")).toBeVisible();
    await expect(page.locator("main button").filter({ hasText: "Submit Declaration" })).toBeVisible();
  });

  test("mobile sidebar remains usable for an approver", async ({ page }) => {
    const app = new AppPage(page);
    await login(page, USERS.sipho.email);
    await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Dashboard"] });
    // Mobile renders the compact bottom navigation, not the desktop aside.
    await expect(page.locator("nav").last()).toBeVisible();
    await page.getByRole("button", { name: "Approval Queue", exact: true }).first().click();
    await app.assertWholePage({ userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] });
    await expect(page.locator("main").getByText(/Approval Queue/i).first()).toBeVisible();
  });

  test("team member can search declaration cards and recover from empty results", async ({ page }) => {
    const app = new AppPage(page);
    await login(page, USERS.nomvula.email);
    await page.getByRole("button", { name: "My Declarations", exact: true }).first().click();
    const pageContract = { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["My Declarations"] };
    await app.assertWholePage(pageContract);
    await expect(page.locator("main").getByRole("heading", { name: "My Declarations" })).toBeVisible();

    const search = page.getByPlaceholder("ID, Counterparty, Employee or Approver", { exact: true });
    await search.fill("NO-MOBILE-GHE-999999");
    await app.assertWholePage({ ...pageContract, landmarks: ["My Declarations", "No declarations found"] });
    await expect(page.locator("main").getByText("No declarations found", { exact: true }).first()).toBeVisible();

    await page.getByRole("button", { name: "Clear Filters", exact: true }).click();
    await app.assertWholePage(pageContract);
    await search.fill("Nike SA");
    await app.assertWholePage(pageContract);
    await expect(page.locator("main").getByText("GHE-2025-0011", { exact: true }).first()).toBeVisible();
    await expect(page.locator("main").getByText("Nike SA", { exact: true }).first()).toBeVisible();
  });

  test("team member can save and continue a partial draft on mobile", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Mobile Draft Supplies");
    const description = `Mobile partial draft for ${counterparty}`;

    await login(page, USERS.nomvula.email);
    await declaration.open();
    const formContract = { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] };
    await app.assertWholePage(formContract);
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.select("What category does the nature", "Gift");
    await declaration.fill("Name of the Supplier", counterparty);
    await declaration.fill("Please describe the nature", description);
    await page.getByRole("button", { name: "Save Draft", exact: true }).click();
    await app.assertWholePage(formContract);
    await expect(page.getByText("Draft saved.", { exact: true })).toBeVisible();

    await page.getByRole("button", { name: "My Declarations", exact: true }).first().click();
    await app.assertWholePage({ ...formContract, landmarks: ["My Declarations"] });
    await page.getByPlaceholder("ID, Counterparty, Employee or Approver", { exact: true }).fill(counterparty);
    await app.assertWholePage({ ...formContract, landmarks: ["My Declarations"] });
    const draftCard = page.locator("main").getByText(counterparty, { exact: true }).first();
    await expect(draftCard).toBeVisible();
    await page.locator("main").getByRole("button", { name: "Continue", exact: true }).first().click();
    await app.assertWholePage(formContract);
    await declaration.waitForDraftDescription(description);
    await expect(declaration.page.getByLabel("Name of the Supplier, Customer, Team Member or Public Official", { exact: true })).toHaveValue(counterparty);
  });

  test("mobile declaration can be submitted, returned, resubmitted, and approved", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Mobile Lifecycle Supplies");
    const description = `Mobile return and approval lifecycle for ${counterparty}`;

    await login(page, USERS.nomvula.email);
    await declaration.open();
    const teamContract = { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] };
    await app.assertWholePage(teamContract);
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.completeLowValueGift(counterparty, description);
    await declaration.submit();
    const declarationId = await declaration.getId();
    expect(declarationId).toMatch(/^GHE-/);
    await declaration.closeModal();

    await login(page, USERS.sipho.email);
    await page.getByRole("button", { name: "Approval Queue", exact: true }).first().click();
    const approverContract = { userName: USERS.sipho.name, navigation: ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"], landmarks: ["Approval Queue"] };
    await app.assertWholePage(approverContract);
    await page.getByPlaceholder("ID, Employee or Counterparty", { exact: true }).fill(declarationId);
    await app.assertWholePage(approverContract);
    await page.locator("main").getByRole("button", { name: "Review", exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await expect(page.getByRole("heading", { name: "Approval Workflow", exact: true })).toBeVisible();
    await page.getByText("Return - Team member to provide additional information.", { exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await page.getByRole("button", { name: "Submit Decision", exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await expect(page.getByText("Decision submitted.", { exact: true })).toBeVisible();

    await login(page, USERS.nomvula.email);
    await page.getByRole("button", { name: "My Declarations", exact: true }).first().click();
    await app.assertWholePage({ ...teamContract, landmarks: ["My Declarations"] });
    await page.getByPlaceholder("ID, Counterparty, Employee or Approver", { exact: true }).fill(declarationId);
    await app.assertWholePage({ ...teamContract, landmarks: ["My Declarations"] });
    await page.locator("main").getByRole("button", { name: "Edit & Resubmit", exact: true }).click();
    await app.assertWholePage(teamContract);
    await declaration.waitForDraftDescription(description);
    await declaration.submit();
    await declaration.closeModal();

    await login(page, USERS.sipho.email);
    await page.getByRole("button", { name: "Approval Queue", exact: true }).first().click();
    await app.assertWholePage(approverContract);
    await page.getByPlaceholder("ID, Employee or Counterparty", { exact: true }).fill(declarationId);
    await app.assertWholePage(approverContract);
    await page.locator("main").getByRole("button", { name: "Review", exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await expect(page.getByRole("heading", { name: "Approval Workflow", exact: true })).toBeVisible();
    await page.getByText("Approved - Team Member to accept the actual GHE or offered GHE in their personal capacity.", { exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await page.getByRole("button", { name: "Submit Decision", exact: true }).click();
    await app.assertWholePage({ ...approverContract, landmarks: ["Approval Workflow"] });
    await expect(page.getByText("Decision submitted.", { exact: true })).toBeVisible();

    await login(page, USERS.nomvula.email);
    await page.getByRole("button", { name: "My Declarations", exact: true }).first().click();
    await app.assertWholePage({ ...teamContract, landmarks: ["My Declarations"] });
    await page.getByPlaceholder("ID, Counterparty, Employee or Approver", { exact: true }).fill(declarationId);
    await app.assertWholePage({ ...teamContract, landmarks: ["My Declarations"] });
    const viewButton = page.locator("main").getByRole("button", { name: "View", exact: true });
    await expect(viewButton).toBeVisible();
    const declarationCard = viewButton.locator("xpath=../..");
    await expect(declarationCard).toContainText(declarationId);
    await expect(declarationCard).toContainText("Approved");
  });
});
