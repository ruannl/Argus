import { expect, test, type Page } from "@playwright/test";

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

async function createGroup(page: Page, name: string) {
  await page.getByLabel("New group name").fill(name);
  await page.getByRole("button", { name: "Create group" }).click();
  await expect(page.getByText("Expense group created.")).toBeVisible();
}

async function assignGroup(page: Page, category: string, group: string) {
  await page.getByLabel(`Group for ${category}`, { exact: true }).selectOption({ label: group });
  await page.getByRole("button", { name: `Save group for ${category}` }).click();
  await expect(page.getByText("Category moved to the group.")).toBeVisible();
}

async function fits(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
}

test("expense groups reconcile the summary and survive moving and removing groups", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await scenario(page, "category-groups");

  await page.goto("/settings?tab=category-groups");
  await expect(page.getByRole("heading", { name: "Expense groups" })).toBeVisible();
  await createGroup(page, "Transport");
  await assignGroup(page, "Fuel", "Transport");
  await assignGroup(page, "Parking and tolls", "Transport");
  const groupsTable = page.getByRole("table", { name: "Expense groups" });
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText("Fuel");
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText(
    "Parking and tolls",
  );

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  const breakdown = page.getByRole("region", { name: "Category breakdown" });
  await expect(
    breakdown.getByRole("heading", { name: "Money out by expense group" }),
  ).toBeVisible();
  await expect(breakdown.getByText("Transport").first()).toBeVisible();
  await expect(breakdown.getByText("R 1 000.00").first()).toBeVisible();

  const transportSummary = breakdown.locator("summary").filter({ hasText: "Transport" });
  await transportSummary.focus();
  await expect(transportSummary).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(breakdown.getByText("Fuel").first()).toBeVisible();
  await expect(breakdown.getByText("Parking and tolls").first()).toBeVisible();
  await expect(breakdown.getByText("R 900.00").first()).toBeVisible();
  await expect(breakdown.getByText("R 100.00").first()).toBeVisible();
  await expect(breakdown.getByText("Groceries").first()).toBeVisible();
  await expect(breakdown.getByText("R 200.00").first()).toBeVisible();

  const fuelLink = breakdown.getByRole("link", { name: "Fuel" }).first();
  await expect(fuelLink).toHaveAttribute("href", /category=aaaaaaa1-aaaa-4aaa-8aaa-aaaaaaaaaaa1/);
  await expect(breakdown.getByRole("link", { name: "Open transactions" }).first()).toHaveAttribute(
    "href",
    /category_id=aaaaaaa1-aaaa-4aaa-8aaa-aaaaaaaaaaa1/,
  );

  await page.goto("/home?view=summary&mode=calendar&preset=month_to_date");
  await expect(
    page.getByRole("region", { name: "Period totals" }).getByText("Money in", { exact: true }),
  ).toBeVisible();
  const periodTotals = page.getByRole("region", { name: "Period totals" });
  const moneyInCard = periodTotals
    .locator(".finance-summary")
    .filter({ hasText: "Money in" })
    .first();
  await expect(moneyInCard.getByText("R 0.00")).toBeVisible();
  await expect(periodTotals.getByText("R 1 200.00").first()).toBeVisible();
  const budgetCard = page.getByRole("heading", { name: "Budgets" }).locator("..").locator("..");
  await expect(budgetCard.getByText("R 5 000.00").first()).toBeVisible();

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  await expect(
    breakdown.getByRole("heading", { name: "Money out by expense group" }),
  ).toBeVisible();
  await expect(breakdown.getByRole("heading", { name: "Money out by category" })).toHaveCount(0);

  await page.goto("/home/comparison?mode=calendar&preset=month_to_date");
  await expect(page.getByRole("heading", { name: "Period Comparison" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Money out by expense group" })).toHaveCount(0);

  await page.goto(
    "/home/categories/aaaaaaa1-aaaa-4aaa-8aaa-aaaaaaaaaaa1?mode=calendar&preset=month_to_date",
  );
  await expect(page.getByRole("heading", { name: "Overview detail" })).toBeVisible();
  await expect(page.getByText("R 900.00").first()).toBeVisible();
  await expect(page.getByRole("heading", { name: "Money out by expense group" })).toHaveCount(0);

  // Move one member to another group; both periods use current membership and
  // the headline is unchanged.
  await page.goto("/settings?tab=category-groups");
  await createGroup(page, "Other");
  await assignGroup(page, "Parking and tolls", "Other");

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  await expect(breakdown.getByText("Transport").first()).toBeVisible();
  await expect(breakdown.getByText("Other").first()).toBeVisible();
  await expect(breakdown.getByText("R 900.00").first()).toBeVisible();
  await expect(breakdown.getByText("R 100.00").first()).toBeVisible();

  // Removing a category from its group leaves the category ungrouped and the
  // headline unchanged; it does not delete the category.
  await page.goto("/settings?tab=category-groups");
  await page.getByRole("button", { name: "Remove Fuel from group" }).click();
  await expect(page.getByText("Category removed from its group.")).toBeVisible();
  await expect(groupsTable.getByText("No categories")).toBeVisible();

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  await expect(breakdown.getByText("Transport")).toHaveCount(0);
  await expect(breakdown.getByText("Fuel").first()).toBeVisible();
  await expect(breakdown.getByText("R 900.00").first()).toBeVisible();

  // Removing every group returns to the original flat category rendering.
  await page.goto("/settings?tab=category-groups");
  await page.getByRole("button", { name: "Remove Transport" }).click();
  await page.getByRole("button", { name: "Confirm remove Transport" }).click();
  await expect(page.getByText("Expense group removed.")).toBeVisible();
  await page.getByRole("button", { name: "Remove Other" }).click();
  await page.getByRole("button", { name: "Confirm remove Other" }).click();
  await expect(page.getByText("No expense groups yet.")).toBeVisible();

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  await expect(breakdown.getByRole("heading", { name: "Money out by category" })).toBeVisible();
  await expect(breakdown.getByRole("heading", { name: "Money out by expense group" })).toHaveCount(
    0,
  );
  await expect(breakdown.getByText("Fuel").first()).toBeVisible();
  await expect(breakdown.getByText("Parking and tolls").first()).toBeVisible();
  await expect(breakdown.getByText("Groceries").first()).toBeVisible();
});

test("adds the opt-in suggested expense groups individually", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1000 });
  await login(page, "light");
  await scenario(page, "category-groups");

  await page.goto("/settings?tab=category-groups");
  await expect(page.getByRole("heading", { name: "Suggested groups" })).toBeVisible();
  await expect(page.getByText("Medical aid · Medical insurance · Medical expenses")).toBeVisible();
  await expect(page.getByRole("button", { name: "Add suggested groups" })).toHaveCount(0);

  const groupsTable = page.getByRole("table", { name: "Expense groups" });
  for (const groupName of [
    "Transport",
    "Health",
    "Insurance",
    "Connectivity",
    "Everyday",
    "Admin",
  ]) {
    const add = page.getByRole("button", { name: `Add suggested group ${groupName}` });
    await add.click();
    await expect(add).toHaveCount(0);
  }
  await expect(page.getByText(/Suggested expense group added/)).toBeVisible();
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText("Fuel");
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText(
    "Parking and tolls",
  );
  await expect(groupsTable.getByLabel("Categories in Connectivity")).toContainText("Internet");
  await expect(groupsTable.getByLabel("Categories in Connectivity")).toContainText(
    "Phone / mobile",
  );
  await expect(groupsTable.getByLabel("Categories in Everyday")).toContainText("Groceries");
  await expect(groupsTable.getByLabel("Categories in Everyday")).toContainText("Childcare");
  await expect(groupsTable.getByLabel("Categories in Admin")).toContainText("Debt repayments");
  await expect(page.getByText("All suggested expense groups are already present.")).toBeVisible();
});

test("grouped summary stays within a narrow viewport", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page, "light");
  await scenario(page, "category-groups");

  await page.goto("/settings?tab=category-groups");
  await createGroup(page, "Transport");
  await assignGroup(page, "Fuel", "Transport");
  await assignGroup(page, "Parking and tolls", "Transport");
  const groupsTable = page.getByRole("table", { name: "Expense groups" });
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText("Fuel");
  await expect(groupsTable.getByLabel("Categories in Transport")).toContainText(
    "Parking and tolls",
  );

  await page.goto("/home?view=categories&mode=calendar&preset=month_to_date");
  const breakdown = page.getByRole("region", { name: "Category breakdown" });
  const transportSummary = breakdown.locator("summary").filter({ hasText: "Transport" });
  await transportSummary.focus();
  await page.keyboard.press("Enter");
  await expect(breakdown.getByText("Fuel").first()).toBeVisible();
  await expect(breakdown.getByText("R 900.00").first()).toBeVisible();
  await fits(page);
});
