import { readFile, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, test } from "@playwright/test";

const STATE_FILE =
  process.env.ARGUS_WALKTHROUGH_STATE ?? join(tmpdir(), "thread15-budget-walkthrough-state.json");

// The operator stops and restarts the ASP.NET backend between spec 04 and this
// spec. This spec starts no service; it verifies the committed plan and the
// category removal after that external restart.
test("the committed plan survives an external backend restart", async ({ page }) => {
  const state = JSON.parse(await readFile(STATE_FILE, "utf8")) as {
    run_id: string;
    groceries_plan: string;
    travel_plan: string;
    groceries_remaining: string;
    travel_remaining: string;
    report_money_out: string;
    report_money_in: string;
    uncategorised_recorded: string;
  };

  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("user@example.test");
  await page.getByLabel("Password", { exact: true }).fill("walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);

  await page.goto("/home?view=summary&mode=calendar&preset=month_to_date");
  const totals = page.getByRole("region", { name: "Period totals" });
  await expect(totals.getByText(state.report_money_out).first()).toBeVisible();
  await expect(totals.getByText(state.report_money_in).first()).toBeVisible();

  await page.goto("/budgets?mode=calendar&preset=month_to_date");
  const budgets = page.getByRole("region", { name: "Budgets" });
  await expect(budgets.getByRole("heading", { name: "Budgets" })).toBeVisible();
  // The chart disclosure table repeats these amounts, so assert inside the
  // visible planned-category row rather than the first matching text node.
  const groceriesRow = budgets
    .getByRole("listitem")
    .filter({ has: page.getByRole("heading", { level: 4, name: "Groceries" }) });
  const travelRow = budgets
    .getByRole("listitem")
    .filter({ has: page.getByRole("heading", { level: 4, name: "Travel" }) });
  await expect(groceriesRow.getByText(/Remaining/).first()).toContainText(
    state.groceries_remaining,
  );
  await expect(travelRow.getByText(/Remaining/).first()).toContainText(state.travel_remaining);

  // Read the surviving saved amounts back from the rendered editor rather than
  // repeating what the first spec wrote to the artifact.
  await budgets.getByRole("button", { name: "Edit plan" }).click();
  await expect(budgets.getByLabel("Planned amount for Groceries", { exact: true })).toHaveValue(
    state.groceries_plan,
  );
  await expect(budgets.getByLabel("Planned amount for Travel", { exact: true })).toHaveValue(
    state.travel_plan,
  );
  const observedGroceries = await budgets
    .getByLabel("Planned amount for Groceries", { exact: true })
    .inputValue();
  const observedTravel = await budgets
    .getByLabel("Planned amount for Travel", { exact: true })
    .inputValue();
  await budgets.getByRole("button", { name: "Close editor" }).click();
  await expect(
    budgets.getByRole("heading", { level: 4, name: "Dining and takeaways" }),
  ).not.toBeVisible();
  await expect(budgets.getByRole("heading", { level: 4, name: "Uncategorised" })).toBeVisible();
  await expect(
    budgets.getByText(
      new RegExp(`Recorded ${state.uncategorised_recorded.replaceAll(".", "\\.")} out`),
    ),
  ).toBeVisible();

  await budgets.getByRole("link", { name: "Open recorded transactions for Groceries" }).click();
  await expect(page.getByText("Walkthrough groceries large shop")).toBeVisible();
  await expect(page.getByText("Walkthrough groceries top up")).toBeVisible();
  await page.goBack();

  await writeFile(
    STATE_FILE.replace(/\.json$/, "-after-restart.json"),
    JSON.stringify({
      run_id: state.run_id,
      groceries_plan: observedGroceries,
      travel_plan: observedTravel,
      observed: "plan fields, removal and transaction links read from the UI after restart",
    }),
  );
});
