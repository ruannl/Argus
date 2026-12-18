import { mkdir, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "@playwright/test";

// Portable: the OS temp directory survives Playwright clearing test-results,
// and ARGUS_WALKTHROUGH_STATE can point both specs at the approved temp file.
const STATE_FILE =
  process.env.ARGUS_WALKTHROUGH_STATE ?? join(tmpdir(), "thread15-budget-walkthrough-state.json");
const EVIDENCE = "../docs/evidence/thread-15";

async function signIn(page: Page) {
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("user@example.test");
  await page.getByLabel("Password", { exact: true }).fill("walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);
}

function budgetsRegion(page: Page) {
  return page.getByRole("region", { name: "Budgets" });
}

async function openEditor(page: Page) {
  const budgets = budgetsRegion(page);
  await budgets.getByRole("button", { name: "Edit plan" }).click();
  return budgets;
}

async function setAmount(page: Page, name: string, amount: string) {
  const budgets = budgetsRegion(page);
  const input = budgets.getByLabel(`Planned amount for ${name}`, { exact: true });
  await input.fill(amount);
}

async function save(page: Page) {
  await budgetsRegion(page).getByRole("button", { name: "Save changed amounts" }).click();
}

test("real stack saves a budget, refuses a stale save, links transactions and removes a planned category", async ({
  page,
  context,
}) => {
  const runId = randomUUID();
  await page.setViewportSize({ width: 1280, height: 900 });
  await signIn(page);
  await page.goto("/home?view=summary&mode=calendar&preset=month_to_date");

  const totals = page.getByRole("region", { name: "Period totals" });
  await expect(totals.getByText("R 3 600.00").first()).toBeVisible();
  await expect(totals.getByText("R 200.00").first()).toBeVisible();

  await page.goto("/budgets?mode=calendar&preset=month_to_date");
  const firstBudgets = budgetsRegion(page);
  await expect(firstBudgets.getByRole("heading", { name: "Budgets" })).toBeVisible();
  await expect(firstBudgets.getByText(/No categories carry a planned amount yet/)).toBeVisible();
  await expect(firstBudgets.getByText("Unplanned Expense")).toBeVisible();
  await expect(firstBudgets.getByText("Groceries").first()).toBeVisible();

  // Both tabs open the same revision before either saves.
  const staleTab = await context.newPage();
  await staleTab.setViewportSize({ width: 1280, height: 900 });
  await staleTab.goto("/budgets?mode=calendar&preset=month_to_date");
  await openEditor(page);
  await openEditor(staleTab);

  await setAmount(page, "Groceries", "5100");
  await setAmount(page, "Dining and takeaways", "1200");
  await setAmount(page, "Travel", "800");
  await save(page);
  await expect(budgetsRegion(page).getByText("Plan saved.")).toBeVisible();
  await expect(budgetsRegion(page).getByText("Remaining R 2 800.00 so far").first()).toBeVisible();

  await setAmount(staleTab, "Groceries", "5200");
  await save(staleTab);
  await expect(staleTab.getByText(/This plan changed in another tab/)).toBeVisible();

  await staleTab.getByRole("button", { name: "Reload current plan" }).click();
  await expect(staleTab.getByLabel("Planned amount for Groceries", { exact: true })).toHaveValue(
    "5100.00",
  );
  await setAmount(staleTab, "Groceries", "5200");
  await save(staleTab);
  await expect(staleTab.getByText("Plan saved.")).toBeVisible();
  await staleTab.close();

  await page.reload();
  const budgets = budgetsRegion(page);
  await expect(budgets.getByText("Remaining R 2 900.00 so far").first()).toBeVisible();
  await expect(budgets.getByText("Remaining R 900.00 so far").first()).toBeVisible();
  await expect(budgets.getByText("Remaining R 300.00 so far").first()).toBeVisible();
  await expect(budgets.getByText(/R 2 500\.00 out/).first()).toBeVisible();
  await expect(budgets.getByText(/R 200\.00 in/).first()).toBeVisible();
  await expect(budgets.getByText(/R 300\.00 net · 1 transaction/)).toBeVisible();

  const recordedLink = budgets.getByRole("link", {
    name: "Open recorded transactions for Groceries",
  });
  const recordedCategory = new URL(
    (await recordedLink.getAttribute("href")) ?? "",
    "http://127.0.0.1:3000",
  ).searchParams.get("category_id");
  expect(recordedCategory).toMatch(/^[0-9a-f-]{36}$/);
  await recordedLink.click();
  await expect(page).toHaveURL(/\/transactions\?/);
  expect(page.url()).toContain(`category_id=${recordedCategory}`);
  expect(page.url()).toContain("category_confirmed=true");
  await expect(page.getByText("Walkthrough groceries large shop")).toBeVisible();
  await expect(page.getByText("Walkthrough groceries top up")).toBeVisible();
  await expect(page.getByText("Walkthrough groceries refund")).toBeVisible();
  await expect(page.getByText("Walkthrough hidden purchase")).not.toBeVisible();
  await page.goBack();
  await expect(budgets.getByRole("heading", { name: "Budgets" })).toBeVisible();

  await budgets
    .getByRole("link", { name: "Open suggested unconfirmed transactions for Groceries" })
    .click();
  await expect(page).toHaveURL(/category_confirmed=false/);
  await expect(page.getByText("Walkthrough groceries suggested pack")).toBeVisible();
  await page.goBack();
  await expect(budgets.getByRole("heading", { name: "Budgets" })).toBeVisible();

  await page.goto("/settings");
  await page.getByRole("tab", { name: "Categories" }).click();
  const diningRow = page.getByRole("row").filter({ hasText: "Dining and takeaways" });
  await diningRow.getByRole("button", { name: "Edit Dining and takeaways" }).click();
  const editor = page
    .locator('[id^="category-editor-"]')
    .filter({ hasText: "Dining and takeaways" });
  await editor.getByText("Delete category", { exact: true }).click();
  await expect(editor.getByText(/current planned amount is/)).toBeVisible();
  await expect(editor.getByText("R 1 200.00")).toBeVisible();
  await editor.getByRole("button", { name: "Confirm delete category" }).click();
  await expect(page.getByText(/R 1 200\.00 planned amount removed/)).toBeVisible();

  await page.goto("/budgets?mode=calendar&preset=month_to_date");
  await expect(
    budgetsRegion(page).getByRole("heading", { level: 4, name: "Dining and takeaways" }),
  ).not.toBeVisible();
  await expect(
    budgetsRegion(page).getByRole("heading", { level: 4, name: "Uncategorised" }),
  ).toBeVisible();
  await expect(budgetsRegion(page).getByText(/Recorded R 300\.00 out/)).toBeVisible();

  await page.goto("/home?view=summary&mode=calendar&preset=month_to_date");
  await expect(totals.getByText("R 3 600.00").first()).toBeVisible();
  await expect(totals.getByText("R 200.00").first()).toBeVisible();

  await page.goto("/goals");
  await expect(page.getByRole("heading", { name: "Goals", level: 1 })).toBeVisible();
  await page.goto("/home?view=summary&mode=calendar&preset=month_to_date");

  for (const storage of [
    await page.evaluate(() => JSON.stringify({ ...localStorage })),
    await page.evaluate(() => JSON.stringify({ ...sessionStorage })),
  ]) {
    expect(storage).not.toContain("Walkthrough");
    expect(storage).not.toContain("5200");
  }
  expect(page.url()).not.toContain("Walkthrough");

  await mkdir(EVIDENCE, { recursive: true });
  await page.screenshot({ path: `${EVIDENCE}/walkthrough-desktop.png`, fullPage: true });

  // Direct Budgets-page evidence, not just the Overview shell.
  await page.goto("/budgets?mode=calendar&preset=month_to_date");
  await expect(budgetsRegion(page).getByRole("heading", { name: "Budgets" })).toBeVisible();
  await page.screenshot({ path: `${EVIDENCE}/walkthrough-budgets-desktop.png`, fullPage: true });
  await page.setViewportSize({ width: 375, height: 900 });
  await page.reload();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
  await page.screenshot({ path: `${EVIDENCE}/walkthrough-budgets-mobile.png`, fullPage: true });
  await page
    .getByRole("region", { name: "Planned versus recorded" })
    .screenshot({ path: `${EVIDENCE}/walkthrough-budgets-mobile-chart.png` });

  await mkdir(dirname(STATE_FILE), { recursive: true });
  await writeFile(
    STATE_FILE,
    JSON.stringify({
      run_id: runId,
      groceries_plan: "5200.00",
      travel_plan: "800.00",
      groceries_remaining: "R 2 900.00",
      travel_remaining: "R 300.00",
      report_money_out: "R 3 600.00",
      report_money_in: "R 200.00",
      removed_dining_plan: "R 1 200.00",
      uncategorised_recorded: "R 300.00",
    }),
  );
});
