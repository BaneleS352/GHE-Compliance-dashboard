import { expect, type Page } from "@playwright/test";

export const USERS = {
  nomvula:  { email: "nomvula@hb.co.za",  role: "teamMember", name: "Nomvula Dlamini" },
  sipho:    { email: "sipho@hb.co.za",    role: "approver",   name: "Sipho Nkosi" },
  lindiwe:  { email: "lindiwe@hb.co.za",  role: "approver",   name: "Lindiwe Zulu" },
  admin:    { email: "admin@hb.co.za",    role: "admin",      name: "Admin User" },
};

// Test identity minting (OpenID Phase 5 seam): the Playwright global setup
// boots a throwaway JWKS provider; specs mint per-user RS256 tokens from it
// and inject them into `sessionStorage`, where the DEV-only hook in
// `src/app/auth/msal.ts` picks them up. No UI login, no passwords, no
// production footprint (the hook is tree-shaken out of production builds).
const JWKS_BASE = process.env.E2E_JWKS_URL || "http://127.0.0.1:55439";

/** Unique fixture text for self-contained tests and retry attempts. */
export function uniqueFixture(prefix: string): string {
  return `${prefix} ${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
}

export async function login(page: Page, email: string) {
  const user = Object.values(USERS).find((u) => u.email === email);
  const mint = await fetch(`${JWKS_BASE}/test-token`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ email, name: user?.name ?? email, oid: `test-oid-e2e-${email}` }),
  });
  if (!mint.ok) throw new Error(`test identity minting failed: ${mint.status}`);
  const token = await mint.text();

  // Init scripts persist across navigations, and Playwright does not promise
  // their execution order. Adding one per persona can therefore let an older
  // token overwrite the requested identity on a later reload. Navigate to
  // the app origin first, set the current persona explicitly, then reload so
  // MSAL's dev-only adapter and /api/auth/me both observe that same token.
  // The app loads remote font assets that can remain pending in an isolated
  // E2E run; auth readiness is asserted below, so wait for the document instead
  // of unrelated external resources to finish loading.
  await page.goto("/", { waitUntil: "domcontentloaded" });
  await page.evaluate((t) => sessionStorage.setItem("e2e.auth.token", t), token);
  await page.reload({ waitUntil: "domcontentloaded" });
  // Desktop renders the sidebar inside <aside>; mobile renders the compact
  // navigation as a top-level <nav>. The hidden breakpoint twin is always
  // present in the DOM, so qualify with :visible — a bare waitForSelector
  // latches onto the first DOM match (the hidden desktop nav on mobile)
  // and times out even though the mobile nav is showing.
  await waitForSidebar(page);
}

/**
 * Failures here dominate the suite, and this repository is private, so a bare
 * timeout hides the only evidence anyone can read. Capture what the app
 * actually shows and what /api/auth/me returns before rethrowing.
 */
async function waitForSidebar(page: Page) {
  try {
    await page.locator("aside nav:visible, nav:visible").first().waitFor({ timeout: 15000 });
  } catch (error) {
    const state = await page.evaluate(async () => {
      const token = sessionStorage.getItem("e2e.auth.token");
      // Probe three things at once: /me tells us whether identity resolved,
      // /api/health tells us whether the backend is even up, and the rate
      // limit headers say whether the per-IP budget was exhausted. Together
      // they separate 429 (budget), 401 (token/JWKS), 403 (provisioning) and
      // 500 (server fault) without needing signed-in CI logs.
      const probe = async (path: string, headers: Record<string, string> = {}) => {
        try {
          const response = await fetch(path, { headers });
          return {
            status: String(response.status),
            retryAfter: response.headers.get("retry-after"),
            rateRemaining:
              response.headers.get("ratelimit-remaining") ??
              response.headers.get("x-ratelimit-remaining"),
            body: (await response.text()).slice(0, 200),
          };
        } catch (err) {
          return { status: `fetch-error ${(err as Error).message}`, retryAfter: null, rateRemaining: null, body: "" };
        }
      };
      const me = await probe("/api/auth/me", token ? { Authorization: `Bearer ${token}` } : {});
      const health = await probe("/api/health");
      let jwks = "not-checked";
      try {
        // The provider is spawned by global-setup; if it died mid-run every
        // later token fails validation and the whole suite fails identically.
        await fetch("http://127.0.0.1:55439/discovery/v2.0/keys", { mode: "no-cors" });
        jwks = "reachable";
      } catch (err) {
        jwks = `unreachable ${(err as Error).message}`;
      }
      return {
        me,
        health,
        jwks,
        href: location.href,
        hasToken: Boolean(token),
        bodyText: (document.body?.innerText || "").replace(/\s+/g, " ").slice(0, 250),
      };
    });
    throw new Error(`sidebar never rendered ${JSON.stringify(state)} :: ${(error as Error).message}`);
  }
}

/** Cheap page snapshot for waits that are not identity related. */
async function pageState(page: Page) {
  return page.evaluate(() => ({
    href: location.href,
    bodyText: (document.body?.innerText || "").replace(/\s+/g, " ").slice(0, 400),
  }));
}

export async function clickSidebar(page: Page, label: string) {
  await page.locator(`aside nav button:has-text("${label}"):visible, nav button:has-text("${label}"):visible`).first().click();
}

export class AppPage {
  constructor(public page: Page) {}

  async login(email: string) {
    await login(this.page, email);
  }

  async sidebar(label: string) {
    await clickSidebar(this.page, label);
  }

  async search(id: string) {
    // List screens always render a search box — wait for it instead of
    // silently skipping, so a missing box fails loudly at the right step.
    const input = this.page.locator('input[placeholder*="ID,"]');
    try {
      await input.first().waitFor({ state: "visible", timeout: 10000 });
    } catch (error) {
      throw new Error(`search box never rendered: ${JSON.stringify(await pageState(this.page))} :: ${(error as Error).message}`);
    }
    await input.first().fill(id);
    await this.page.waitForTimeout(400);
  }

  async clickReviewFor(id: string) {
    await this.search(id);
    const row = this.page.getByRole("row").filter({ hasText: id }).first();
    await row.getByRole("button", { name: "Review", exact: true }).click();
  }

  async clickEditResubmitFor(id: string) {
    await this.search(id);
    await this.page.locator(`table tr:has(td:has-text("${id}")) button:has-text('Edit & Resubmit')`).first().click();
  }

  async pickDecision(label: string) {
    await this.page
      .locator(`label:has-text("${label}")`)
      .first()
      .click();
    await this.page.waitForTimeout(300);
  }

  async submitDecision() {
    await this.page.click('button:has-text("Submit Decision")');
    await this.page.getByText("Decision submitted").waitFor({ timeout: 10000 });
  }

  async verifyStatus(declarationId: string, status: string) {
    await this.sidebar("All Declarations");
    // Filters default to All on page load; just search and assert.
    await this.search(declarationId);
    await expect(this.page.locator(`table td:has-text("${declarationId}")`).first()).toBeVisible({ timeout: 10000 });
    await expect(this.page.locator(`table td span:has-text("${status}")`).first()).toBeVisible({ timeout: 10000 });
  }

  async assertVisible(selector: string, timeout: number | { timeout: number } = 10000) {
    const ms = typeof timeout === "number" ? timeout : timeout.timeout;
    await expect(this.page.locator(selector)).toBeVisible({ timeout: ms });
  }
}

export class NewDeclarationPage {
  constructor(public page: Page) {}

  async open() {
    await this.page.getByRole("button", { name: "New Declaration", exact: true }).first().click();
  }

  /** Fill the common, valid low-value gift path without submitting it. */
  async completeLowValueGift(counterparty: string, description: string, value = "100") {
    await this.receivedGiven("Received");
    await this.select("Who did you receive a Gift", "Supplier");
    await this.fill("Name of the Supplier", counterparty);
    await this.fill("Name of the person giving", "E2E Contact");
    await this.select("Are we currently negotiating", "No");
    await this.select("Is the Supplier or potential Supplier", "No");
    await this.select("Is there an existing or imminent", "No");
    await this.select("What category does the nature", "Gift");
    await this.fill("Please describe the nature", description);
    await this.select("Reason/Occasion for the GHE", "Business Meeting");
    await this.date("2026-01-15");
    await this.number("Rand Value or Equivalent", value);
  }

  async autoFilled(teamMember: string, manager: string) {
    // Use the public label/input contract so this remains stable when the
    // form's layout wrappers change. The manager's user-facing label is
    // intentionally "Approving Manager Name".
    await expect(this.page.getByLabel("Team Member Name", { exact: true })).toHaveValue(teamMember, { timeout: 10000 });
    await expect(this.page.getByLabel("Approving Manager Name", { exact: true })).toHaveValue(manager, { timeout: 10000 });
  }

  async receivedGiven(option: string) {
    await this.page.getByLabel("Did you receive or give a Gift, Hospitality or Entertainment?", { exact: true }).click();
    await this.page.getByRole("option", { name: option, exact: true }).click();
  }

  async select(label: string, option: string) {
    // Labels are long questions in the UI; tests may use a stable prefix.
    await this.page.getByLabel(label, { exact: false }).click();
    await this.page.getByRole("option", { name: option, exact: true }).click();
    await this.page.waitForTimeout(150);
  }

  async fill(label: string, value: string) {
    await this.page.getByLabel(label, { exact: false }).fill(value);
  }

  async textarea(value: string) {
    await this.page.locator("textarea").fill(value);
  }

  async substantiation(value: string) {
    await this.page.locator('textarea[placeholder*="Substantiation"]').fill(value);
  }

  async date(value: string) {
    await this.page.locator('input[type="date"]').fill(value);
  }

  async number(label: string, value: string) {
    await this.page.getByLabel(label, { exact: false }).fill(value);
  }

  async submit() {
    await this.page.click('button:has-text("Submit Declaration")');
    await this.page.getByText("Declaration Submitted").waitFor({ timeout: 15000 });
  }

  /** Draft-edit flows populate the form asynchronously — wait for the saved
      description before submitting so validation sees draft values. */
  async waitForDraftDescription(text: string) {
    await expect(this.page.locator("textarea").first()).toHaveValue(new RegExp(text), { timeout: 10000 });
  }

  async getId(): Promise<string> {
    const text = await this.page.locator("span.font-mono.font-bold").textContent();
    return text?.trim() ?? "";
  }

  async closeModal() {
    const btn = this.page.getByRole("button", { name: "Close" });
    const visible = await btn.waitFor({ state: "visible", timeout: 3000 }).then(() => true).catch(() => false);
    if (visible) {
      await btn.click();
    }
  }
}

// ── Shared API helpers for specs ───────────────────────────────────────────────

export type ApiMethod = "GET" | "POST" | "PUT" | "PATCH" | "DELETE";

export interface ApiInit {
  method?: ApiMethod;
  body?: unknown;
}

export interface ApiResult<T> {
  status: number;
  body: T;
}

/** Calls the API from the browser context with the current E2E bearer token. */
export async function apiRequest<T>(
  page: Page, path: string, init: ApiInit = {}, providedToken?: string,
): Promise<ApiResult<T>> {
  return page.evaluate(async ({ requestPath, requestInit, token }) => {
    const bearer = token ?? sessionStorage.getItem("e2e.auth.token");
    if (!bearer) throw new Error("No E2E bearer token is available");
    const response = await fetch(requestPath, {
      method: requestInit.method ?? "GET",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bearer ${bearer}`,
      },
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

/** `apiRequest` that fails the test unless the response is 200. */
export async function apiGet<T>(page: Page, path: string, token?: string): Promise<T> {
  const result = await apiRequest<T>(page, path, {}, token);
  expect(result.status, `${path} returned ${result.status}: ${JSON.stringify(result.body)}`).toBe(200);
  return result.body;
}

export async function sessionToken(page: Page): Promise<string> {
  const token = await page.evaluate(() => sessionStorage.getItem("e2e.auth.token"));
  if (!token) throw new Error("No E2E bearer token is available");
  return token;
}

export async function tokenHeaders(page: Page): Promise<Record<string, string>> {
  return { Authorization: `Bearer ${await sessionToken(page)}` };
}