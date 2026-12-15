import { expect, type Locator, type Page } from "@playwright/test";

export const USERS = {
  nomvula:  { email: "nomvula@hb.co.za",  role: "teamMember", isApprover: false, name: "Nomvula Dlamini" },
  sipho:    { email: "sipho@hb.co.za",    role: "teamMember", isApprover: true, name: "Sipho Nkosi" },
  lindiwe:  { email: "lindiwe@hb.co.za",  role: "approver", isApprover: true, name: "Lindiwe Zulu" },
  admin:    { email: "admin@hb.co.za",    role: "admin", isApprover: false, name: "System Admin" },
  codeAdmin: { email: "sipho.n@npn.co.za", role: "teamMember", isApprover: false, name: "Sipho Ndlovu" },
};

type WholePageComponent = { name: string; locator: Locator };
type WholePageAlternative = { name: string; components: WholePageComponent[] };
type WholePageContract = {
  userName?: string;
  navigation: string[];
  landmarks: string[];
  components?: WholePageComponent[];
  componentAlternatives?: WholePageAlternative[];
};
const wholePageContracts = new WeakMap<Page, WholePageContract>();

function sameStrings(left: string[], right: string[]): boolean {
  return left.length === right.length && left.every((value, index) => value === right[index]);
}

function dashboardStateComponent(page: Page): WholePageComponent {
  return {
    name: "dashboard heading",
    locator: page.getByRole("heading", { name: /Dashboard/, exact: false }),
  };
}

function dashboardKpiComponents(page: Page, isAdmin: boolean): WholePageComponent[] {
  const labels = isAdmin
    ? ["Total Users", "Active Workflows", "Declarations", "Value Threshold"]
    : ["Pending Queue", "Approved", "Returned", "Declined", "Total Value"];
  return labels.map((label) => ({
    name: `${label} KPI`,
    locator: label === "Value Threshold" || label === "Total Value"
      ? page.getByText(label, { exact: true }).first()
      : page.getByRole("button", { name: `Filter by ${label}`, exact: true }),
  }));
}

function dashboardInsightsComponent(page: Page, isAdmin: boolean): WholePageComponent {
  return {
    name: isAdmin ? "admin tools panel" : "department insights panel",
    locator: (isAdmin
      ? page.getByRole("heading", { name: "Admin Tools", exact: true })
      : page.getByRole("heading", { name: "Department Insights", exact: true })),
  };
}

function dashboardPanelComponents(page: Page, isAdmin: boolean): WholePageComponent[] {
  const panels = isAdmin
    ? ["System Overview"]
    : ["Team Member Activity", "GHE Distribution", "Overdue 7+ Days"];
  return panels.map((label) => ({
    name: `${label} dashboard panel`,
    locator: page.getByText(label, { exact: true }).first(),
  }));
}

function dashboardAlternatives(page: Page, isAdmin: boolean): WholePageAlternative[] {
  const loaded = [
    dashboardStateComponent(page),
    ...dashboardKpiComponents(page, isAdmin),
    dashboardInsightsComponent(page, isAdmin),
    ...dashboardPanelComponents(page, isAdmin),
  ];
  return [
    { name: "loaded dashboard", components: loaded },
    { name: "dashboard loading", components: [{ name: "dashboard loading state", locator: page.getByText("Loading dashboard…", { exact: true }) }] },
    ...(!isAdmin ? [{ name: "dashboard error", components: [{ name: "dashboard error state", locator: page.getByText(/Failed to load dashboard:/) }] }] : []),
  ];
}

async function assertOneComponentAlternative(page: Page, alternatives: WholePageAlternative[]) {
  let activeAlternative: WholePageAlternative | undefined;
  await expect.poll(async () => {
    for (const alternative of alternatives) {
      const missing = await Promise.all(alternative.components.map(async (component) =>
        await component.locator.isVisible().catch(() => false) ? undefined : component.name));
      if (missing.every((name) => name === undefined)) {
        activeAlternative = alternative;
        return `${alternative.name}: complete`;
      }
    }
    const missingByState = await Promise.all(alternatives.map(async (alternative) => {
      const missing = await Promise.all(alternative.components.map(async (component) =>
        await component.locator.isVisible().catch(() => false) ? undefined : component.name));
      return `${alternative.name} missing: ${missing.filter(Boolean).join(", ") || "(none)"}`;
    }));
    return missingByState.join("; ");
  }, { message: "page did not match any complete component-state contract" }).toMatch(/: complete$/);
  expect(activeAlternative, "no complete page component state matched").toBeDefined();
}

function declarationFormComponents(page: Page): WholePageComponent[] {
  const mobile = (page.viewportSize()?.width ?? 1280) < 768;
  return [
    ...(!mobile ? [{ name: "declaration section navigation", locator: page.getByRole("navigation", { name: "Declaration sections" }) }] : []),
    { name: "team member details section", locator: page.getByRole("heading", { name: "Team Member Details", exact: true }) },
    { name: "team member identity field", locator: page.getByLabel("Team Member Name", { exact: true }) },
    { name: "team member code field", locator: page.getByLabel("Team Member Code", { exact: true }) },
    { name: "company field", locator: page.getByLabel(/Company/) },
    { name: "department field", locator: page.getByLabel(/Department/) },
    { name: "position field", locator: page.getByLabel("Team Member Role/Position", { exact: true }) },
    { name: "approving manager field", locator: page.getByLabel(/Approving Manager Name/) },
    { name: "declaration details section", locator: page.getByRole("heading", { name: "Declaration Details", exact: true }) },
    { name: "received or given selector", locator: page.getByLabel("Did you receive or give a Gift, Hospitality or Entertainment?", { exact: true }) },
    { name: "counterparty selector", locator: page.locator("#party-type") },
    { name: "counterparty field", locator: page.getByLabel("Name of the Supplier, Customer, Team Member or Public Official", { exact: true }) },
    { name: "contact person field", locator: page.getByLabel("Name of the person giving or receiving the GHE at the Supplier or Customer, or name of the Public Official", { exact: true }) },
    { name: "contract negotiation selector", locator: page.getByLabel("Are we currently negotiating a contract with the Supplier or Customer?", { exact: true }) },
    { name: "bidding process selector", locator: page.getByLabel("Is the Supplier or Potential Supplier involved in a bidding process with us?", { exact: true }) },
    { name: "business relationship selector", locator: page.getByLabel("Is there an existing or imminent business relationship with the Supplier or Customer?", { exact: true }) },
    { name: "GHE details section", locator: page.getByRole("heading", { name: "Gift, Hospitality or Entertainment Details", exact: true }) },
    { name: "GHE category selector", locator: page.getByLabel("What category does the nature of the GHE fall into?", { exact: true }) },
    { name: "GHE description field", locator: page.getByLabel("Please describe the nature of the GHE in detail", { exact: true }) },
    { name: "occasion selector", locator: page.getByLabel("Reason/Occasion for the GHE", { exact: true }) },
    { name: "GHE date field", locator: page.getByLabel("Date of GHE", { exact: true }) },
    { name: "GHE value field", locator: page.getByLabel("Rand Value or Equivalent Rand Value (including VAT)", { exact: true }) },
    { name: "supporting documents section", locator: page.getByRole("heading", { name: "Supporting Documents", exact: true }) },
    { name: "supporting documents upload control", locator: page.getByRole("button", { name: "Choose supporting documents", exact: true }) },
    { name: "declaration undertaking section", locator: page.getByRole("heading", { name: "Declaration & Undertaking", exact: true }) },
    { name: "clear form action", locator: page.getByRole("button", { name: "Clear Form", exact: true }) },
    { name: "save draft action", locator: page.getByRole("button", { name: "Save Draft", exact: true }) },
    { name: "submit declaration action", locator: page.getByRole("button", { name: "Submit Declaration", exact: true }) },
  ];
}

export async function assertWholePage(page: Page, expected: WholePageContract) {
  if (expected.components === undefined && expected.componentAlternatives === undefined) {
    const contractBuilder = new AppPage(page);
    const alternatives = contractBuilder.alternativesForContract(expected.landmarks, expected.navigation);
    const components = contractBuilder.componentsForContract(expected.landmarks, expected.navigation);
    expected = {
      ...expected,
      components: alternatives.length ? [] : components,
      componentAlternatives: alternatives,
    };
  }
  if (!expected.components?.length && !expected.componentAlternatives?.length) {
    throw new Error(`Whole-page contract has no screen-component checks for landmarks: ${expected.landmarks.join(", ") || "(none)"}`);
  }
  // The declaration form also has a visible section-navigation <nav> on
  // desktop. Select the navigation region that contains this role's first
  // expected app destination so the page check cannot accidentally inspect
  // the form's internal navigation instead of the app shell.
  const visibleNav = page.locator("nav:visible")
    .filter({ has: page.getByRole("button", { name: expected.navigation[0], exact: true }) })
    .first();
  await expect(page.getByRole("banner")).toBeVisible();
  await expect(page.getByRole("main")).toBeVisible();
  await expect(page.getByRole("main"), "page content must not render missing or nonnumeric values").not.toContainText(/\bundefined\b|\bNaN\b|\[object Object\]/i);
  await expect(page.getByRole("button", { name: "Sign out", exact: true })).toBeVisible();
  if (expected.userName) {
    const banner = page.getByRole("banner");
    const fullName = banner.getByText(expected.userName, { exact: true });
    if (await fullName.isVisible().catch(() => false)) {
      await expect(fullName).toBeVisible();
    } else {
      const initials = expected.userName.split(" ").map((part) => part[0]).join("").slice(0, 2).toUpperCase();
      await expect(banner.getByText(initials, { exact: true }), "signed-in identity initials missing from header").toBeVisible();
    }
  }
  await expect(visibleNav).toBeVisible();
  const actualNavigation = (await visibleNav.getByRole("button").allTextContents())
    .map((label) => label.replace(/\s+/g, " ").trim())
    .filter(Boolean);
  expect(actualNavigation, "visible navigation items should match the role contract").toEqual(expected.navigation);
  for (const item of expected.navigation) {
    await expect(visibleNav.getByRole("button", { name: item, exact: true }), `navigation item missing: ${item}`).toBeVisible();
  }
  for (const landmark of expected.landmarks) {
    await expect.poll(async () => page.getByText(landmark, { exact: false }).evaluateAll((nodes) => nodes.some((node) => {
      const element = node as HTMLElement;
      const style = window.getComputedStyle(element);
      return !element.closest("header, nav, aside")
        && style.visibility !== "hidden"
        && style.display !== "none"
        && element.getClientRects().length > 0;
    })), { message: `page landmark missing: ${landmark}` }).toBe(true);
  }
  for (const component of expected.components ?? []) {
    await expect(component.locator, `page component missing: ${component.name}`).toBeVisible();
  }
  if (expected.componentAlternatives?.length) {
    await assertOneComponentAlternative(page, expected.componentAlternatives);
  }
  wholePageContracts.set(page, expected);
}

export async function assertCurrentWholePage(page: Page, landmarks?: string[]) {
  const expected = wholePageContracts.get(page);
  if (!expected) throw new Error("Whole-page contract has not been established for this browser page");
  const contract = landmarks ? { ...expected, landmarks } : expected;
  await assertWholePage(page, contract);
}

export async function assertSignedOutPage(page: Page) {
  await expect(page.locator("body")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Welcome back!", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Sign in with Microsoft", exact: true })).toBeVisible();
  await expect(page.locator("aside nav:visible, nav:visible")).toHaveCount(0);
  await expect(page.getByRole("banner")).toHaveCount(0);
}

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
  // The app shell and auth readiness are asserted below. Waiting for DOMContentLoaded
  // here can hang on the SPA's external resources during a long serial E2E run.
  await page.reload({ waitUntil: "commit" });
  const isApprover = user?.role === "approver" || user?.isApprover === true;
  const navigation = user?.role === "admin"
    ? ["Dashboard", "Users", "Workflows", "Config", "Reports", "Approval Options"]
    : isApprover
      ? ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"]
      : ["New Declaration", "My Declarations"];
  // Desktop renders the sidebar inside <aside>; mobile renders the compact
  // navigation as a top-level <nav>. The hidden breakpoint twin is always
  // present in the DOM, so qualify with :visible — a bare waitForSelector
  // latches onto the first DOM match (the hidden desktop nav on mobile)
  // and times out even though the mobile nav is showing.
  await waitForSidebar(page, navigation[0]);
  const isTeamMember = user?.role === "teamMember" && !isApprover;
  const landingComponents = !isTeamMember
    ? [
      dashboardStateComponent(page),
      ...dashboardKpiComponents(page, user?.role === "admin"),
      dashboardInsightsComponent(page, user?.role === "admin"),
      ...dashboardPanelComponents(page, user?.role === "admin"),
    ]
    : declarationFormComponents(page);
  await assertWholePage(page, {
    userName: user?.name ?? email,
    navigation,
    landmarks: isTeamMember ? ["New Declaration"] : [],
    components: isTeamMember ? landingComponents : [],
    componentAlternatives: isTeamMember ? undefined : dashboardAlternatives(page, user?.role === "admin"),
  });
}

/**
 * Failures here dominate the suite, and this repository is private, so a bare
 * timeout hides the only evidence anyone can read. Capture what the app
 * actually shows and what /api/auth/me returns before rethrowing.
 */
async function waitForSidebar(page: Page, firstDestination: string) {
  try {
    const navigation = page.getByRole("navigation")
      .filter({ has: page.getByRole("button", { name: firstDestination, exact: true }) })
      .first();
    await navigation.waitFor({ state: "visible", timeout: 20000 });
  } catch (error) {
    const state = await page.evaluate(async (jwksUrl) => {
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
        await fetch(`${jwksUrl}/discovery/v2.0/keys`, { mode: "no-cors" });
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
    }, process.env.E2E_JWKS_URL || "http://127.0.0.1:55439");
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

async function clickSidebar(page: Page, label: string) {
  await page.locator(`aside nav button:has-text("${label}"):visible, nav button:has-text("${label}"):visible`).first().click();
}

export class AppPage {
  private userName?: string;
  private navigation: string[] = [];
  private landmarks: string[] = [];

  constructor(public page: Page) {}

  async assertCurrentPage() {
    await this.assertWholePage({
      userName: this.userName,
      navigation: this.navigation,
      landmarks: this.landmarks,
      components: this.componentAlternatives.length ? [] : this.components,
      componentAlternatives: this.componentAlternatives,
    });
  }

  /** Assert the signed-in shell and the page-specific landmarks after an interaction. */
  async assertWholePage(expected: WholePageContract) {
    const previousLandmarks = this.landmarks;
    this.userName = expected.userName;
    this.navigation = expected.navigation;
    this.landmarks = expected.landmarks;
    const inferredAlternatives = this.alternativesForContract(expected.landmarks);
    this.componentAlternatives = expected.componentAlternatives
      ?? (inferredAlternatives.length
        ? inferredAlternatives
        : sameStrings(previousLandmarks, expected.landmarks) ? this.componentAlternatives : []);
    this.components = expected.components
      ?? (this.componentAlternatives.length ? [] : this.componentsForContract(expected.landmarks) ?? this.components);
    await assertWholePage(this.page, { ...expected, components: this.components, componentAlternatives: this.componentAlternatives });
  }

  async login(email: string) {
    await login(this.page, email);
    const user = Object.values(USERS).find((candidate) => candidate.email === email);
    if (!user) throw new Error(`No E2E navigation contract for ${email}`);
    this.userName = user.name;
    const isApprover = user.role === "approver" || user.isApprover;
    this.navigation = user.role === "admin"
      ? ["Dashboard", "Users", "Workflows", "Config", "Reports", "Approval Options"]
      : isApprover
        ? ["Dashboard", "New Declaration", "Approval Queue", "All Declarations", "Reports"]
        : ["New Declaration", "My Declarations"];
    const isTeamMember = user.role === "teamMember" && !isApprover;
    this.landmarks = [isTeamMember ? "New Declaration" : "Dashboard"];
    this.components = isTeamMember ? this.componentsFor("New Declaration") : this.componentsFor("Dashboard");
    this.componentAlternatives = isTeamMember ? [] : dashboardAlternatives(this.page, user.role === "admin");
    if (!isTeamMember) this.landmarks = [];
    await this.assertCurrentPage();
  }

  async sidebar(label: string) {
    await clickSidebar(this.page, label);
    const screenLandmark: Record<string, string> = {
      Dashboard: "Dashboard",
      "New Declaration": "New Declaration",
      "My Declarations": "My Declarations",
      "All Declarations": "All Declarations",
      "Approval Queue": "Approval Queue",
      Reports: "Reports",
      Users: "User Management",
      Workflows: "Approval Workflows",
      Config: "Configuration",
      "Approval Options": "Approval Options",
    };
    this.landmarks = label === "Approval Queue" || label === "Dashboard" ? [] : [screenLandmark[label] ?? label];
    this.components = this.componentsFor(label);
    this.componentAlternatives = label === "Dashboard"
      ? dashboardAlternatives(this.page, this.navigation.includes("Users"))
      : label === "Approval Queue"
        ? this.screenStateAlternatives(label, "Loading queue…", /Failed to load queue:/)
        : label === "My Declarations" || label === "All Declarations"
          ? this.screenStateAlternatives(label, "Loading declarations…", /Failed to load data:/)
          : [];
    await this.assertCurrentPage();
  }

  private components: WholePageComponent[] = [];
  private componentAlternatives: WholePageAlternative[] = [];

  private componentsFor(label: string): WholePageComponent[] {
    const page = this.page;
    const pages: Record<string, WholePageComponent[]> = {
      Dashboard: [],
      "New Declaration": declarationFormComponents(page),
      "My Declarations": [
        { name: "declaration list page heading", locator: page.getByRole("heading", { name: /^(My|All) Declarations$/, exact: false }) },
        { name: "clear declaration filters action", locator: page.getByRole("button", { name: "Clear Filters", exact: true }) },
        { name: "declaration Excel export action", locator: page.getByRole("button", { name: "Export Excel", exact: true }) },
        { name: "declaration total value KPI", locator: page.getByRole("button", { name: "Filter by Total Value", exact: true }) },
        { name: "pending declaration KPI", locator: page.getByRole("button", { name: "Filter by Pending", exact: true }) },
        { name: "approved declaration KPI", locator: page.getByRole("button", { name: "Filter by Approved", exact: true }) },
        { name: "returned declaration KPI", locator: page.getByRole("button", { name: "Filter by Returned", exact: true }) },
        { name: "declined declaration KPI", locator: page.getByRole("button", { name: "Filter by Declined", exact: true }) },
        { name: "declaration search", locator: page.locator('main input[placeholder*="ID,"]') },
        { name: "declaration type filter", locator: page.locator("main select").nth(0) },
        { name: "declaration status filter", locator: page.locator("main select").nth(1) },
        { name: "declaration start date filter", locator: page.locator('main input[type="date"]').nth(0) },
        { name: "declaration end date filter", locator: page.locator('main input[type="date"]').nth(1) },
        { name: "declaration table or cards", locator: page.locator('main table:visible, main [class~="md:hidden"]:visible') },
      ],
      "All Declarations": [
        { name: "declaration list page heading", locator: page.getByRole("heading", { name: /^(My|All) Declarations$/, exact: false }) },
        { name: "clear declaration filters action", locator: page.getByRole("button", { name: "Clear Filters", exact: true }) },
        { name: "declaration Excel export action", locator: page.getByRole("button", { name: "Export Excel", exact: true }) },
        { name: "declaration total value KPI", locator: page.getByRole("button", { name: "Filter by Total Value", exact: true }) },
        { name: "pending declaration KPI", locator: page.getByRole("button", { name: "Filter by Pending", exact: true }) },
        { name: "approved declaration KPI", locator: page.getByRole("button", { name: "Filter by Approved", exact: true }) },
        { name: "returned declaration KPI", locator: page.getByRole("button", { name: "Filter by Returned", exact: true }) },
        { name: "declined declaration KPI", locator: page.getByRole("button", { name: "Filter by Declined", exact: true }) },
        { name: "declaration search", locator: page.locator('main input[placeholder*="ID,"]') },
        { name: "declaration type filter", locator: page.locator("main select").nth(0) },
        { name: "declaration status filter", locator: page.locator("main select").nth(1) },
        { name: "employee filter", locator: page.locator("main select").nth(2) },
        { name: "declaration start date filter", locator: page.locator('main input[type="date"]').nth(0) },
        { name: "declaration end date filter", locator: page.locator('main input[type="date"]').nth(1) },
        { name: "declaration table or cards", locator: page.locator('main table:visible, main [class~="md:hidden"]:visible') },
      ],
      "Approval Queue": [
        { name: "approval queue heading", locator: page.getByRole("heading", { name: "Approval Queue", exact: true }) },
        { name: "clear queue filters action", locator: page.getByRole("button", { name: "Clear Filters", exact: true }) },
        { name: "queue Excel export action", locator: page.getByRole("button", { name: "Export Excel", exact: true }) },
        { name: "queue search filter", locator: page.locator('main input[placeholder="ID, Employee or Counterparty"]') },
        { name: "queue department filter", locator: page.locator("main select").nth(0) },
        { name: "queue employee filter", locator: page.locator("main select").nth(1) },
        { name: "queue status filter", locator: page.locator("main select").nth(2) },
        { name: "queue priority filter", locator: page.locator("main select").nth(3) },
        { name: "overdue queue toggle", locator: page.getByRole("button", { name: /^(Overdue only|Overdue: On)$/ }) },
        { name: "queue table or cards", locator: page.locator('main table:visible, main [class~="md:hidden"]:visible') },
      ],
      Reports: [
        { name: "operational reports heading", locator: page.getByRole("heading", { name: "Operational Management Reports", exact: true }) },
        { name: "high-value report selector", locator: page.getByRole("button", { name: "High-Value Gifts Report", exact: true }) },
        { name: "counterparty report selector", locator: page.getByRole("button", { name: "Counterparty Concentration Report", exact: true }) },
        { name: "report start date filter", locator: page.getByLabel("Start Date", { exact: true }) },
        { name: "report end date filter", locator: page.getByLabel("End Date", { exact: true }) },
        { name: "report department filter", locator: page.getByLabel("Department", { exact: true }) },
        { name: "report status filter", locator: page.getByLabel("Status", { exact: true }) },
        { name: "generate report action", locator: page.getByRole("button", { name: /^(Generate Report|Generating\.\.\.)$/ }) },
        { name: "status breakdown report", locator: page.getByRole("heading", { name: "Status Breakdown", exact: true }) },
        { name: "approval SLA report", locator: page.getByRole("heading", { name: "Approval SLA", exact: true }) },
        { name: "Excel report export action", locator: page.getByRole("button", { name: "Export Excel", exact: true }) },
        { name: "PDF report export action", locator: page.getByRole("button", { name: "Export PDF", exact: true }) },
      ],
      Users: [
        { name: "user management heading", locator: page.getByRole("heading", { name: "User Management", exact: true }) },
        { name: "add user action", locator: page.getByRole("button", { name: "Add User", exact: true }) },
        { name: "user search filter", locator: page.getByPlaceholder("Search by name, email, or ID...", { exact: true }) },
        { name: "user role filter", locator: page.locator("main select").first() },
        { name: "user table or mobile user cards", locator: page.locator('main table:visible, main [class~="md:hidden"]:visible') },
      ],
      Workflows: [
        { name: "approval workflows heading", locator: page.getByRole("heading", { name: "Approval Workflows", exact: true }) },
        { name: "new workflow action", locator: page.getByRole("button", { name: "New Workflow", exact: true }) },
        { name: "workflow rule list or error state", locator: page.locator('main [role="region"], main [role="alert"]').first() },
      ],
      Config: [
        { name: "configuration save action", locator: page.getByRole("button", { name: "Save Changes", exact: true }) },
        { name: "compliance thresholds section", locator: page.getByRole("heading", { name: "Compliance Thresholds", exact: true }) },
        { name: "high value threshold setting", locator: page.getByLabel("High Value Declaration Threshold (ZAR)", { exact: true }) },
        { name: "medium priority threshold setting", locator: page.getByLabel("Medium Priority Threshold (ZAR)", { exact: true }) },
        { name: "maximum declaration value setting", locator: page.getByLabel("Maximum Value (ZAR)", { exact: true }) },
        { name: "SLA escalation setting", locator: page.getByLabel("SLA Escalation Time (Days)", { exact: true }) },
        { name: "counterparty declaration limit setting", locator: page.getByLabel("Max Declarations per Counterparty (Annual)", { exact: true }) },
        { name: "organization name field", locator: page.getByLabel("Organization name", { exact: true }) },
        { name: "organization short code field", locator: page.getByLabel("Organization short code", { exact: true }) },
        { name: "add organization action", locator: page.getByRole("button", { name: "Add", exact: true }) },
        { name: "email notification templates section", locator: page.getByRole("heading", { name: "Email Notification Templates", exact: true }) },
        { name: "organizations section", locator: page.getByRole("heading", { name: "Organizations", exact: true }) },
      ],
      "Approval Options": [
        { name: "approval options configuration heading", locator: page.getByRole("heading", { name: "Approval Options Configuration", exact: true }) },
        { name: "approval decisions section", locator: page.getByRole("heading", { name: "Approval Decisions", exact: true }) },
        { name: "add approval option action", locator: page.getByRole("button", { name: "Add", exact: true }) },
        { name: "approval options table or mobile cards", locator: page.locator('main table:visible, main [class~="md:hidden"]:visible') },
      ],
    };
    const components = pages[label] ?? [];
    return components;
  }

  componentsForContract(landmarks: string[], navigation = this.navigation): WholePageComponent[] | undefined {
    const includes = (text: string) => landmarks.some((landmark) => landmark.toLowerCase().includes(text.toLowerCase()));
    if (includes("New Declaration")) return this.componentsFor("New Declaration");
    if (includes("My Declarations")) return this.componentsFor("My Declarations");
    if (includes("All Declarations")) return this.componentsFor("All Declarations");
    if (includes("Approval Queue")) return this.componentsFor("Approval Queue");
    if (includes("Dashboard")) return this.componentsFor("Dashboard");
    if (includes("Operational Management Reports") || includes("Reports")) return this.componentsFor("Reports");
    if (includes("User Management")) return this.componentsFor("Users");
    if (includes("Approval Workflows")) return this.componentsFor("Workflows");
    if (includes("System Configuration") || includes("Configuration")) return this.componentsFor("Config");
    if (includes("Approval Options")) return this.componentsFor("Approval Options");
    if (includes("Change history could not be loaded")) return [
      { name: "declaration detail back action", locator: this.page.getByRole("button", { name: "Back", exact: true }) },
      { name: "declaration details component", locator: this.page.getByRole("heading", { name: "Declaration Details", exact: true }) },
      { name: "change history error message", locator: this.page.getByText(/Change history could not be loaded/) },
    ];
    if (includes("Change History")) return [
      { name: "declaration detail back action", locator: this.page.getByRole("button", { name: "Back", exact: true }) },
      ...(includes("Approval Workflow") ? [{ name: "approval workflow timeline", locator: this.page.getByRole("heading", { name: "Approval Workflow", exact: true }) }] : []),
      { name: "declaration details component", locator: this.page.getByRole("heading", { name: "Declaration Details", exact: true }) },
      { name: "change history component", locator: this.page.getByRole("heading", { name: "Change History" }) },
    ];
    if (includes("Supporting Documents")) return [
      { name: "declaration detail back action", locator: this.page.getByRole("button", { name: "Back", exact: true }) },
      { name: "approval workflow timeline", locator: this.page.getByRole("heading", { name: "Approval Workflow", exact: true }) },
      { name: "declaration details component", locator: this.page.getByRole("heading", { name: "Declaration Details", exact: true }) },
      { name: "change history component", locator: this.page.getByRole("heading", { name: "Change History" }) },
      { name: "supporting documents component", locator: this.page.getByRole("heading", { name: "Supporting Documents", exact: true }) },
    ];
    if (includes("Approval Workflow")) return [
      { name: "approval detail back action", locator: this.page.getByRole("button", { name: "Back", exact: true }) },
      { name: "approval workflow timeline", locator: this.page.getByRole("heading", { name: "Approval Workflow", exact: true }) },
      { name: "declaration details component", locator: this.page.getByRole("heading", { name: "Declaration Details", exact: true }) },
      { name: "change history component", locator: this.page.getByRole("heading", { name: "Change History" }) },
    ];
    return undefined;
  }

  alternativesForContract(landmarks: string[], navigation = this.navigation): WholePageAlternative[] {
    if (landmarks.some((landmark) => landmark.toLowerCase().includes("dashboard"))) {
      return dashboardAlternatives(this.page, navigation.includes("Users"));
    }
    if (landmarks.some((landmark) => /approval queue|loading queue|failed to load queue/i.test(landmark))) {
      return this.screenStateAlternatives("Approval Queue", "Loading queue…", /Failed to load queue:/);
    }
    if (landmarks.some((landmark) => landmark.toLowerCase().includes("Declarations"))) {
      const screen = landmarks.find((landmark) => landmark.toLowerCase().includes("All Declarations"))
        ? "All Declarations"
        : "My Declarations";
      return this.screenStateAlternatives(screen, "Loading declarations…", /Failed to load data:/);
    }
    return [];
  }

  private screenStateAlternatives(label: string, loadingLabel: string, errorText: RegExp): WholePageAlternative[] {
    return [
      { name: `${label} loaded`, components: this.componentsFor(label) },
      { name: `${label} loading`, components: [{ name: `${label} loading state`, locator: this.page.getByText(loadingLabel, { exact: true }) }] },
      { name: `${label} error`, components: [{ name: `${label} error state`, locator: this.page.getByText(errorText) }] },
    ];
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
    await this.assertCurrentPage();
  }

  async clickReviewFor(id: string) {
    await this.search(id);
    const row = this.page.getByRole("row").filter({ hasText: id }).first();
    await row.getByRole("button", { name: "Review", exact: true }).click();
    this.landmarks = ["Approval Workflow"];
    this.components = this.componentsForContract(this.landmarks) ?? [];
    this.componentAlternatives = [];
    await this.assertCurrentPage();
  }

  async clickEditResubmitFor(id: string) {
    await this.search(id);
    await this.page.locator(`table tr:has(td:has-text("${id}")) button:has-text('Edit & Resubmit')`).first().click();
    this.landmarks = ["New Declaration"];
    this.components = this.componentsForContract(this.landmarks) ?? [];
    this.componentAlternatives = [];
    await this.assertCurrentPage();
  }

  async pickDecision(label: string) {
    await this.page
      .locator(`label:has-text("${label}")`)
      .first()
      .click();
    await this.page.waitForTimeout(300);
    await this.assertCurrentPage();
  }

  async submitDecision() {
    await this.page.click('button:has-text("Submit Decision")');
    await this.page.getByText("Decision submitted").waitFor({ timeout: 10000 });
    await this.assertCurrentPage();
  }

  async verifyStatus(declarationId: string, status: string) {
    await this.sidebar("All Declarations");
    // Filters default to All on page load; just search and assert.
    await this.search(declarationId);
    await expect(this.page.locator(`table td:has-text("${declarationId}")`).first()).toBeVisible({ timeout: 10000 });
    await expect(this.page.locator(`table td span:has-text("${status}")`).first()).toBeVisible({ timeout: 10000 });
    await this.assertCurrentPage();
  }

  async assertVisible(selector: string, timeout: number | { timeout: number } = 10000) {
    const ms = typeof timeout === "number" ? timeout : timeout.timeout;
    await expect(this.page.locator(selector)).toBeVisible({ timeout: ms });
    await this.assertCurrentPage();
  }
}

export class NewDeclarationPage {
  constructor(public page: Page) {}

  private async assertPage(landmarks?: string[]) {
    const contract = wholePageContracts.get(this.page);
    if (!contract) throw new Error("Whole-page contract has not been established for this browser page");
    await assertWholePage(this.page, {
      ...contract,
      landmarks: landmarks ?? contract.landmarks,
      components: declarationFormComponents(this.page),
    });
  }

  async open() {
    await this.page.getByRole("button", { name: "New Declaration", exact: true }).first().click();
    await this.assertPage(["New Declaration"]);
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
    await this.assertPage(["New Declaration"]);
  }

  async receivedGiven(option: string) {
    await this.page.getByLabel("Did you receive or give a Gift, Hospitality or Entertainment?", { exact: true }).click();
    await this.page.getByRole("option", { name: option, exact: true }).click();
    await this.assertPage(["New Declaration"]);
  }

  async select(label: string, option: string) {
    // Labels are long questions in the UI; tests may use a stable prefix.
    await this.page.getByLabel(label, { exact: false }).click();
    await this.page.getByRole("option", { name: option, exact: true }).click();
    await this.page.waitForTimeout(150);
    await this.assertPage(["New Declaration"]);
  }

  async fill(label: string, value: string) {
    await this.page.getByLabel(label, { exact: false }).fill(value);
    await this.assertPage(["New Declaration"]);
  }

  async textarea(value: string) {
    await this.page.locator("textarea").fill(value);
    await this.assertPage(["New Declaration"]);
  }

  async substantiation(value: string) {
    await this.page.locator('textarea[placeholder*="Substantiation"]').fill(value);
    await this.assertPage(["New Declaration"]);
  }

  async date(value: string) {
    await this.page.locator('input[type="date"]').fill(value);
    await this.assertPage(["New Declaration"]);
  }

  async number(label: string, value: string) {
    await this.page.getByLabel(label, { exact: false }).fill(value);
    await this.assertPage(["New Declaration"]);
  }

  async submit() {
    await this.page.click('button:has-text("Submit Declaration")');
    await this.page.getByText("Declaration Submitted").waitFor({ timeout: 15000 });
    await this.assertPage(["Declaration Submitted"]);
  }

  /** Draft-edit flows populate the form asynchronously — wait for the saved
      description before submitting so validation sees draft values. */
  async waitForDraftDescription(text: string) {
    await expect(this.page.locator("textarea").first()).toHaveValue(new RegExp(text), { timeout: 10000 });
    await this.assertPage(["New Declaration"]);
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
      await this.assertPage(["New Declaration"]);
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
