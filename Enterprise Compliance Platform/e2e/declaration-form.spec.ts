import { test, expect, type Page } from "@playwright/test";
import { USERS, AppPage, NewDeclarationPage, uniqueFixture } from "./common-helpers";

test.beforeEach(async ({ context }) => {
  await context.addInitScript(() => {
    try { localStorage.clear(); } catch { /* storage may be unavailable */ }
  });
});

test.describe("Declaration form interactions", () => {
  test.skip(({ isMobile }) => isMobile, "Runs in the desktop Playwright project");

  test("high-value submissions require substantiation before they can be submitted", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Substantiation Supplies");
    const declarationPosts: string[] = [];
    page.on("request", (request) => {
      if (request.method() === "POST" && new URL(request.url()).pathname === "/api/declarations") {
        declarationPosts.push(request.url());
      }
    });

    await app.login(USERS.nomvula.email);
    await app.sidebar("New Declaration");
    const pageContract = { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] };
    await app.assertWholePage(pageContract);
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.completeLowValueGift(counterparty, `High value gift from ${counterparty}`, "1500");

    const substantiation = page.locator('textarea[placeholder*="Substantiation"]');
    await expect(substantiation).toBeVisible();

    await page.getByRole("button", { name: "Submit Declaration", exact: true }).click();
    await app.assertWholePage(pageContract);
    await expect(substantiation).toHaveClass(/border-red-400/);
    await expect(page.getByRole("heading", { name: "Declaration Submitted!" })).toHaveCount(0);
    expect(declarationPosts).toHaveLength(0);

    const sections = page.getByRole("navigation", { name: "Declaration sections" });
    await expect(sections.getByRole("button", { name: /Gift, Hospitality or Entertainment Details/ })).toHaveAttribute("aria-current", "step");

    await declaration.substantiation(`Approved business rationale for ${counterparty}`);
    await declaration.submit();
    await app.assertWholePage({ ...pageContract, landmarks: ["Declaration Submitted!"] });
    expect(declarationPosts).toHaveLength(1);
    const id = await declaration.getId();
    expect(id).toMatch(/^GHE-/);

    // The read-only submitted view exposes a Back button that returns to a fresh form.
    await page.getByRole("button", { name: "View Declaration", exact: true }).click();
    await app.assertWholePage({ ...pageContract, landmarks: ["Change History"] });
    await expect(page.getByRole("heading", { name: "Change History" })).toBeVisible();
    await expect(page.getByRole("button", { name: "Submit Decision", exact: true })).toHaveCount(0);

    await page.getByRole("button", { name: "Back", exact: true }).click();
    await app.assertWholePage(pageContract);
    await expect(page.getByRole("heading", { name: "New Declaration", exact: true })).toBeVisible();
    await expect(page.getByLabel("Name of the Supplier, Customer, Team Member or Public Official", { exact: true })).toHaveValue("");
  });

  test("Clear Form confirms before wiping entered data", async ({ page }) => {
    const app = new AppPage(page);
    const declaration = new NewDeclarationPage(page);
    const counterparty = uniqueFixture("E2E Clear Form Supplies");
    const description = `Partial form for ${counterparty}`;

    await app.login(USERS.nomvula.email);
    await app.sidebar("New Declaration");
    const pageContract = { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] };
    await app.assertWholePage(pageContract);
    await declaration.autoFilled(USERS.nomvula.name, USERS.sipho.name);
    await declaration.completeLowValueGift(counterparty, description);

    const supplier = page.getByLabel("Name of the Supplier, Customer, Team Member or Public Official", { exact: true });
    await expect(supplier).toHaveValue(counterparty);

    await page.getByRole("button", { name: "Clear Form", exact: true }).click();
    await app.assertWholePage({ ...pageContract, landmarks: ["Clear form?"] });
    const confirmCard = page.getByText("Clear form?", { exact: true }).locator("..");
    await expect(confirmCard.getByText("All entered data including uploaded files will be lost.")).toBeVisible();

    await confirmCard.getByRole("button", { name: "Cancel", exact: true }).click();
    await app.assertWholePage(pageContract);
    await expect(page.getByText("Clear form?", { exact: true })).toHaveCount(0);
    await expect(supplier).toHaveValue(counterparty);

    await page.getByRole("button", { name: "Clear Form", exact: true }).click();
    await app.assertWholePage({ ...pageContract, landmarks: ["Clear form?"] });
    await page.getByText("Clear form?", { exact: true }).locator("..").getByRole("button", { name: "Clear", exact: true }).click();
    await app.assertWholePage(pageContract);

    await expect(supplier).toHaveValue("");
    await expect(page.locator("textarea").first()).toHaveValue("");
    await expect(page.getByLabel("What category does the nature", { exact: false }).first()).toHaveText("Select category…");
    await expect(page.getByLabel("Team Member Name", { exact: true })).toHaveValue(USERS.nomvula.name);
  });
});
