import { test, expect, type Page } from "@playwright/test";
import { USERS, assertWholePage, assertSignedOutPage } from "./common-helpers";

test.describe.configure({ retries: 0 });

const EMAIL_CAPTURE_URL = process.env.E2E_EMAIL_CAPTURE_URL || "http://127.0.0.1:55444";
const SEED_PASSWORD = "LocalDevPassword!2026";
const ENROLLED_PASSWORD = "E2E-Enrolled-Password-2026";
const RESET_PASSWORD = "E2E-Reset-Password-2026";
const EMPLOYEE_CODE = "HB-204478";

interface CapturedEmail {
  receivedAt: string;
  raw: string;
}

async function clearMessages() {
  const response = await fetch(`${EMAIL_CAPTURE_URL}/messages`, { method: "DELETE" });
  expect(response.ok).toBeTruthy();
}

async function latestCode(subject: string): Promise<string> {
  let code = "";
  await expect.poll(async () => {
    const response = await fetch(`${EMAIL_CAPTURE_URL}/messages`);
    expect(response.ok).toBeTruthy();
    const messages = await response.json() as CapturedEmail[];
    const message = [...messages].reverse().find((item) => item.raw.toLowerCase().includes(subject.toLowerCase()));
    code = message?.raw.match(/code is (\d{6})/)?.[1] ?? "";
    return code;
  }, { timeout: 15000 }).not.toBe("");
  return code;
}

async function openEmployeeSignIn(page: Page) {
  await page.goto("/", { waitUntil: "domcontentloaded" });
  await assertSignedOutPage(page);
  await page.getByRole("button", { name: /Or sign in with your employee code/ }).click();
  await assertSignedOutPage(page);
  await page.getByLabel("Employee Code", { exact: true }).fill(EMPLOYEE_CODE);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Employee Code", { exact: true })).toBeVisible();
  await page.getByLabel("Password", { exact: true }).fill(SEED_PASSWORD);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Continue", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Verification code", { exact: true })).toBeVisible();
}

async function signOut(page: Page) {
  await page.getByRole("button", { name: "Sign out", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByRole("heading", { name: "Welcome back!" })).toBeVisible();
  await assertSignedOutPage(page);
  const tokens = await page.evaluate(() => ({
    local: sessionStorage.getItem("ghe.local.auth.token"),
    injected: sessionStorage.getItem("e2e.auth.token"),
  }));
  expect(tokens).toEqual({ local: null, injected: null });
}

test("employee-code OTP enrollment, recovery, and sign-out", async ({ page }) => {
  await clearMessages();
  await openEmployeeSignIn(page);
  const signInCode = await latestCode("employee sign-in verification code");

  const wrongCode = signInCode === "000000" ? "111111" : "000000";
  await page.getByLabel("Verification code", { exact: true }).fill(wrongCode);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Verification code", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Verify and continue", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByRole("alert")).toContainText("Invalid or expired verification code");

  await page.getByLabel("Verification code", { exact: true }).fill(signInCode);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Verification code", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Verify and continue", exact: true }).click();
  await expect(page.getByLabel("New password", { exact: true })).toBeVisible();
  await assertSignedOutPage(page);
  await page.getByLabel("New password", { exact: true }).fill("short");
  await assertSignedOutPage(page);
  await expect(page.getByLabel("New password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Set password and sign in", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByRole("alert")).toContainText("Password must be between 12 and 128 characters");

  await page.getByLabel("New password", { exact: true }).fill(ENROLLED_PASSWORD);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("New password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Set password and sign in", exact: true }).click();
  await expect(page.locator("aside nav:visible").first()).toBeVisible();
  await assertWholePage(page, { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] });
  await signOut(page);

  await page.getByRole("button", { name: /Or sign in with your employee code/ }).click();
  await assertSignedOutPage(page);
  await page.getByRole("button", { name: "Forgot password?", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Recovery employee code", { exact: true })).toBeVisible();
  await page.getByLabel("Recovery employee code", { exact: true }).fill(EMPLOYEE_CODE);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Recovery employee code", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Send code", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Recovery code", { exact: true })).toBeVisible();
  const resetCode = await latestCode("password reset verification code");

  await page.getByLabel("Recovery code", { exact: true }).fill(resetCode);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Recovery code", { exact: true })).toBeVisible();
  await page.getByLabel("Reset password", { exact: true }).fill(RESET_PASSWORD);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Reset password", { exact: true })).toBeVisible();
  await page.getByLabel("Confirm new password", { exact: true }).fill("different-password");
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Confirm new password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Reset password", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByRole("alert")).toContainText("The passwords do not match.");

  await page.getByLabel("Confirm new password", { exact: true }).fill(RESET_PASSWORD);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Confirm new password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Reset password", exact: true }).click();
  let confirmation = page.getByRole("dialog", { name: "Reset your password?", exact: true });
  await expect(confirmation).toContainText("Your previous password will stop working.");
  await assertSignedOutPage(page);
  await confirmation.getByRole("button", { name: "Cancel", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(confirmation).toHaveCount(0);

  await page.getByRole("button", { name: "Reset password", exact: true }).click();
  await assertSignedOutPage(page);
  confirmation = page.getByRole("dialog", { name: "Reset your password?", exact: true });
  await confirmation.getByRole("button", { name: "Reset password", exact: true }).click();
  await expect(page.locator("aside nav:visible").first()).toBeVisible();
  await assertWholePage(page, { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] });
  await signOut(page);

  await page.getByRole("button", { name: /Or sign in with your employee code/ }).click();
  await assertSignedOutPage(page);
  await page.getByLabel("Employee Code", { exact: true }).fill(EMPLOYEE_CODE);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Employee Code", { exact: true })).toBeVisible();
  await page.getByLabel("Password", { exact: true }).fill(RESET_PASSWORD);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Password", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Continue", exact: true }).click();
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Verification code", { exact: true })).toBeVisible();
  const finalCode = await latestCode("employee sign-in verification code");
  await page.getByLabel("Verification code", { exact: true }).fill(finalCode);
  await assertSignedOutPage(page);
  await expect(page.getByLabel("Verification code", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Verify and continue", exact: true }).click();
  await expect(page.locator("aside nav:visible").first()).toBeVisible();
  await assertWholePage(page, { userName: USERS.nomvula.name, navigation: ["New Declaration", "My Declarations"], landmarks: ["New Declaration"] });
  await expect(page.getByLabel("New password", { exact: true })).toHaveCount(0);
  await signOut(page);
});
