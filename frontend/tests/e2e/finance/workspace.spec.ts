import { writeFile } from "node:fs/promises";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { AUDIENCE_OUTCOME_DETAIL } from "@/lib/landing-content";
import { ids } from "./fixture-backend";

async function scenario(page: Page, name: string) {
  await page.request.post("http://127.0.0.1:3211/__scenario", { data: { scenario: name } });
}

async function login(page: Page, theme: string) {
  await scenario(page, "ready");
  await page.addInitScript((value) => localStorage.setItem("argus-theme", value), theme);
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("synthetic@example.test");
  await page.getByLabel("Password", { exact: true }).fill("Synthetic-only-password1!");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);
}

async function scrollTop(page: Page): Promise<number> {
  return page.locator(".finance-scroll").evaluate((node) => node.scrollTop);
}

async function setScrollTop(page: Page, value: number): Promise<number> {
  return page.locator(".finance-scroll").evaluate(async (node, next) => {
    node.scrollTop = next;
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    return node.scrollTop;
  }, value);
}

async function fits(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
  const clipped = await page
    .locator(".finance-record-table")
    .evaluateAll(
      (tables) =>
        tables.filter(
          (table) =>
            table.getBoundingClientRect().width > 0 && table.scrollWidth > table.clientWidth + 1,
        ).length,
    );
  if ((page.viewportSize()?.width ?? 0) <= 700) expect(clipped).toBe(0);
}

async function showBulkEdit(page: Page) {
  const show = page.getByRole("button", { name: "Show bulk edit" });
  if (await show.isVisible()) {
    await show.click();
    await page.locator(".finance-scroll").evaluate((node) => {
      node.scrollTop = 0;
    });
  }
}

test("CSV and PDF comparisons retain the first month and block outstanding decisions", async ({
  page,
}) => {
  await login(page, "light");
  async function open(name: string) {
    await scenario(page, `comparison-${name}`);
    await page.goto(`/imports/review/${ids.review}`);
  }
  async function expand(row: number) {
    await page
      .getByRole("button", { name: new RegExp(`Show classification and details for row ${row}`) })
      .click();
  }
  async function expectNoBrowserStorage(text: string) {
    expect(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage]))).not.toContain(
      text,
    );
  }

  for (const name of ["csv", "pdf"]) {
    await open(name);
    await expand(1);
    const commit = page.getByRole("button", { name: "Commit import" });
    await expect(commit).toBeEnabled();
    await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
    const panel = page.getByRole("region", { name: "Compare row 1" });
    await expect(panel).toContainText("ARROW CAFE 31/03");
    await expect(panel).toContainText("not a verified purchase date");
    await expect(panel).toContainText(
      name === "pdf" ? "Matching keeps 2026-04-01" : "Matching keeps 2026-03-31",
    );
    await expect(panel).toContainText(
      name === "pdf" ? "reporting month 2026-04" : "reporting month 2026-03",
    );
    await expect(panel).toContainText(name === "pdf" ? "2026-03-31" : "2026-04-01");
    await panel.getByRole("button", { name: /Match saved row 1/ }).press("Enter");
    await expect(page.getByText(/1 confirmed match/)).toBeVisible();
    await expectNoBrowserStorage("ARROW CAFE");
  }

  for (const control of ["30/02", "30/03", "31/03 30/03"]) {
    await open(`control-${control}`);
    await expand(1);
    await expect(page.getByRole("button", { name: "Compare saved purchases" })).toHaveCount(0);
    await expect(page.getByText(/not a verified purchase date/)).toHaveCount(0);
  }

  await open("ambiguous");
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await expect(page.getByText(/2 decisions outstanding/)).toBeVisible();
  await expand(1);
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  let panel = page.getByRole("region", { name: "Compare row 1" });
  await expect(panel).toContainText("2 possible previous import matches");
  await panel.getByRole("button", { name: /Match saved row 1/ }).press("Enter");
  await expect(page.getByText(/1 confirmed match/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await page.getByRole("button", { name: "Show outstanding decisions across all pages" }).click();
  await expect(page.getByText("CUP CAFE WEST")).toBeVisible();
  await expand(1);
  await expect(page.getByText(/claimed by or released from another row/)).toBeVisible();
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  panel = page.getByRole("region", { name: "Compare row 2" });
  await expect(panel.getByRole("button", { name: "Already claimed" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await expectNoBrowserStorage("CUP CAFE");

  await open("offpage");
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await expect(page.getByText(/1 purchase still needs a comparison decision/)).toBeVisible();
  await expect(page.getByText("CUP CAFE WEST")).toHaveCount(0);
  await page.getByRole("button", { name: "Show outstanding decisions across all pages" }).click();
  await expect(page.getByText("CUP CAFE WEST")).toBeVisible();
  await expand(1);
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  panel = page.getByRole("region", { name: "Compare row 2" });
  await panel.getByRole("button", { name: /Match saved row 1/ }).press("Enter");
  await expect(page.getByText(/1 confirmed match/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Commit import" })).toBeEnabled();

  await open("shared");
  await expect(page.getByRole("button", { name: "Commit import" })).toBeEnabled();
  await expand(1);
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  panel = page.getByRole("region", { name: "Compare row 1" });
  await panel.getByRole("button", { name: /Match saved row 1/ }).press("Enter");
  await expect(page.getByText(/1 confirmed match/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await page.getByRole("button", { name: "Show outstanding decisions across all pages" }).click();
  await expect(page.getByText("TIDE SNACK POS AB")).toBeVisible();
  await expand(1);
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  panel = page.getByRole("region", { name: "Compare row 2" });
  await expect(panel.getByRole("button", { name: "Already claimed" })).toBeDisabled();

  await open("labels");
  await expect(page.getByRole("button", { name: "Commit import" })).toBeEnabled();
  await expect(page.getByText(/1 exact repeat · 1 confirmed match/)).toBeVisible();
  for (const label of [
    "1 possible previous import match",
    "Confirmed match",
    "Kept separate",
    "Skipped",
    "Suppressed duplicate",
  ]) {
    await expect(page.getByText(label, { exact: true }).first()).toBeVisible();
  }

  await open("changed");
  await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
  await expand(1);
  await expect(
    page.getByText(/The available saved purchases or their details changed/),
  ).toBeVisible();
  await expect(page.getByRole("link", { name: "Earlier supporting statement" })).toHaveAttribute(
    "href",
    `/imports/${ids.statement}`,
  );
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  panel = page.getByRole("region", { name: "Compare row 1" });
  await expect(panel).toContainText("Previously matched to this saved purchase.");
  await expect(panel).toContainText("Same text and amount, one day apart.");
  await expectNoBrowserStorage("ARROW CAFE");
});

test("partly overlapping statements offer three advisory matches without changing default inclusion", async ({
  page,
}) => {
  await login(page, "light");
  for (const first of ["csv", "pdf"]) {
    await scenario(page, `comparison-p-${first}`);
    await page.goto(`/imports/review/${ids.review}`);
    await expect(page.getByText(/3 candidate rows · 3 single choices/)).toBeVisible();
    await expect(page.getByText(/0 decisions outstanding/)).toContainText(
      "1 exact repeat · 0 confirmed matches",
    );
    await expect(page.getByText("4 included · 0 skipped · 1 already represented")).toBeVisible();
    await expect(page.getByText(first === "csv" ? "P2" : "P1", { exact: true })).toBeVisible();
    const commit = page.getByRole("button", { name: "Commit import" });
    await expect(commit).toBeEnabled();
    const row = first === "csv" ? 2 : 3;
    await page
      .getByRole("button", { name: `Show classification and details for row ${row}` })
      .click();
    await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
    await expect(
      page
        .getByRole("region", { name: `Compare row ${row}` })
        .getByRole("button", { name: /Match saved row 1/ }),
    ).toBeEnabled();
    await expect(commit).toBeEnabled();
  }
});

test("correction needs the later PDF and can swap a wrong match for the true copy", async ({
  page,
}) => {
  await login(page, "light");
  const oldSupport = `/imports/${ids.statement}`;
  await scenario(page, "comparison-correct");
  await page.goto(oldSupport);
  await expect(
    page.getByRole("heading", { name: "Import-time counts (historical)" }),
  ).toBeVisible();
  const matchEvidence = page.locator("p").filter({ hasText: "evidence 2" });
  await expect(matchEvidence).toContainText("Confirmed match");
  await expect(matchEvidence).toContainText("counted on 2026-05-05 in the original statement");
  await expect(page.locator("p").filter({ hasText: "evidence 1" })).toContainText("Skipped");
  await page.getByRole("link", { name: "Correct decisions" }).click();
  await expect(page.getByText(/Upload the later Standard Bank PDF/)).toBeVisible();
  await expect(page.getByText(/2 active decisions on that supporting statement/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Inspect statement" })).toBeDisabled();
  await page.getByRole("link", { name: /leave activity unchanged/ }).click();
  await expect(page).toHaveURL(new RegExp(`${oldSupport}$`));
  await expect(
    page.getByRole("heading", { name: "Current active evidence: 2 decisions" }),
  ).toBeVisible();
  await expect(matchEvidence).toContainText("Confirmed match");

  await page.getByRole("link", { name: "Correct decisions" }).click();
  await expect(page.getByRole("heading", { name: "Correct previous decisions" })).toBeVisible();
  const accountSelect = page.getByLabel("Financial account");
  const formatSelect = page.getByLabel("Statement format");
  await expect(accountSelect).toBeDisabled();
  await expect(formatSelect).toBeDisabled();
  await expect(page.getByLabel("Statement format")).toHaveValue("standard_bank_pdf");
  await page.locator('input[type="file"]').setInputFiles({
    name: "later.pdf",
    mimeType: "application/pdf",
    buffer: Buffer.from("%PDF-1.4 synthetic later file"),
  });
  await page.getByRole("button", { name: "Inspect statement" }).click();
  await expect(page.getByText("Inspection complete.")).toBeVisible();
  const mismatch = page.getByRole("checkbox", {
    name: /Import this statement into this account anyway/,
  });
  if (await mismatch.isVisible()) await mismatch.check();
  await expect(page.getByLabel("Statement start date")).toHaveValue("2026-05-01");
  await expect(page.getByLabel("Statement end date")).toHaveValue("2026-05-31");
  await expect(page.getByLabel("Statement start date")).toHaveAttribute("readonly", "");
  await expect(page.getByLabel("Statement end date")).toHaveAttribute("readonly", "");
  await expect(page.getByRole("button", { name: "Prepare review" })).toBeEnabled();
  await page.getByRole("button", { name: "Prepare review" }).click();
  await expect(page).toHaveURL(new RegExp(`/imports/review/${ids.review}$`));
  await expect(page.getByText(/Correction review/)).toBeVisible();
  const commit = page.getByRole("button", { name: "Commit import" });
  await expect(commit).toBeDisabled();
  await expect(page.getByText(/2 decisions outstanding/)).toBeVisible();
  await page.getByRole("button", { name: "Show classification and details for row 1" }).click();
  let panel = page.getByRole("region", { name: "Compare row 1" });
  await expect(panel).toContainText("An earlier upload skipped this row.");
  await expect(page.getByRole("link", { name: "Earlier supporting statement" })).toHaveAttribute(
    "href",
    `/imports/${ids.statement}`,
  );
  await page.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  await expect(panel).toContainText("TIDE SNACK POS AB");
  await expect(panel).toContainText("Matching keeps 2026-05-05");
  await panel.getByRole("button", { name: /Match saved row 1/ }).press("Enter");
  await expect(page.getByText(/1 decision outstanding/)).toContainText("1 confirmed match");
  await expect(commit).toBeDisabled();
  await page.getByRole("button", { name: "Show classification and details for row 2" }).click();
  panel = page.getByRole("region", { name: "Compare row 2" });
  await expect(panel).toContainText("An earlier upload confirmed this row as a match");
  await panel.getByRole("button", { name: "Compare saved purchases" }).press("Enter");
  await expect(panel).toContainText("TIDE SNACK POS CD");
  await expect(panel.getByRole("button", { name: "Already claimed" })).toBeDisabled();
  await panel.getByRole("button", { name: "Keep separate" }).press("Enter");
  await expect(page.getByText("1 included · 0 skipped · 1 already represented")).toBeVisible();
  await expect(commit).toBeEnabled();
  await commit.click();
  await page.getByRole("button", { name: "Confirm repeat and import" }).click();
  await expect(page).toHaveURL(new RegExp(`/imports/${ids.correctedStatement}$`));
  await expect(page.getByText("TIDE SNACK POS CD", { exact: true })).toBeVisible();
  await expect(
    page.getByText(/1 confirmed match · 2 comparison pairs recorded at import/),
  ).toBeVisible();
  await page.goto(oldSupport);
  await expect(
    page.getByRole("heading", { name: "Current active evidence: 0 decisions" }),
  ).toBeVisible();
  expect(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage]))).not.toContain(
    "TIDE SNACK",
  );
});

test("finance workspace loads the bundled Inter variable font", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await login(page, "dark");

  const workspace = page.locator(".finance-workspace").first();
  await expect(workspace).toHaveCSS("font-family", /financeSans/);

  const loaded = await page.evaluate(async () => {
    await document.fonts.ready;
    return document.fonts.check("14px financeSans");
  });
  expect(loaded).toBe(true);
});

test("wide desktop workspace expands the frame without overflow", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await page.goto("/transactions");
  await expect(page.getByRole("table", { name: "Matching transactions" })).toBeVisible();

  for (const [width, minimumContentWidth] of [
    [1440, 1200],
    [1920, 1600],
    [2560, 1900],
  ] as const) {
    await page.setViewportSize({ width, height: 1000 });
    await expect(page.getByRole("table", { name: "Matching transactions" })).toBeVisible();
    const frame = await page.evaluate(() => {
      const content = document.querySelector(".finance-content")?.getBoundingClientRect();
      const shellInner = document.querySelector(".finance-shell-inner")?.getBoundingClientRect();
      return {
        contentWidth: content?.width ?? 0,
        shellInnerWidth: shellInner?.width ?? 0,
        documentWidth: document.documentElement.scrollWidth,
        viewportWidth: window.innerWidth,
      };
    });
    expect(frame.contentWidth).toBeGreaterThanOrEqual(minimumContentWidth);
    expect(Math.abs(frame.contentWidth - frame.shellInnerWidth)).toBeLessThanOrEqual(1);
    expect(frame.documentWidth).toBeLessThanOrEqual(frame.viewportWidth);
    await fits(page);
  }

  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto("/home?mode=calendar&preset=month_to_date");
  const views = page.getByRole("navigation", { name: "Overview views" });
  const overviewTab = views.getByRole("link", { name: "Overview", exact: true });
  await expect(overviewTab).toHaveAttribute("aria-current", "page");
  const tabContrast = await overviewTab.evaluate((element) => {
    const parse = (value: string) => (value.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
    const luminance = (values: number[]) =>
      values
        .map((value) => {
          const channel = value / 255;
          return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
        })
        .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0);
    const tabBackground = luminance(parse(getComputedStyle(element).backgroundColor));
    const pageBackground = luminance(
      parse(getComputedStyle(document.querySelector(".finance-workspace")!).backgroundColor),
    );
    const lighter = Math.max(tabBackground, pageBackground);
    const darker = Math.min(tabBackground, pageBackground);
    return (lighter + 0.05) / (darker + 0.05);
  });
  expect(tabContrast).toBeGreaterThanOrEqual(3);
});

test("Overview tabs separate report sections and salary cycles leave the tab row", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await page.goto("/home?mode=calendar&preset=month_to_date");

  const views = page.getByRole("navigation", { name: "Overview views" });
  await expect(views.getByRole("link", { name: "Overview", exact: true })).toHaveAttribute(
    "aria-current",
    "page",
  );
  await expect(views.getByRole("link", { name: "Charts", exact: true })).toHaveCount(0);
  await expect(views.getByRole("link", { name: "Salary cycles", exact: true })).toHaveCount(0);
  const periodPanel = page.getByRole("region", { name: "Selected period" });
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  const overviewAccountFilter = page.getByRole("group", { name: "Account" });
  await expect(
    overviewAccountFilter.getByRole("checkbox", {
      name: "Synthetic everyday account — Example institution",
    }),
  ).toBeVisible();
  await expect(page.getByRole("region", { name: "Category spending trend" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Period totals" })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Manage salary cycles" })).toHaveAttribute(
    "href",
    /\/home\/cycles/,
  );

  await views.getByRole("link", { name: "Summary", exact: true }).click();
  await expect(page).toHaveURL(/view=summary/);
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  await expect(page.getByRole("region", { name: "Period totals" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Budgets" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Category spending trend" })).toHaveCount(0);

  await views.getByRole("link", { name: "Categories", exact: true }).click();
  await expect(page).toHaveURL(/view=categories/);
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  await expect(page.getByRole("region", { name: "Category breakdown" })).toBeVisible();

  await views.getByRole("link", { name: "Tags", exact: true }).click();
  await expect(page).toHaveURL(/view=tags/);
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  await expect(views.getByRole("link", { name: "Tags", exact: true })).toHaveAttribute(
    "aria-current",
    "page",
  );
  await expect(page.getByRole("region", { name: "Category breakdown" })).toHaveCount(0);

  await views.getByRole("link", { name: "Trends", exact: true }).click();
  await expect(page).toHaveURL(/view=trends/);
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  await expect(page.getByRole("region", { name: "Trend", exact: true })).toBeVisible();
  await expect(page.getByRole("region", { name: "Trend line chart" })).toBeVisible();

  await views.getByRole("link", { name: "Diagnostics", exact: true }).click();
  await expect(page).toHaveURL(/view=diagnostics/);
  await expect(periodPanel).toContainText("01 Nov 2026 to 21 Nov 2026");
  await expect(
    page.getByRole("region", { name: "Hidden, transfer and excluded diagnostics" }),
  ).toBeVisible();

  await page.getByRole("link", { name: "Manage salary cycles" }).click();
  await expect(page).toHaveURL(/\/home\/cycles\?.*view=diagnostics/);
  await expect(page.getByRole("heading", { level: 1, name: "Salary cycles" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Back to Overview" })).toHaveAttribute(
    "href",
    /view=diagnostics/,
  );
});

test("Home tab summaries describe each view and stay dismissed after reload", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await page.goto("/home?mode=calendar&preset=month_to_date");

  const views = page.getByRole("navigation", { name: "Overview views" });
  const overviewSummary = page.getByRole("region", { name: "Overview tab summary" });
  await expect(overviewSummary).toBeVisible();
  await expect(overviewSummary).toContainText(/spending across categories/i);
  await expect(overviewSummary).toContainText(/Switch the range/);
  await overviewSummary.getByRole("button", { name: "Dismiss Overview summary" }).click();
  await expect(page.getByRole("region", { name: "Overview tab summary" })).toHaveCount(0);

  await views.getByRole("link", { name: "Summary", exact: true }).click();
  await expect(page).toHaveURL(/view=summary/);
  const summaryTabSummary = page.getByRole("region", { name: "Summary tab summary" });
  await expect(summaryTabSummary).toBeVisible();
  await expect(summaryTabSummary).toContainText(/statement coverage/i);
  await expect(summaryTabSummary).toContainText(/prior-period comparison/i);

  await page.goto("/home?mode=calendar&preset=month_to_date");
  await expect(page.getByRole("region", { name: "Overview tab summary" })).toHaveCount(0);
  await views.getByRole("link", { name: "Summary", exact: true }).click();
  await expect(page.getByRole("region", { name: "Summary tab summary" })).toBeVisible();
});

test("Overview account checkboxes filter multiple accounts and feed transaction drill-downs", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await page.goto("/home?mode=calendar&preset=month_to_date");

  const accountFilter = page.getByRole("group", { name: "Account" });
  const everyday = accountFilter.getByRole("checkbox", {
    name: "Synthetic everyday account — Example institution",
  });
  const savings = accountFilter.getByRole("checkbox", { name: "Synthetic savings account" });
  const archived = accountFilter.getByRole("checkbox", {
    name: "Synthetic archive account — Old institution (archived)",
  });
  await expect(everyday).toBeVisible();
  await expect(archived).not.toBeChecked();

  await savings.check();
  await everyday.check();
  await page.getByRole("button", { name: "Apply filters" }).click();

  const both = [ids.account, ids.accountB].sort().join(",");
  await expect.poll(() => new URL(page.url()).searchParams.get("account")).toBe(both);
  await expect(everyday).toBeChecked();
  await expect(savings).toBeChecked();

  const everydayChip = page.getByRole("link", {
    name: /Account: Synthetic everyday account — Example institution/,
  });
  const savingsChip = page.getByRole("link", {
    name: /Account: Synthetic savings account/,
  });
  await expect(everydayChip).toBeVisible();
  await expect(savingsChip).toBeVisible();

  await page.getByLabel("Calendar month").fill("2026-10");
  await page.getByRole("button", { name: "Use month" }).click();
  await expect(page).toHaveURL(/mode=calendar/);
  await expect(page).toHaveURL(/preset=month/);
  await expect(page).toHaveURL(/month=2026-10/);
  await expect.poll(() => new URL(page.url()).searchParams.get("account")).toBe(both);

  await everydayChip.click();
  await expect.poll(() => new URL(page.url()).searchParams.get("account")).toBe(ids.accountB);
  await expect(everyday).not.toBeChecked();
  await expect(savings).toBeChecked();

  await page.goto(`/transactions?financial_account_ids=${ids.account},${ids.accountB}`);
  await expect(page.getByRole("heading", { level: 1, name: "Transactions" })).toBeVisible();
  const accountSelect = page.getByLabel("Account");
  await expect(accountSelect).toHaveValue("__multiple_accounts__");
  await expect(accountSelect).toContainText("2 accounts selected");
  await accountSelect.selectOption(ids.accountB);
  await expect
    .poll(() => new URL(page.url()).searchParams.get("financial_account_id"))
    .toBe(ids.accountB);
  await expect
    .poll(() => new URL(page.url()).searchParams.has("financial_account_ids"))
    .toBe(false);
});

test("Home keeps the chosen period across Categories and a fresh visit", async ({ page }) => {
  await login(page, "dark");
  await page.goto("/home");
  const current = (name: string) =>
    expect(page.getByRole("link", { name, exact: true })).toHaveAttribute("aria-current", "page");
  await current("Month to date");
  await page.getByRole("link", { name: "Last 6 months" }).click();
  await current("Last 6 months");
  await page
    .getByRole("navigation", { name: "Overview views" })
    .getByRole("link", { name: "Categories" })
    .click();
  await expect(page).toHaveURL(/view=categories.*preset=last_six_months/);
  await current("Last 6 months");
  await page.goto("/home");
  await current("Last 6 months");
  await page.goto("/home?mode=calendar&preset=previous_month");
  await current("Previous month");
  await page.goto("/home?view=categories");
  await current("Previous month");
});

test("category spending trend switches ranges and keeps exact monthly drill-downs", async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page, "light");
  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");

  const breakdown = page.getByRole("region", { name: "Category breakdown" });
  await expect(breakdown.locator(".category-share-track")).toHaveCount(2);
  await expect(breakdown.locator(".category-share-fill")).toHaveCount(2);

  await page.goto("/home?mode=calendar&preset=month_to_date");
  const trend = page.getByRole("region", { name: "Category spending trend" });
  await expect(trend).toBeVisible();
  await expect(trend.getByRole("button", { name: "3 months" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect(trend.getByRole("button", { name: "6 months" })).toHaveAttribute(
    "aria-pressed",
    "false",
  );
  await trend.getByText("Detailed breakdown").click();

  const table = trend.getByRole("table", {
    name: /Included Money out by category and month/,
  });
  await expect(table.getByRole("columnheader", { name: "Sep 2026", exact: true })).toBeVisible();
  await expect(table.getByRole("columnheader", { name: "Aug 2026", exact: true })).toHaveCount(0);

  await trend.getByRole("button", { name: "2 months", exact: true }).click();
  await expect(trend.getByRole("button", { name: "2 months", exact: true })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect(table.getByRole("columnheader", { name: "Sep 2026", exact: true })).toHaveCount(0);
  await expect(table.getByRole("columnheader", { name: "Oct 2026", exact: true })).toBeVisible();

  const groceries = table.getByRole("row", { name: /Household essentials and groceries/ });
  await expect(trend.getByText(/Missing coverage: the current period/)).toBeVisible();
  const november = groceries.getByRole("cell", { name: /R 175.00/ });
  await expect(november).toContainText("—");
  expect(await november.textContent()).not.toMatch(/[%↑↓]/);
  const october = groceries.getByRole("link", { name: "R 1 000.00" });
  await expect(october).toHaveAttribute("href", /start_date=2026-10-01/);
  await expect(october).toHaveAttribute("href", /end_date=2026-10-31/);
  await expect(october).toHaveAttribute("href", /category_id=22222222-2222-4222-8222-222222222222/);
  await expect(october).toHaveAttribute(
    "href",
    /financial_account_id=11111111-1111-4111-8111-111111111111/,
  );
  await expect(october).toHaveAttribute("href", /direction=out/);
  await expect(october).toHaveAttribute("href", /calculation_scope=included/);

  await trend.getByRole("button", { name: "6 months" }).click();
  await expect(table.getByRole("columnheader", { name: "Jun 2026", exact: true })).toBeVisible();
  await fits(page);

  await page.setViewportSize({ width: 320, height: 900 });
  await fits(page);
});

test("category spending trend keeps 12 salary-cycle columns readable on desktop", async ({
  page,
}, info) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "dark");
  await scenario(page, "category-cycles");
  await page.goto("/home?mode=salary_cycle");
  const trend = page.getByRole("region", { name: "Category spending trend" });
  await trend.getByRole("button", { name: "12 salary cycles" }).click();
  await trend.getByText("Detailed breakdown").click();
  const region = trend.getByRole("region", { name: "Scrollable category spending table" });
  const category = region.getByRole("columnheader", { name: "Category", exact: true });
  const row = region.getByRole("rowheader", { name: "Utilities" });
  await region.screenshot({ path: info.outputPath("breakdown.png") });
  expect((await category.boundingBox())!.width).toBeGreaterThanOrEqual(144);
  expect((await row.boundingBox())!.height).toBeLessThan(120);
  expect(
    await region
      .locator("thead tr:first-child th")
      .evaluateAll((cells) => cells.slice(1, -1).every((cell) => cell.clientWidth >= 144)),
  ).toBe(true);
  const left = (await row.boundingBox())!.x;
  await region.evaluate((node) => {
    node.scrollLeft = node.scrollWidth;
  });
  expect(await region.evaluate((node) => node.scrollLeft)).toBeGreaterThan(0);
  expect((await row.boundingBox())!.x).toBeCloseTo(left);
  await expect(region.getByRole("columnheader", { name: "Total", exact: true })).toBeInViewport();
  await fits(page);
});

test("category detail line chart labels all twelve outgoing amounts", async ({ page }, info) => {
  await login(page, "light");
  await scenario(page, "category-year");
  await page.goto(
    `/home/categories/${ids.category}?view=categories&mode=calendar&preset=last_twelve_months&category=${ids.category}&direction=out`,
  );
  const chart = page.getByRole("region", { name: "Category trend line chart" });
  await expect(chart.locator("line:not([stroke-dasharray])")).toHaveCount(11);
  await expect(chart.locator("line[stroke-dasharray]")).toHaveAttribute("y1", "36%");
  await expect(page.getByText("Monthly average: R 640.00 · 12 complete months")).toBeVisible();
  await expect(chart.locator("text")).toHaveCount(12);
  await expect(chart.locator("text").nth(9)).toHaveText("R 1 000.00");
  const table = page.getByRole("table", { name: "Money in and money out by period bucket" });
  await expect(table.getByRole("link", { name: "R 1 000.00" })).toHaveAttribute(
    "href",
    /start_date=2026-10-01&end_date=2026-10-31.*category_id=.*direction=out/,
  );
  for (const width of [1440, 320]) {
    await page.setViewportSize({ width, height: 900 });
    await fits(page);
    const averageLabel = await chart.getByText("R 640.00", { exact: true }).boundingBox();
    const averageLine = await chart.locator("line[stroke-dasharray]").boundingBox();
    expect(averageLabel!.x + averageLabel!.width).toBeLessThan(averageLine!.x);
    expect(Math.abs(averageLabel!.y + averageLabel!.height / 2 - averageLine!.y)).toBeLessThan(2);
    if (width === 1440)
      expect(await chart.evaluate((node) => node.scrollWidth <= node.clientWidth)).toBe(true);
    const boxes = await chart
      .locator("text")
      .evaluateAll((nodes) => nodes.map((node) => node.getBoundingClientRect().toJSON()));
    expect(boxes.every((box, index) => index === 0 || box.left > boxes[index - 1].right)).toBe(
      true,
    );
    expect(
      await table
        .getByRole("link", { name: "R 1 000.00" })
        .evaluate((node) => node.getClientRects().length),
    ).toBe(1);
    await page.setViewportSize({ width, height: 1500 });
    await chart.locator("..").screenshot({ path: info.outputPath(`year-${width}.png`) });
    await page.setViewportSize({ width, height: 900 });
  }
  await chart.focus();
  await page.keyboard.press("End");
  await page.keyboard.press("ArrowRight");
  await expect.poll(() => chart.evaluate((node) => node.scrollLeft)).toBeGreaterThan(0);
});

test("category spending trend keeps long desktop totals within the plot height", async ({
  page,
}, info) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await login(page, "light");
  await scenario(page, "long-category-list");
  await page.goto("/home?mode=calendar&preset=month_to_date");
  const trend = page.getByRole("region", { name: "Category spending trend" });
  const chart = trend.getByRole("region", { name: /Grouped spending chart/ });
  const totals = trend.getByRole("group", { name: "Focus category" });
  const list = totals.locator(".spending-list");
  await expect(totals.getByRole("button")).toHaveCount(18);
  expect(await list.evaluate((node) => node.scrollHeight > node.clientHeight)).toBe(true);
  expect((await totals.boundingBox())!.height).toBeLessThanOrEqual(
    (await chart.boundingBox())!.height + 1,
  );
  await trend.screenshot({ path: info.outputPath("long-totals.png") });
  const last = totals.getByRole("button").last();
  await last.focus();
  await page.keyboard.press("Enter");
  await expect(chart).toHaveAccessibleName(/groceries 18$/);
  expect(await list.evaluate((node) => node.scrollTop)).toBeGreaterThan(0);
  await totals.getByRole("button", { name: "All categories" }).click();
  await expect(chart).toHaveAccessibleName(/All categories$/);
});

for (const theme of ["light", "dark"] as const) {
  test(`${theme}: category spending trend shows a dashed amount axis`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await login(page, theme);
    await page.goto("/home?mode=calendar&preset=month_to_date");

    const trend = page.getByRole("region", { name: "Category spending trend" });
    const labels = trend.locator(".chart-axis-label");
    await expect(labels).toHaveCount(3);
    await expect(trend.getByRole("group", { name: "Chart type" })).toHaveCount(0);
    const groceries = trend.locator('span[title^="Oct 2026 · Household"]');
    const transport = trend.locator('span[title^="Oct 2026 · Synthetic"]');
    expect((await transport.boundingBox())!.x).toBeGreaterThan((await groceries.boundingBox())!.x);
    await expect(labels.nth(0)).toHaveText("R 1 000.00");
    await expect(labels.nth(1)).toHaveText("R 500.00");
    await expect(labels.nth(2)).toHaveText("R 0.00");

    const lines = trend.locator(".chart-axis-line");
    await expect(lines).toHaveCount(3);
    for (const line of await lines.all()) {
      await expect(line).toHaveCSS("border-top-style", "dashed");
      await expect(line).toHaveCSS(
        "border-top-color",
        theme === "dark" ? "rgb(248, 250, 252)" : "rgb(0, 0, 0)",
      );
    }
  });
}

async function comparisonContrast(value: Locator, token: string) {
  return value.evaluate((node, cssToken) => {
    const color = getComputedStyle(node).color;
    const tokenColor = getComputedStyle(node).getPropertyValue(cssToken).trim().toLowerCase();
    const parseRgb = (value: string) => {
      const match = /^rgb\((\d+), (\d+), (\d+)\)$/.exec(value);
      if (!match) throw new Error(`Expected an opaque RGB color, received ${value}`);
      return match.slice(1).map(Number);
    };
    let background = "rgba(0, 0, 0, 0)";
    for (let ancestor: Element | null = node; ancestor; ancestor = ancestor.parentElement) {
      background = getComputedStyle(ancestor).backgroundColor;
      if (background !== "rgba(0, 0, 0, 0)") break;
    }
    const foreground = parseRgb(color);
    const rgbHex =
      "#" + foreground.map((channel) => channel.toString(16).padStart(2, "0")).join("");
    function luminance(channels: number[]) {
      const [r, g, b] = channels
        .map((channel) => channel / 255)
        .map((channel) =>
          channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4,
        );
      return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
    const fg = luminance(foreground);
    const bg = luminance(parseRgb(background));
    return { rgbHex, tokenColor, ratio: (Math.max(fg, bg) + 0.05) / (Math.min(fg, bg) + 0.05) };
  }, token);
}

test.describe("category change accessibility", () => {
  test.use({ hasTouch: true });

  for (const theme of ["light", "dark"]) {
    for (const width of [320, 375, 1440]) {
      test(`${theme} ${width}px: change, focus, scrolling and touch disclosure`, async ({
        page,
      }, info) => {
        await page.setViewportSize({ width, height: 900 });
        await login(page, theme);
        await scenario(page, "category-change");
        await page.goto("/home?mode=calendar&preset=month_to_date");
        if (theme === "dark") {
          await expect(page.locator("html")).toHaveClass(/\bdark\b/);
        } else {
          await expect(page.locator("html")).not.toHaveClass(/\bdark\b/);
        }

        const trend = page.getByRole("region", { name: "Category spending trend" });
        await expect(trend.getByRole("table")).toHaveCount(0);
        await expect(trend.locator(".spending-delta")).toHaveText("↑ 16.7%");
        const longestRange = trend.getByRole("button", { name: "12 months" });
        expect((await longestRange.boundingBox())!.height).toBeLessThan(50);
        await page.setViewportSize({ width, height: 1500 });
        await trend.screenshot({ path: info.outputPath("grouped.png") });
        await page.setViewportSize({ width, height: 900 });
        const period = trend.getByRole("button", { name: /^Nov 2026:/ });
        await period.tap();
        await expect(trend.getByRole("tooltip")).toContainText("R 175.00");
        await page.keyboard.press("Escape");
        await expect(trend.getByRole("tooltip")).toHaveCount(0);
        await trend.getByRole("button", { name: /^Synthetic transport/ }).tap();
        await expect(trend.locator(".spending-delta")).toHaveText("↓ 100.0%");
        await expect(trend.locator(".chart-axis-label").first()).toHaveText("R 50.00");
        await fits(page);
        await trend.getByRole("button", { name: "All categories" }).tap();
        await trend.getByRole("button", { name: "6 months" }).click();
        const tableSummary = trend.getByText("Detailed breakdown");
        await tableSummary.focus();
        await page.keyboard.press("Enter");
        const scroller = trend.getByRole("region", { name: "Scrollable category spending table" });
        const table = scroller.getByRole("table", {
          name: /Included Money out by category and month/,
        });
        const header = table.getByRole("rowheader", { name: "Change vs previous period" });
        await expect(table.getByRole("row", { name: /Total recorded/ })).toContainText(
          "↑ R 25.00 (+16.7%)",
        );
        await expect(header).toHaveCount(1);
        await expect(header).toHaveAttribute("scope", "row");
        await expect(table.getByText("vs 1–21 Oct 2026", { exact: true })).toBeVisible();
        await expect(trend.getByText("To date: 1–21 Nov 2026", { exact: true })).toBeVisible();
        await expect(trend.getByText("vs 1–31 May 2026", { exact: true })).toBeVisible();

        const groceries = table.getByRole("row", { name: /Household essentials and groceries/ });
        const transport = table.getByRole("row", {
          name: /longer-distance household travel expenses \(archived\)/,
        });
        await expect(transport.getByRole("rowheader")).toHaveAttribute("scope", "row");
        await expect(
          groceries.getByRole("cell", { name: /Spending increased.*\+9\.1%/ }),
        ).toBeVisible();
        const increase = groceries.getByRole("cell", { name: /Spending increased.*\+75.0%/ });
        const decrease = transport
          .getByRole("cell", { name: /Spending decreased.*−100.0%/ })
          .filter({ hasText: "Nov 2026" });
        const contrasts: Record<string, number> = {};
        for (const [cell, percentage, arrow, token] of [
          [increase, "+75.0%", "↑", "--chart-in"],
          [decrease, "−100.0%", "↓", "--chart-out"],
        ] as const) {
          await expect(cell.getByText(arrow, { exact: true })).toBeVisible();
          const value = cell.getByText(percentage, { exact: true });
          await expect(value).toBeVisible();
          const evidence = await comparisonContrast(value, token);
          expect(evidence.rgbHex).toBe(evidence.tokenColor);
          expect(evidence.ratio).toBeGreaterThanOrEqual(4.5);
          contrasts[token] = evidence.ratio;
        }
        const contrastPath = info.outputPath("direction-contrast.json");
        await writeFile(contrastPath, JSON.stringify(contrasts));
        await info.attach("direction-contrast", {
          path: contrastPath,
          contentType: "application/json",
        });

        await page.keyboard.press("Tab");
        await expect(scroller).toBeFocused();
        if (width < 700) {
          await page.keyboard.press("ArrowRight");
          await expect
            .poll(async () => scroller.evaluate((node) => node.scrollLeft))
            .toBeGreaterThan(0);
        }
        const groceryLinks = groceries.getByRole("link");
        await expect(groceryLinks).toHaveCount(6);
        await expect(groceries.getByRole("link", { name: "R 1 000.00" })).toHaveAttribute(
          "href",
          /start_date=2026-10-01&end_date=2026-10-31/,
        );
        for (const link of await groceryLinks.all()) {
          await link.focus();
          await expect(link).toBeFocused();
          expect(await link.evaluate((node) => node.getClientRects().length)).toBe(1);
        }
        const summary = increase.locator("summary");
        const amounts = increase.locator("details");
        await page.keyboard.press("Tab");
        await expect(summary).toBeFocused();
        await page.keyboard.press("Enter");
        await expect(amounts).toHaveAttribute("open", "");
        await expect(amounts.getByText("R 175.00")).toBeVisible();
        await expect(amounts.getByText("R 100.00")).toBeVisible();

        await summary.tap();
        await expect(amounts).not.toHaveAttribute("open");
        await summary.tap();
        await expect(amounts).toHaveAttribute("open", "");
        await increase.scrollIntoViewIfNeeded();
        await expect
          .poll(() =>
            increase.evaluate((cell) => {
              const scrollRegion = cell.closest('[role="region"]')!;
              const content = cell.getBoundingClientRect();
              const bounds = scrollRegion.getBoundingClientRect();
              return content.left >= bounds.left - 1 && content.right <= bounds.right + 1;
            }),
          )
          .toBe(true);
        await fits(page);
        const screenshot = info.outputPath("category-change.png");
        await page.screenshot({ path: screenshot });
        await info.attach("category-change", { path: screenshot, contentType: "image/png" });
      });
    }
  }
});

for (const theme of ["light", "dark"]) {
  for (const width of [320, 375, 1440]) {
    test(`${theme} ${width}px: authenticated screens retain labels, amounts and controls`, async ({
      page,
    }, info) => {
      await page.setViewportSize({ width, height: 900 });
      await login(page, theme);
      for (const [route, title] of [
        ["/home?mode=calendar&preset=month_to_date", "Overview"],
        ["/home?mode=calendar&preset=month_to_date&view=trends", "Overview"],
        ["/transactions", "Transactions"],
        [`/transactions/${ids.transaction}`, "Transaction detail"],
        ["/imports", "Imports"],
        ["/imports?tab=reviews", "Imports"],
        ["/imports?tab=history", "Imports"],
        [`/imports/review/${ids.review}`, "Import review"],
        [`/imports/${ids.statement}`, "Statement detail"],
        ["/settings", "Settings"],
        ["/settings?tab=categories", "Settings"],
        ["/settings?tab=category-groups", "Settings"],
        ["/settings?tab=merchant-tags", "Settings"],
        ["/settings?tab=aliases", "Settings"],
        ["/settings?tab=ignored-keywords", "Settings"],
        ["/settings?tab=profile", "Settings"],
      ]) {
        await page.goto(route);
        if (route === "/transactions") {
          await expect(page.getByRole("table", { name: "Matching transactions" })).toBeVisible();
          await expect(page.getByRole("checkbox", { name: "Select this page" })).toBeVisible();
          await expect(page.getByRole("button", { name: "Show bulk edit" })).toHaveAttribute(
            "aria-expanded",
            "false",
          );
          await expect(
            page.getByRole("button", { name: "Select all matching filters" }),
          ).not.toBeVisible();
        }
        await expect(
          page.getByRole("heading", { level: 1, name: title, exact: true }),
        ).toBeVisible();
        await expect(page.getByTestId("landing-example")).toHaveCount(0);
        await expect(page.locator("body")).not.toContainText("R24,000");
        await expect(page.locator("body")).not.toContainText(AUDIENCE_OUTCOME_DETAIL);
        const nav = page.getByRole("navigation", { name: "Workspace", exact: true });
        for (const name of [
          "Overview",
          "Transactions",
          "Imports",
          "Goals",
          "Budgets",
          "Settings",
        ]) {
          await expect(nav.getByRole("link", { name, exact: true })).toBeVisible();
        }
        await expect(
          page.getByRole("img", {
            name: /50% complete\. 1 of 2 visible transactions need attention/,
          }),
        ).toHaveText("50%");
        await fits(page);
        const frame = await page.evaluate(() => {
          const header = document.querySelector(".finance-shell")?.getBoundingClientRect();
          const content = document.querySelector(".finance-scroll")?.getBoundingClientRect();
          return {
            documentFixed: document.documentElement.scrollHeight <= window.innerHeight + 1,
            headerTop: header?.top ?? -1,
            headerBottom: header?.bottom ?? -1,
            contentTop: content?.top ?? -1,
            contentHeight: content?.height ?? 0,
          };
        });
        expect(frame.documentFixed).toBe(true);
        expect(frame.headerTop).toBe(0);
        expect(frame.contentTop).toBeGreaterThanOrEqual(frame.headerBottom - 1);
        expect(frame.contentHeight).toBeGreaterThan(0);
        expect(await page.locator("h1").evaluate((el) => getComputedStyle(el).fontSize)).toBe(
          width < 700 ? "24px" : "26px",
        );
        if (route === "/imports?tab=history") {
          const history = page.getByRole("table", { name: "Committed import history" });
          await expect(history.getByRole("columnheader", { name: "Account" })).toBeAttached();
          await expect(
            history.getByText("Synthetic everyday account", { exact: true }),
          ).toBeVisible();
        }
        if (route.includes("view=trends")) {
          const moneyTrend = page.getByRole("region", { name: "Trend", exact: true });
          await expect(
            moneyTrend.locator('span:has-text("Money in") > span[aria-hidden="true"]').first(),
          ).toHaveCSS(
            "border-top-color",
            theme === "dark" ? "rgb(74, 222, 128)" : "rgb(22, 101, 52)",
          );
          await expect(
            moneyTrend.locator('span:has-text("Money out") > span[aria-hidden="true"]').first(),
          ).toHaveCSS(
            "border-top-color",
            theme === "dark" ? "rgb(248, 113, 113)" : "rgb(153, 27, 27)",
          );
          await expect(moneyTrend.locator("line[data-average]").nth(0)).toHaveCSS(
            "stroke",
            theme === "dark" ? "rgb(74, 222, 128)" : "rgb(22, 101, 52)",
          );
          await expect(moneyTrend.locator("line[data-average]").nth(1)).toHaveCSS(
            "stroke",
            theme === "dark" ? "rgb(248, 113, 113)" : "rgb(153, 27, 27)",
          );
          await expect(moneyTrend.getByText("Out R 1 234.56", { exact: true })).toBeVisible();
        }
        if (route === "/home?mode=calendar&preset=month_to_date") {
          await expect(page.getByRole("region", { name: "Category spending trend" })).toBeVisible();
        }
        if (route === "/settings?tab=categories") {
          const activeTab = page.getByRole("tab", { name: "Categories", exact: true });
          await activeTab.hover();
          const tabContrast = await activeTab.evaluate((element) => {
            const style = getComputedStyle(element);
            const parse = (value: string) => (value.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
            const luminance = (values: number[]) =>
              values
                .map((value) => {
                  const channel = value / 255;
                  return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
                })
                .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0);
            const foreground = luminance(parse(style.color));
            const background = luminance(parse(style.backgroundColor));
            const lighter = Math.max(foreground, background);
            const darker = Math.min(foreground, background);
            return (lighter + 0.05) / (darker + 0.05);
          });
          expect(tabContrast).toBeGreaterThanOrEqual(4.5);
        }
        if (route === "/transactions") {
          await expect(page.getByText("2 transactions filtered")).toBeVisible();
          const transactionsTable = page.getByRole("table", { name: "Matching transactions" });
          await expect(
            transactionsTable.getByRole("columnheader", { name: "Tags" }),
          ).toBeAttached();
          await expect(
            transactionsTable.getByText("Synthetic corner shop", { exact: true }),
          ).toBeVisible();
          if (width > 700) {
            const lastCellFitsFrame = await transactionsTable.evaluate((table) => {
              const cell = table.querySelector('td[data-label="Actions"]');
              const frame = table.closest(".finance-table-frame");
              if (!cell || !frame) return false;
              return cell.getBoundingClientRect().right <= frame.getBoundingClientRect().right;
            });
            expect(lastCellFitsFrame).toBe(true);
          }
          const rowSuggestion = page.getByRole("button", {
            name: /Add suggested tag Synthetic row suggestion/,
          });
          await expect(rowSuggestion).toBeVisible();
          await page.mouse.move(1, 1);
          const rowSuggestionBefore = await rowSuggestion.evaluate((element) => {
            const style = getComputedStyle(element);
            return { border: style.borderColor, cursor: style.cursor };
          });
          expect(rowSuggestionBefore.cursor).toBe("pointer");
          await rowSuggestion.hover();
          expect(
            await rowSuggestion.evaluate((element) => getComputedStyle(element).borderColor),
          ).not.toBe(rowSuggestionBefore.border);
          await expect(
            page.getByRole("button", {
              name: /^Confirm category Household essentials and groceries for/,
            }),
          ).toBeVisible();
          await page
            .getByRole("button", {
              name: /^Edit inline$|^Close inline editor$/,
            })
            .last()
            .click();
          await expect(
            page.getByRole("button", { name: "Add suggested tag Synthetic suggested tag" }),
          ).toBeVisible();
          const neutralButton = page
            .getByRole("button", { name: /^Edit inline$|^Close inline editor$/ })
            .last();
          await page.mouse.move(1, 1);
          const neutralBorderBefore = await neutralButton.evaluate(
            (element) => getComputedStyle(element).borderColor,
          );
          await neutralButton.hover();
          expect(
            await neutralButton.evaluate((element) => getComputedStyle(element).borderColor),
          ).not.toBe(neutralBorderBefore);
          const visibleFilter = page.getByRole("button", { name: "Visible", exact: true });
          await visibleFilter.hover();
          const filterContrast = await visibleFilter.evaluate((element) => {
            const style = getComputedStyle(element);
            const parse = (value: string) => (value.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
            const luminance = (values: number[]) =>
              values
                .map((value) => {
                  const channel = value / 255;
                  return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
                })
                .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0);
            const foreground = luminance(parse(style.color));
            const background = luminance(parse(style.backgroundColor));
            const lighter = Math.max(foreground, background);
            const darker = Math.min(foreground, background);
            return (lighter + 0.05) / (darker + 0.05);
          });
          expect(filterContrast).toBeGreaterThanOrEqual(4.5);
          const samples = await page.evaluate(() => {
            const rgb = (value: string) => (value.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
            const luminance = (values: number[]) =>
              values
                .map((n) => {
                  const s = n / 255;
                  return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
                })
                .reduce((sum, n, i) => sum + n * [0.2126, 0.7152, 0.0722][i], 0);
            const ratio = (a: number[], b: number[]) => {
              const l = [luminance(a), luminance(b)].sort((x, y) => y - x);
              return (l[0] + 0.05) / (l[1] + 0.05);
            };
            const field = getComputedStyle(document.querySelector('input[type="search"]')!);
            const nav = getComputedStyle(
              document.querySelector('.finance-nav-link[aria-current="page"]')!,
            );
            const primary = getComputedStyle(
              Array.from(document.querySelectorAll("button")).find(
                (el) => el.textContent === "Review change",
              )!,
            );
            const secondary = getComputedStyle(document.querySelector(".finance-page-heading p")!);
            const dark = document.documentElement.classList.contains("dark");
            return {
              ratios: {
                fieldText: ratio(rgb(field.color), rgb(field.backgroundColor)),
                fieldBoundary: ratio(rgb(field.borderColor), rgb(field.backgroundColor)),
                navText: ratio(rgb(nav.color), rgb(nav.backgroundColor)),
                primaryText: ratio(rgb(primary.color), rgb(primary.backgroundColor)),
                primaryBoundary: ratio(rgb(primary.borderColor), rgb(primary.backgroundColor)),
                secondaryGlass: ratio(rgb(secondary.color), dark ? [42, 62, 91] : [225, 237, 252]),
              },
              primaryColors: {
                background: primary.backgroundColor,
                foreground: primary.color,
              },
            };
          });
          for (const [role, value] of Object.entries(samples.ratios))
            expect(value, role).toBeGreaterThanOrEqual(
              role === "fieldBoundary" || role === "primaryBoundary" ? 3 : 4.5,
            );
          expect(samples.primaryColors.background).toBe(
            theme === "dark" ? "rgb(154, 194, 255)" : "rgb(37, 99, 216)",
          );
          expect(samples.primaryColors.foreground).toBe(
            theme === "dark" ? "rgb(11, 33, 69)" : "rgb(255, 255, 255)",
          );
          if (theme === "dark") {
            const material = await page.evaluate(() => {
              const app = document.querySelector(".finance-app");
              const shell = document.querySelector(".finance-shell");
              const card = document.querySelector(
                ".finance-workspace .card-shadow:not(.finance-summary)",
              );
              const tableHead = document.querySelector(".finance-record-table thead");
              return {
                appBackground: app ? getComputedStyle(app).backgroundImage : "none",
                shellBlur: shell ? getComputedStyle(shell).backdropFilter : "none",
                cardBackground: card ? getComputedStyle(card).backgroundColor : "transparent",
                tableHeadBackground: tableHead
                  ? getComputedStyle(tableHead).backgroundColor
                  : "transparent",
              };
            });
            expect(material.appBackground).toContain("radial-gradient");
            expect(material.shellBlur).not.toBe("none");
            expect(material.cardBackground).toMatch(/^rgba\(/);
            expect(material.tableHeadBackground).toMatch(/^rgba\(/);
          }
          if (width === 1440)
            expect(
              await page
                .getByRole("button", { name: "Search", exact: true })
                .evaluate((el) => el.getBoundingClientRect().height),
            ).toBe(36);
          await expect(
            page.locator('td[data-label="Classification"] [data-confirmed="true"]').first(),
          ).toBeVisible();
          await expect(
            page.locator('td[data-label="Classification"]').filter({ hasText: "Unconfirmed" }),
          ).toBeVisible();
          await expect(page.locator('td[data-label="Amount"]').first()).toContainText(
            "-1234.56 ZAR",
          );
          const tree = await page
            .getByRole("table", { name: "Matching transactions" })
            .ariaSnapshot();
          expect(tree).toContain("columnheader");
          expect(tree).toContain("cell");
          expect(tree).toContain("-1234.56 ZAR");
          if (theme === "dark" && width === 1440) {
            const frames = await page.evaluate(async () => {
              const intervals: number[] = [];
              let previous = performance.now();
              for (let frame = 0; frame < 60; frame++) {
                await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
                const now = performance.now();
                intervals.push(now - previous);
                previous = now;
                window.scrollTo(0, frame * 25);
              }
              window.scrollTo(0, 0);
              intervals.sort((a, b) => a - b);
              return { median: intervals[30], p95: intervals[57], maximum: intervals[59] };
            });
            console.log("dark-shell-scroll-frame-sample", JSON.stringify(frames));
          }
        }
        if (route.includes("review/")) {
          await expect(page.getByText("Blocks import", { exact: true })).toBeVisible();
          await expect(page.getByRole("button", { name: "Commit import" })).toBeDisabled();
          await expect(page.getByText("Suggested · Alias match")).toBeVisible();
          await expect(page.getByText("1 suggested")).toBeVisible();
          const pages = page.getByRole("navigation", { name: "Review pages" });
          const rowsTable = page.getByRole("table", { name: "Import review rows" });
          expect(await pages.evaluate((node) => node.getBoundingClientRect().top)).toBeLessThan(
            await rowsTable.evaluate((node) => node.getBoundingClientRect().top),
          );
          await expect(pages.getByLabel("Sort by date")).toBeVisible();
          await expect(pages.getByLabel("Rows per page")).toBeVisible();
          if (width > 700) {
            const lastCellFitsFrame = await rowsTable.evaluate((table) => {
              const cell = table.querySelector('td[data-label="Actions"]');
              const frame = table.closest(".finance-table-frame");
              if (!cell || !frame) return false;
              return cell.getBoundingClientRect().right <= frame.getBoundingClientRect().right;
            });
            expect(lastCellFitsFrame).toBe(true);
            const reviewFrameAligns = await page.evaluate(() => {
              const frame = document
                .querySelector('table[aria-label="Import review rows"]')
                ?.closest(".finance-table-frame");
              const quick = document.querySelector('nav[aria-label="Review pages"]');
              if (!frame || !quick) return false;
              const frameRect = frame.getBoundingClientRect();
              const quickRect = quick.getBoundingClientRect();
              return (
                Math.abs(frameRect.left - quickRect.left) <= 1 &&
                Math.abs(frameRect.right - quickRect.right) <= 1
              );
            });
            expect(reviewFrameAligns).toBe(true);
          }
        }
        if (
          [
            "/transactions",
            "/home?mode=calendar&preset=month_to_date",
            "/imports?tab=history",
            "/settings?tab=aliases",
          ].includes(route)
        ) {
          await page.screenshot({
            path: info.outputPath(`${title.toLowerCase()}-${theme}-${width}.png`),
            fullPage: true,
          });
        }
      }
    });
  }

  test(`${theme}: keyboard drawer, tabs, destructive confirmation and material fallbacks`, async ({
    page,
  }) => {
    await page.setViewportSize({ width: 375, height: 900 });
    await login(page, theme);
    await page.goto("/transactions");
    const opener = page.getByRole("button", {
      name: "Synthetic groceries — monthly household purchase",
      exact: true,
    });
    await opener.focus();
    await page.keyboard.press("Enter");
    const drawer = page.getByRole("dialog", { name: "Transaction detail drawer" });
    await expect(drawer).toBeVisible();
    await expect(drawer.getByRole("button", { name: "Close detail" })).toBeFocused();
    await page.keyboard.press("Shift+Tab");
    expect(await drawer.evaluate((el) => el.contains(document.activeElement))).toBe(true);
    await page.keyboard.press("Escape");
    await expect(opener).toBeFocused();
    expect(await opener.evaluate((el) => getComputedStyle(el).outlineWidth)).toBe("2px");
    await page.locator(".finance-scroll").evaluate((node) => {
      node.scrollTop = 0;
    });
    const search = page.getByLabel("Search description or tag");
    await search.focus();
    await page.keyboard.press("PageDown");
    await expect.poll(() => scrollTop(page)).toBeGreaterThan(0);
    await page.locator(".finance-scroll").evaluate((node) => {
      node.scrollTop = 0;
    });
    for (let index = 0; index < 32; index++) {
      await page.keyboard.press("Tab");
      const focused = await page.evaluate(() => {
        const scroll = document.querySelector(".finance-scroll");
        const active = document.activeElement;
        if (!(scroll instanceof HTMLElement) || !(active instanceof HTMLElement)) {
          return { inside: false, visible: true };
        }
        if (!scroll.contains(active)) {
          return { inside: false, visible: true };
        }
        const pane = scroll.getBoundingClientRect();
        const box = active.getBoundingClientRect();
        return { inside: true, visible: box.top >= pane.top - 1 && box.bottom <= pane.bottom + 1 };
      });
      if (focused.inside) {
        expect(focused.visible, "Keyboard focus must remain visible in the content region").toBe(
          true,
        );
      }
      const overlap = await page.evaluate(() => {
        const active = document.activeElement?.getBoundingClientRect();
        const toggle = document
          .querySelector('button[aria-label="Switch between light and dark theme"]')
          ?.getBoundingClientRect();
        return (
          active &&
          toggle &&
          document.activeElement?.getAttribute("aria-label") !==
            "Switch between light and dark theme" &&
          active.left < toggle.right &&
          active.right > toggle.left &&
          active.top < toggle.bottom &&
          active.bottom > toggle.top
        );
      });
      expect(overlap, "Keyboard focus must not be covered by the theme toggle").toBe(false);
    }
    await page.goto("/settings");
    const accounts = page.getByRole("tab", { name: "Accounts", exact: true });
    await accounts.focus();
    await page.keyboard.press("End");
    await expect(page.getByRole("tab", { name: "Profile", exact: true })).toBeFocused();
    await expect(page).toHaveURL(/tab=profile/);
    await page.keyboard.press("Home");
    await expect(accounts).toBeFocused();
    await page.goto(`/imports/${ids.statement}`);
    await page.getByRole("button", { name: "Delete statement…" }).click();
    await expect(page.getByText(/exactly its 2 owned transactions/)).toBeVisible();
    await expect(page.getByRole("button", { name: "Delete permanently" })).not.toBeFocused();
    await page.getByRole("button", { name: "Keep statement" }).click();
    await expect(page.getByRole("button", { name: "Delete permanently" })).toHaveCount(0);
    await fits(page);
    await page.emulateMedia({ reducedMotion: "reduce" });
    const cdp = await page.context().newCDPSession(page);
    await cdp.send("Emulation.setEmulatedMedia", {
      features: [{ name: "prefers-reduced-transparency", value: "reduce" }],
    });
    expect(
      await page.locator(".finance-shell").evaluate((el) => getComputedStyle(el).backdropFilter),
    ).toBe("none");
    const opaqueFallback = await page.evaluate(() => {
      const app = document.querySelector(".finance-app");
      const card = document.querySelector(".finance-workspace .card-shadow:not(.finance-summary)");
      return {
        background: app ? getComputedStyle(app).backgroundImage : "none",
        card: card ? getComputedStyle(card).backgroundColor : "transparent",
      };
    });
    expect(opaqueFallback.background).toBe("none");
    expect(opaqueFallback.card).not.toMatch(/^rgba\(/);
    await page.emulateMedia({ forcedColors: "active" });
    const activeDestination = page
      .getByRole("navigation", { name: "Workspace", exact: true })
      .locator('[aria-current="page"]');
    await expect(activeDestination).toBeVisible();
    expect(
      await activeDestination.evaluate((element) => getComputedStyle(element).borderBottomWidth),
    ).toBe("3px");
    expect(await page.locator(".finance-nav-icon").first().isVisible()).toBe(false);
  });

  test(`${theme}: empty, partial read, error and captured bulk confirmation stay distinct`, async ({
    page,
  }) => {
    await login(page, theme);
    await page.setViewportSize({ width: 320, height: 900 });
    await scenario(page, "empty");
    await page.goto("/transactions");
    await expect(page.getByRole("heading", { name: "No transactions yet" })).toBeVisible();
    await fits(page);
    await scenario(page, "error");
    await page.goto("/transactions");
    await expect(page.getByRole("heading", { name: "Transactions could not load" })).toBeVisible();
    await fits(page);
    await scenario(page, "account-error");
    await page.goto("/transactions");
    await expect(page.getByRole("heading", { name: "Transactions unavailable" })).toBeVisible();
    await expect(page.getByText(/We did not sign you out/)).toBeVisible();
    await expect(page.getByRole("button", { name: "Retry account check" })).toBeVisible();
    await fits(page);
    await scenario(page, "partial");
    await page.goto("/transactions");
    await expect(page.getByRole("main").getByRole("alert")).toContainText(
      "Some accounts, categories, or tags could not be loaded",
    );
    await expect(
      page.locator('td[data-label="Classification"] [data-confirmed="true"]').first(),
    ).toBeVisible();
    await fits(page);
    await scenario(page, "ready");
    await page.goto("/transactions");
    await showBulkEdit(page);
    await page.getByRole("checkbox", { name: /^Select transaction Synthetic groceries/ }).check();
    await page.getByRole("button", { name: "Hide", exact: true }).click();
    await page.getByRole("button", { name: "Review change", exact: true }).click();
    await expect(page.getByRole("heading", { name: "Confirm this change" })).toBeVisible();
    await expect(page.getByText(/1 will change and 0 already match/)).toBeVisible();
    await expect(page.getByRole("button", { name: "Apply change", exact: true })).toBeEnabled();
    await fits(page);
    await page.reload();
    await expect(page.getByRole("heading", { name: "Recovered confirmation" })).toBeVisible();
    await expect(page.getByRole("button", { name: "Apply change", exact: true })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Abandon and prepare again" })).toBeVisible();
    await fits(page);
  });

  test(`${theme}: local pending, success and changed-version feedback remain readable`, async ({
    page,
  }) => {
    await login(page, theme);
    await page.setViewportSize({ width: 375, height: 900 });
    await page.goto("/transactions");
    await scenario(page, "pending");
    await page.getByLabel("Search description or tag").fill("synthetic");
    await page.getByRole("button", { name: "Search", exact: true }).click();
    await expect(page.getByText("Refreshing…", { exact: true })).toBeVisible();
    await expect(page.getByRole("heading", { level: 1, name: "Transactions" })).toBeVisible();
    await fits(page);
    await expect(page.getByText("Refreshing…", { exact: true })).toHaveCount(0);
    await scenario(page, "conflict");
    await page.goto(`/transactions/${ids.transaction}`);
    await page
      .getByRole("button", { name: "Remove tag Synthetic corner shop", exact: true })
      .click();
    await page.getByRole("button", { name: "Save classification", exact: true }).click();
    await expect(
      page.getByRole("alert").filter({ hasText: /changed|version|another/i }),
    ).toBeVisible();
    await fits(page);
    await scenario(page, "ready");
    await page.goto("/settings");
    await page.getByLabel("Account name", { exact: true }).fill("Synthetic new account");
    await page.getByRole("button", { name: "Add ZAR account", exact: true }).click();
    await expect(page.getByRole("status")).toContainText(/created|added/i);
    await fits(page);
  });

  test(`${theme}: steady navigation starts new destinations at the top and restores Back/Forward`, async ({
    page,
  }) => {
    await login(page, theme);
    await page.setViewportSize({ width: 375, height: 900 });
    await page.goto("/transactions");
    await expect(page.getByRole("heading", { level: 1, name: "Transactions" })).toBeVisible();
    const headerBefore = await page.locator(".finance-shell").evaluate((node) => {
      const box = node.getBoundingClientRect();
      return { top: box.top, height: box.height };
    });
    await page.evaluate(() => {
      (window as Window & { __argusNoReload?: string }).__argusNoReload = "same-document";
    });
    await expect.poll(() => scrollTop(page)).toBe(0);
    const transactionsPosition = await setScrollTop(page, 600);
    expect(transactionsPosition).toBeGreaterThan(0);
    const headerScrolled = await page.locator(".finance-shell").evaluate((node) => {
      const box = node.getBoundingClientRect();
      return { top: box.top, height: box.height };
    });
    expect(headerScrolled.top).toBe(headerBefore.top);
    expect(headerScrolled.height).toBe(headerBefore.height);
    expect(await page.evaluate(() => window.scrollY)).toBe(0);

    await page
      .getByRole("navigation", { name: "Workspace", exact: true })
      .getByRole("link", { name: "Imports", exact: true })
      .click();
    await expect(page).toHaveURL(/\/imports$/);
    await expect(page.getByRole("heading", { level: 1, name: "Imports" })).toBeVisible();
    await expect.poll(() => scrollTop(page)).toBe(0);
    expect(
      await page.evaluate(() => (window as Window & { __argusNoReload?: string }).__argusNoReload),
    ).toBe("same-document");
    expect(
      await page.locator(".finance-shell").evaluate((node) => node.getBoundingClientRect().top),
    ).toBe(0);

    const importsPosition = await setScrollTop(page, 400);
    expect(importsPosition).toBeGreaterThan(0);
    await page.goBack();
    await expect(page).toHaveURL(/\/transactions$/);
    await expect(page.getByRole("heading", { level: 1, name: "Transactions" })).toBeVisible();
    await expect.poll(() => scrollTop(page)).toBe(transactionsPosition);

    await page.goForward();
    await expect(page).toHaveURL(/\/imports$/);
    await expect(page.getByRole("heading", { level: 1, name: "Imports" })).toBeVisible();
    await expect.poll(() => scrollTop(page)).toBe(importsPosition);

    for (const [label, path, heading] of [
      ["Settings", /\/settings$/, "Settings"],
      ["Overview", /\/home$/, "Overview"],
      ["Transactions", /\/transactions$/, "Transactions"],
    ] as const) {
      await page
        .getByRole("navigation", { name: "Workspace", exact: true })
        .getByRole("link", { name: label, exact: true })
        .click();
      await expect(page).toHaveURL(path);
      await expect(page.getByRole("heading", { level: 1, name: heading })).toBeVisible();
      await expect.poll(() => scrollTop(page)).toBe(0);
      expect(await page.evaluate(() => window.scrollY)).toBe(0);
    }
    expect(
      await page.evaluate(() => (window as Window & { __argusNoReload?: string }).__argusNoReload),
    ).toBe("same-document");

    await page.goto("/home?mode=calendar&preset=month_to_date");
    await expect(page.getByRole("heading", { level: 1, name: "Overview" })).toBeVisible();
    await expect.poll(() => scrollTop(page)).toBe(0);
    const overviewPosition = await setScrollTop(page, 500);
    expect(overviewPosition).toBeGreaterThan(0);
    await page
      .getByRole("navigation", { name: "Overview views" })
      .getByRole("link", { name: "Summary", exact: true })
      .evaluate((node) => (node as HTMLAnchorElement).click());
    await expect(page).toHaveURL(/view=summary/);
    await expect.poll(() => scrollTop(page)).toBe(0);
    expect(await setScrollTop(page, 220)).toBeGreaterThan(0);
    await page.goBack();
    await expect(page).not.toHaveURL(/view=summary/);
    await expect.poll(() => scrollTop(page)).toBe(overviewPosition);
    await page.goForward();
    await expect(page).toHaveURL(/view=summary/);
    await expect.poll(() => scrollTop(page)).toBe(220);

    await page.goto("/settings");
    await expect(page.getByRole("heading", { level: 1, name: "Settings" })).toBeVisible();
    expect(await setScrollTop(page, 120)).toBeGreaterThan(0);
    await page
      .getByRole("tab", { name: "Categories", exact: true })
      .evaluate((node) => (node as HTMLButtonElement).click());
    await expect(page).toHaveURL(/tab=categories/);
    await expect.poll(() => scrollTop(page)).toBeGreaterThan(0);

    await page.goto("/transactions");
    const saved = await page.locator(".finance-scroll").evaluate((node) => {
      node.scrollTop = node.scrollHeight;
      return node.scrollTop;
    });
    expect(saved).toBeGreaterThan(0);
    await page
      .getByRole("navigation", { name: "Workspace", exact: true })
      .getByRole("link", { name: "Imports", exact: true })
      .click();
    await expect(page.getByRole("heading", { level: 1, name: "Imports" })).toBeVisible();
    await page.setViewportSize({ width: 375, height: 1800 });
    await page.goBack();
    await expect(page).toHaveURL(/\/transactions$/);
    await expect(page.getByRole("heading", { level: 1, name: "Transactions" })).toBeVisible();
    const maximum = await page
      .locator(".finance-scroll")
      .evaluate((node) => node.scrollHeight - node.clientHeight);
    await expect.poll(() => scrollTop(page)).toBe(maximum);
    expect(maximum).toBeLessThan(saved);
    expect(await page.evaluate(() => window.scrollY)).toBe(0);

    await page.getByRole("button", { name: "Log out" }).click();
    await expect(page).toHaveURL(/\/login$/);
    await expect(page.locator(".finance-app")).toHaveCount(0);
    const released = await page.evaluate(() => ({
      htmlOverflow: getComputedStyle(document.documentElement).overflow,
      bodyOverflow: getComputedStyle(document.body).overflow,
    }));
    expect(released.htmlOverflow).not.toBe("hidden");
    expect(released.bodyOverflow).not.toBe("hidden");
  });

  test(`${theme}: touch targets, long exact values and enlarged text reflow`, async ({
    browser,
  }) => {
    const context = await browser.newContext({
      viewport: { width: 375, height: 900 },
      hasTouch: true,
      isMobile: true,
    });
    const page = await context.newPage();
    await login(page, theme);
    await page.goto("/transactions");
    expect(
      await page
        .getByRole("button", { name: "Search", exact: true })
        .evaluate((el) => el.getBoundingClientRect().height),
    ).toBeGreaterThanOrEqual(44);
    expect(
      await page
        .getByRole("navigation", { name: "Workspace", exact: true })
        .getByRole("link", { name: "Transactions", exact: true })
        .evaluate((el) => el.getBoundingClientRect().height),
    ).toBeGreaterThanOrEqual(44);
    await page
      .locator('td[data-label="Amount"]')
      .first()
      .evaluate((el) => {
        el.textContent = "-12345678901234567890.01 ZAR";
      });
    await page
      .locator('td[data-label="Classification"]')
      .first()
      .evaluate((el) => {
        el.textContent = "Unconfirmed — ExtremelyLongSyntheticCategoryWithoutSpaces".repeat(3);
      });
    await page.evaluate(() => {
      document.documentElement.style.fontSize = "200%";
      const style = document.createElement("style");
      style.textContent =
        ".finance-workspace * { line-height: 1.5 !important; letter-spacing: .12em !important; word-spacing: .16em !important; } .finance-workspace p { margin-bottom: 2em !important; }";
      document.head.append(style);
    });
    await page.setViewportSize({ width: 320, height: 900 });
    await fits(page);
    const amount = page.locator('td[data-label="Amount"]').first();
    expect(await amount.textContent()).toBe("-12345678901234567890.01 ZAR");
    expect(await amount.evaluate((el) => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
    await page.setViewportSize({ width: 320, height: 480 });
    const shortViewport = await page.evaluate(async () => {
      await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
      const header = document.querySelector(".finance-shell")?.getBoundingClientRect();
      const content = document.querySelector(".finance-scroll")?.getBoundingClientRect();
      return {
        bodyFixed: document.body.getBoundingClientRect().height <= window.innerHeight + 1,
        windowScroll: window.scrollY,
        headerBottom: header?.bottom ?? -1,
        contentTop: content?.top ?? -1,
        contentHeight: content?.height ?? 0,
      };
    });
    expect(shortViewport.bodyFixed).toBe(true);
    expect(shortViewport.windowScroll).toBe(0);
    expect(shortViewport.contentTop).toBeGreaterThanOrEqual(shortViewport.headerBottom - 1);
    expect(shortViewport.contentHeight).toBeGreaterThan(0);
    await page.mouse.move(10, 10);
    await page.mouse.wheel(0, 5000);
    await expect.poll(() => scrollTop(page)).toBe(0);
    expect(await page.evaluate(() => window.scrollY)).toBe(0);
    await page
      .getByRole("navigation", { name: "Workspace", exact: true })
      .getByRole("link", { name: "Settings", exact: true })
      .focus();
    const focusedNavigation = await page.evaluate(() => {
      const header = document.querySelector(".finance-shell")?.getBoundingClientRect();
      const active = document.activeElement?.getBoundingClientRect();
      return {
        visible:
          header !== undefined &&
          active !== undefined &&
          active.top >= header.top - 1 &&
          active.bottom <= header.bottom + 1,
        windowScroll: window.scrollY,
      };
    });
    expect(focusedNavigation.visible).toBe(true);
    expect(focusedNavigation.windowScroll).toBe(0);
    await fits(page);
    await context.close();
  });
}

for (const theme of ["light", "dark"]) {
  for (const width of [320, 375, 1440]) {
    test(`${theme} ${width}px: Admin remains restricted and read-only`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await login(page, theme);
      await page.goto("/admin");

      await expect(
        page.getByRole("heading", { level: 1, name: "Admin", exact: true }),
      ).toBeVisible();
      const restriction = page.getByText("Restricted area", { exact: true });
      await expect(restriction).toBeVisible();
      expect((await comparisonContrast(restriction, "--ink")).ratio).toBeGreaterThanOrEqual(4.5);
      await expect(page.getByText("synthetic@example.test", { exact: true })).toBeVisible();
      const customerHome = page.getByRole("link", { name: "Customer home" });
      await expect(customerHome).toHaveAttribute("href", "/home");
      await expect(page.locator("form")).toHaveCount(0);
      await expect(page.getByRole("textbox")).toHaveCount(0);
      await expect(
        page.getByRole("button", { name: "Switch between light and dark theme" }),
      ).toHaveCount(1);
      await expect(page.locator(".finance-workspace")).toHaveCount(0);
      await expect(page.locator("body")).not.toContainText("R24,000");
      await fits(page);

      await page.keyboard.press("Tab");
      await expect(customerHome).toBeFocused();
      expect(await customerHome.evaluate((element) => getComputedStyle(element).outlineWidth)).toBe(
        "3px",
      );
    });
  }
}
