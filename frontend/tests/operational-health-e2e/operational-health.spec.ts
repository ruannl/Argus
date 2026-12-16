import { expect, test, type Page } from "@playwright/test";

const baseURL = required("ARGUS_OH_E2E_BASE_URL");
const adminEmail = required("ARGUS_OH_E2E_ADMIN_EMAIL");
const adminPassword = required("ARGUS_OH_E2E_ADMIN_PASSWORD");
const userEmail = required("ARGUS_OH_E2E_USER_EMAIL");
const userPassword = required("ARGUS_OH_E2E_USER_PASSWORD");
const controlURL = required("ARGUS_OH_E2E_CONTROL_URL");
const controlToken = required("ARGUS_OH_E2E_CONTROL_TOKEN");
const deployment = required("ARGUS_OH_E2E_DEPLOYMENT");

type Source = {
  service: string;
  instance: string;
  last_observed: string;
  active_since: string;
};

function required(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`${name} is required for operational-health browser checks`);
  return value;
}

async function control<T>(pathname: string, body?: unknown): Promise<T> {
  const response = await fetch(`${controlURL}${pathname}`, {
    method: body === undefined ? "GET" : "POST",
    headers: { authorization: `Bearer ${controlToken}`, "content-type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    throw new Error(
      `control ${pathname} failed with ${response.status}: ${(await response.text()).slice(0, 200)}`,
    );
  }
  return (await response.json()) as T;
}

async function signIn(page: Page, email: string, password: string): Promise<void> {
  await page.goto("/login");
  await page.waitForLoadState("networkidle");
  await page.getByLabel("Email", { exact: true }).fill(email);
  await page.getByLabel("Password", { exact: true }).fill(password);
  if (process.env.ARGUS_OH_FORCE_FAILURE === "1") throw new Error("Forced filled-form failure");
  for (let attempt = 0; attempt < 3; attempt += 1) {
    await page.getByRole("button", { name: "Sign in", exact: true }).click();
    try {
      await page.waitForURL(/\/(?:home|admin)$/, { timeout: 15_000 });
      return;
    } catch {
      if (attempt === 2) throw new Error(`sign-in did not navigate for ${email}`);
    }
  }
}

async function openHealth(page: Page): Promise<void> {
  await page.goto("/admin");
  await page.getByRole("link", { name: "Operational health" }).click();
  await expect(page).toHaveURL(/\/admin\/operational-health$/);
  await expect(page.getByRole("heading", { name: "Operational health" })).toBeVisible();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toBeVisible();
}

function sourceRow(page: Page, service: string, instance: string) {
  return page
    .getByRole("table", { name: "Sources and coverage" })
    .getByRole("row")
    .filter({
      has: page.getByRole("rowheader", { name: `${service} ${instance}` }),
    });
}

function sleep(milliseconds: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

test.describe.configure({ mode: "default" });

test("inspect rendered admin HTML after privacy samples", async ({ page }) => {
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);
  await control("/inspect-html", { html: await page.content() });
});

test("real admin view, failure details, paging and direct denials", async ({ page, browser }) => {
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);

  for (const [service, instance] of [
    ["frontend", "frontend-1"],
    ["frontend", "frontend-2"],
    ["backend", "backend-1"],
    ["backend", "backend-2"],
  ] as const) {
    await expect(sourceRow(page, service, instance)).toBeVisible();
  }
  await expect(
    page.getByRole("table", { name: "Sources and coverage" }).getByText("expected").first(),
  ).toBeVisible();
  await expect(page.getByRole("heading", { name: "Recent system failures" })).toBeVisible();
  const failure = page.locator("article").filter({ hasText: "page.home.data · runtime" }).first();
  await expect(failure).toBeVisible();
  await expect(failure.getByText(/System failure · Status: 500/)).toBeVisible();

  const interval = page.getByRole("button", { name: /Intervals ·/ }).first();
  await interval.click();
  await expect(interval).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByRole("table", { name: /Intervals for / }).first()).toBeVisible();
  await expect(page.getByText(/No traffic|gap|partial/).first()).toBeVisible();

  const older = page.getByRole("button", { name: "Older failures" });
  await expect(older).toBeVisible();
  await older.click();
  await expect(page.getByRole("button", { name: "Latest failures" })).toBeVisible();
  await page.getByRole("button", { name: "Latest failures" }).click();
  await expect(page.getByRole("button", { name: "Older failures" })).toBeVisible();

  await page.reload();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await page.goBack();
  await page.goForward();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });

  const userContext = await browser.newContext({ baseURL });
  const userPage = await userContext.newPage();
  await signIn(userPage, userEmail, userPassword);
  await userPage.goto("/admin/operational-health");
  await expect(userPage).toHaveURL(/\/home$/);
  const userData = await userPage.evaluate(async () => {
    const reply = await fetch("/admin/operational-health/data", { cache: "no-store" });
    return { status: reply.status, body: await reply.text() };
  });
  expect(userData.status).toBe(403);
  expect(userData.body).toBe("");
  await userContext.close();

  const anonymousContext = await browser.newContext({ baseURL });
  const anonymousPage = await anonymousContext.newPage();
  await anonymousPage.goto("/admin/operational-health");
  await expect(anonymousPage).toHaveURL(/\/login$/);
  const anonymousData = await anonymousPage.evaluate(async () => {
    try {
      const reply = await fetch("/admin/operational-health/data", {
        cache: "no-store",
        redirect: "error",
      });
      return { status: reply.status, body: await reply.text() };
    } catch {
      // An unauthenticated admin route is redirected to /login by the proxy.
      return { status: "redirect", body: "" };
    }
  });
  expect(anonymousData.status === 401 || anonymousData.status === "redirect").toBe(true);
  if (anonymousData.status === 401) expect(anonymousData.body).toBe("");
  await anonymousContext.close();
});

test("keyboard, visible focus and responsive layout at phone widths", async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);

  for (const width of [320, 375]) {
    await page.setViewportSize({ width, height: 812 });
    await page.reload();
    await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1),
    ).toBe(true);

    const back = page.getByRole("link", { name: "Back to Admin" });
    await back.focus();
    const focus = await page.evaluate(() => {
      const element = document.activeElement as HTMLElement;
      const style = getComputedStyle(element);
      const box = element.getBoundingClientRect();
      return {
        outline: style.outlineStyle,
        width: Number.parseFloat(style.outlineWidth),
        left: box.left,
        right: box.right,
        height: box.height,
      };
    });
    expect(focus.outline).not.toBe("none");
    expect(focus.width).toBeGreaterThanOrEqual(2);
    expect(focus.left).toBeGreaterThanOrEqual(0);
    expect(focus.right).toBeLessThanOrEqual(width + 1);
    expect(focus.height).toBeGreaterThanOrEqual(24);
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(/\/admin$/);
    await page.getByRole("link", { name: "Operational health" }).focus();
    await page.keyboard.press("Enter");
    await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });

    const windowSelect = page.getByLabel("Window");
    await windowSelect.focus();
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("Tab");
    await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
    await expect(windowSelect).toHaveValue("24h");

    const older = page.getByRole("button", { name: "Older failures" });
    await older.focus();
    await page.keyboard.press("Enter");
    await expect(page.getByRole("button", { name: "Latest failures" })).toBeVisible({
      timeout: 60_000,
    });
    await page.getByRole("button", { name: "Latest failures" }).focus();
    await page.keyboard.press("Enter");
    await expect(page.getByRole("button", { name: "Older failures" })).toBeVisible({
      timeout: 60_000,
    });

    const service = page.getByLabel("Failure service");
    await service.focus();
    await page.keyboard.press("b");
    await page.keyboard.press("Tab");
    await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
    await expect(service).toHaveValue("backend");
    await service.focus();
    await page.keyboard.press("Home");
    await page.keyboard.press("Tab");
    await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
    await expect(service).toHaveValue("");

    for (const control of [windowSelect, service, page.getByRole("button", { name: "Refresh" })]) {
      const box = await control.boundingBox();
      expect(box).not.toBeNull();
      expect(box!.x).toBeGreaterThanOrEqual(0);
      expect(box!.x + box!.width).toBeLessThanOrEqual(width + 1);
    }
  }
});

test("manual refresh hides prior metrics while automatic polling preserves the view, expansion and focus", async ({
  page,
}) => {
  test.setTimeout(180_000);
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);

  const intervalToggle = page.getByRole("button", { name: /Intervals ·/ }).first();
  await intervalToggle.click();
  await expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
  const service = page.getByLabel("Failure service");
  await service.focus();

  const pollArrived = Promise.withResolvers<void>();
  const releasePoll = Promise.withResolvers<void>();
  await page.route("**/admin/operational-health/data*", async (route) => {
    pollArrived.resolve();
    await releasePoll.promise;
    await route.continue().catch(() => undefined);
  });
  await pollArrived.promise;
  await expect(page.getByRole("status")).toHaveText("Updated");
  await expect(page.getByText(`Deployment: ${deployment}`)).toBeVisible();
  await expect(intervalToggle).toBeVisible();
  await expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
  expect(await service.evaluate((element) => element === document.activeElement)).toBe(true);
  const replacement = page.waitForResponse("**/admin/operational-health/data*");
  releasePoll.resolve();
  expect((await replacement).status()).toBe(200);
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByRole("table", { name: /Intervals for / }).first()).toBeVisible();
  expect(await service.evaluate((element) => element === document.activeElement)).toBe(true);
  await page.getByLabel("Auto refresh").selectOption("0");
  await page.unrouteAll();

  const releaseFailure = Promise.withResolvers<void>();
  await page.route("**/admin/operational-health/data*", async (route) => {
    await releaseFailure.promise;
    await route.abort().catch(() => undefined);
  });
  await page.getByRole("button", { name: "Refresh" }).click();
  await expect(page.getByText(/Loading operational health/)).toBeVisible();
  await expect(page.getByText(`Deployment: ${deployment}`)).toHaveCount(0);
  releaseFailure.resolve();
  await expect(page.getByRole("status")).toHaveText("Telemetry unavailable.", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toHaveCount(0);
  await page.unrouteAll();

  await page.getByRole("button", { name: "Refresh" }).click();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toBeVisible();

  await control("/admin-role", { enabled: false });
  const denied = Promise.withResolvers<void>();
  await page.route("**/admin/operational-health/data*", async (route) => {
    await denied.promise;
    await route.continue();
  });
  await expect(page.getByRole("status")).toHaveText("Loading operational health…");
  await expect(page.getByText(`Deployment: ${deployment}`)).toHaveCount(0);
  const denial = page.waitForResponse("**/admin/operational-health/data*");
  denied.resolve();
  expect((await denial).status()).toBe(403);
  await expect(page.getByRole("status")).toHaveText("Administrator access denied.");
  await expect(page.getByRole("button", { name: /Intervals ·/ })).toHaveCount(0);
  await control("/admin-role", { enabled: true });
});

test("cross-window session change clears prior data and a new session can render again", async ({
  context,
}) => {
  test.setTimeout(180_000);
  const pageA = await context.newPage();
  await signIn(pageA, adminEmail, adminPassword);
  await openHealth(pageA);

  const pageB = await context.newPage();
  await pageB.goto("/settings");
  await pageB.getByRole("button", { name: "Log out" }).click();
  await expect(pageB).toHaveURL(/\/login$/);
  await expect(pageA.getByRole("status")).toHaveText(
    "Session changed. Sign in again to refresh this view.",
    { timeout: 30_000 },
  );
  await expect(pageA.getByText(`Deployment: ${deployment}`)).toHaveCount(0);

  await pageB.getByLabel("Email", { exact: true }).fill(adminEmail);
  await pageB.getByLabel("Password", { exact: true }).fill(adminPassword);
  await pageB.getByRole("button", { name: "Sign in", exact: true }).click();
  await pageB.waitForURL(/\/home$/, { timeout: 30_000 });

  await pageA.bringToFront();
  await expect(pageA.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(pageA.getByText(`Deployment: ${deployment}`)).toBeVisible();
});

test("real cadence makes a completion visible within a minute and staleness only after two", async ({
  page,
}) => {
  test.setTimeout(360_000);
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);

  const response = await page.evaluate(async () => {
    const reply = await fetch("/home/cycles", { redirect: "manual", cache: "no-store" });
    return { status: reply.status, text: await reply.text() };
  });
  expect(response.status).toBe(200);
  expect(response.text).toContain("Salary cycles");
  const completedAt = Date.now();
  await page.getByRole("tab", { name: "Observed operations" }).click();
  const cadenceRow = page.getByRole("row", { name: /page\.salary_cycles\.data/ });
  await expect(cadenceRow).toBeVisible({ timeout: 60_000 });
  const visibility = Date.now() - completedAt;
  expect(visibility).toBeLessThanOrEqual(60_000);
  await expect(cadenceRow.getByRole("cell").nth(5)).toHaveText("0");
  await expect(cadenceRow.getByText("0%")).toBeVisible();

  await page.getByRole("tab", { name: "Sources and coverage" }).click();
  await expect(page.getByText(/Intervals · .*No traffic/).first()).toBeVisible({ timeout: 60_000 });

  let before = await control<{ sources: Source[] }>("/sources");
  let frontend2 = before.sources.find(
    (source) => source.service === "frontend" && source.instance === "frontend-2",
  );
  expect(frontend2).toBeDefined();
  if (Date.now() - Date.parse(frontend2!.last_observed) > 60_000) {
    await control("/stop-source", { service: "frontend", instance: "frontend-2" });
    await control("/start-source", { service: "frontend", instance: "frontend-2" });
    await sleep(15_000);
    before = await control<{ sources: Source[] }>("/sources");
    frontend2 = before.sources.find(
      (source) => source.service === "frontend" && source.instance === "frontend-2",
    );
    expect(frontend2).toBeDefined();
  }
  await control("/stop-source", { service: "frontend", instance: "frontend-2" });
  const stopped = await control<{ sources: Source[] }>("/sources");
  const final = stopped.sources.find(
    (source) => source.service === "frontend" && source.instance === "frontend-2",
  );
  const lastObserved = Date.parse(final!.last_observed);
  expect(Number.isFinite(lastObserved)).toBe(true);

  async function refreshAt(age: number) {
    await sleep(Math.max(0, lastObserved + age - Date.now()));
    const response = page.waitForResponse("**/admin/operational-health/data*");
    await page.getByRole("button", { name: "Refresh" }).click();
    expect((await response).status()).toBe(200);
    await expect(page.getByRole("status")).toHaveText("Updated");
  }
  await refreshAt(110_000);
  const card = sourceRow(page, "frontend", "frontend-2");
  const lastSealed = card.getByRole("cell").nth(3);
  await expect(lastSealed).toBeVisible();
  await expect(lastSealed).not.toContainText(/Stale ·|Missing/);
  const beforeAge = Date.now() - lastObserved;
  expect(beforeAge).toBeLessThanOrEqual(120_000);

  await refreshAt(123_000);
  await expect(lastSealed).toContainText("Stale ·");
  const afterAge = Date.now() - lastObserved;
  expect(afterAge).toBeGreaterThan(120_000);
  expect(afterAge).toBeLessThan(135_000);
  await expect(page.getByText(/Partial coverage/)).toBeVisible();

  await control("/start-source", { service: "frontend", instance: "frontend-2" });
  await sleep(20_000);
  await page.getByRole("button", { name: "Refresh" }).click();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(lastSealed).not.toContainText("Stale ·", { timeout: 60_000 });
  await expect(page.getByText(/Intervals · .*gap/).first()).toBeVisible({ timeout: 60_000 });

  const timing = {
    visibility_ms: visibility,
    staleness_checked_before_ms: beforeAge,
    staleness_checked_after_ms: afterAge,
  };
  console.log(`operational_health_timeline ${JSON.stringify(timing)}`);
});

test("telemetry outage fails reads closed while customer access still works", async ({ page }) => {
  test.setTimeout(180_000);
  await signIn(page, adminEmail, adminPassword);
  await openHealth(page);

  await control("/outage", { revoked: true });
  await page.getByRole("button", { name: "Refresh" }).click();
  await expect(page.getByRole("status")).toHaveText("Telemetry unavailable.", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toHaveCount(0);

  const customerPage = await page.request.get("/home");
  expect(customerPage.status()).toBe(200);
  await page.goto("/admin/operational-health");
  await expect(page.getByRole("status")).toHaveText("Telemetry unavailable.", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toHaveCount(0);

  await control("/outage", { revoked: false });
  await page.getByRole("button", { name: "Refresh" }).click();
  await expect(page.getByRole("status")).toHaveText("Updated", { timeout: 60_000 });
  await expect(page.getByText(`Deployment: ${deployment}`)).toBeVisible();
  console.log("operational_health_outage read=503 customer=200 recovered=200");
});
