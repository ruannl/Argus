import { expect, test, type Page } from "@playwright/test";

import { ids } from "./fixture-backend";

async function scenario(page: Page, name = "ready") {
  await page.request.post("http://127.0.0.1:3211/__scenario", { data: { scenario: name } });
}

async function login(page: Page, name = "ready", theme?: "light" | "dark") {
  await scenario(page, name);
  if (theme) {
    await page.addInitScript((value) => localStorage.setItem("argus-theme", value), theme);
  }
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("synthetic@example.test");
  await page.getByLabel("Password", { exact: true }).fill("Synthetic-only-password1!");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);
}

test("shows the all-account comparison and saves one exact plan change", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page);
  await page.goto("/budgets");

  const budgets = page.getByRole("region", { name: "Budgets" });
  await expect(budgets.getByRole("heading", { name: "Budgets" })).toBeVisible();
  await expect(budgets.getByText(/All accounts · both money directions/).first()).toBeVisible();
  await expect(budgets.getByText(/Uses your current plan, even for past periods/)).toBeVisible();
  await expect(budgets.getByText("Remaining R 4 000.00 so far").first()).toBeVisible();
  await expect(budgets.getByText(/R 1 000\.00 out/).first()).toBeVisible();
  await expect(budgets.getByRole("heading", { name: "Planned versus recorded" })).toBeVisible();
  await expect(budgets.getByText(/Planned R 5 000\.00 · Recorded R 1 000\.00/)).toBeVisible();

  await budgets.getByRole("button", { name: "Edit plan" }).click();
  const amount = budgets.getByLabel("Planned amount for Household essentials and groceries");
  await amount.fill("6000");
  await budgets.getByRole("button", { name: "Save changed amounts" }).click();

  await expect(budgets.getByText("Plan saved.")).toBeVisible();
  await expect(budgets.getByText("Remaining R 5 000.00 so far").first()).toBeVisible();
  await expect(
    budgets.getByRole("heading", { level: 4, name: "Household essentials and groceries" }),
  ).toBeVisible();

  const recorded = budgets.getByRole("link", {
    name: "Open recorded transactions for Household essentials and groceries",
  });
  const href = await recorded.getAttribute("href");
  const params = new URL(href ?? "", "http://127.0.0.1:3210").searchParams;
  expect(params.get("category_id")).toBe(ids.category);
  expect(params.get("category_kind")).toBe("Expense");
  expect(params.get("category_confirmed")).toBe("true");
  expect(params.has("financial_account_id")).toBe(false);
  expect(params.has("merchant_tag")).toBe(false);
  expect(params.has("direction")).toBe(false);
});

test("offers supported choices for an unsupported period without changing dates silently", async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page, "budget-unsupported");
  await page.goto("/budgets?mode=custom&start_date=2026-11-01&end_date=2026-11-10");

  const budgets = page.getByRole("region", { name: "Budgets" });
  await expect(budgets.getByText("This period cannot be compared")).toBeVisible();
  await expect(budgets.getByText(/do not exactly equal a supported/)).toBeVisible();
  await expect(budgets.getByRole("link", { name: "Month to date" })).toHaveAttribute(
    "href",
    "/budgets?mode=calendar&preset=month_to_date",
  );
  await expect(budgets.getByRole("link", { name: "Previous month" })).toHaveAttribute(
    "href",
    "/budgets?mode=calendar&preset=previous_month",
  );

  await budgets.getByRole("button", { name: "Edit plan" }).click();
  await expect(
    budgets.getByLabel("Planned amount for Household essentials and groceries"),
  ).toHaveValue("5000.00");
  await expect(budgets.getByRole("button", { name: "Save changed amounts" })).toBeVisible();
});

test("keeps Overview and Budgets independent when only one read fails", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page, "budget-error");
  await page.goto("/home?view=summary");

  // A failed budget read leaves the Overview report and its period controls intact.
  await expect(
    page.getByText(/Budget amounts could not be refreshed|Budget amounts could not be loaded/),
  ).toBeVisible();
  await expect(
    page.getByRole("region", { name: "Period totals" }).getByText("Money in", { exact: true }),
  ).toBeVisible();
  await expect(page.getByRole("link", { name: "Open Budgets" })).toBeVisible();

  // The dedicated page still recovers the saved plan without a comparison.
  await page.goto("/budgets");
  const budgets = page.getByRole("region", { name: "Budgets" });
  await budgets.getByRole("button", { name: "Load plan without comparison" }).click();
  await expect(budgets.getByRole("heading", { name: "Standing plan" })).toBeVisible();
  await expect(budgets.getByText(/Only the saved standing plan is shown/)).toBeVisible();
  await expect(budgets.getByText("Planned categories")).not.toBeVisible();

  // A failed report leaves the Overview card usable.
  await scenario(page, "partial");
  await page.goto("/home");
  await expect(page.getByText("Overview unavailable")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Budgets" })).toBeVisible();
  await expect(page.getByText("R 5 000.00").first()).toBeVisible();
});

test("summarises the plan on the Overview and links to the full page", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page);
  await page.goto("/home?view=summary");

  const card = page.getByRole("region", { name: "Budgets" });
  await expect(card.getByRole("heading", { name: "Budgets" })).toBeVisible();
  await expect(card.getByText("R 5 000.00").first()).toBeVisible();
  await expect(card.getByText("R 1 000.00").first()).toBeVisible();
  await expect(card.getByRole("link", { name: "Open Budgets" })).toHaveAttribute(
    "href",
    /\/budgets\?mode=calendar&preset=month_to_date/,
  );
});

test("keeps the Overview selection through the Budgets return context", async ({ page }) => {
  await login(page);
  await page.goto("/home?view=summary&mode=calendar&preset=previous_month");

  await page.getByRole("link", { name: "Open Budgets" }).click();
  await expect(page).toHaveURL(/\/budgets\?mode=calendar&preset=month_to_date/);
  await expect(page).toHaveURL(/overview_context=/);

  await page.getByRole("link", { name: "Overview" }).click();
  await expect(page).toHaveURL(/\/home\?view=summary&mode=calendar&preset=previous_month/);
  await expect(page).not.toHaveURL(/overview_context=/);
});

test("keeps an uncertain or stale save explicit and never presents it as success", async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page, "budget-unknown");
  await page.goto("/budgets");

  const budgets = page.getByRole("region", { name: "Budgets" });
  await budgets.getByRole("button", { name: "Edit plan" }).click();
  await budgets.getByLabel("Planned amount for Household essentials and groceries").fill("6100");
  await budgets.getByRole("button", { name: "Save changed amounts" }).click();

  await expect(budgets.getByText(/could not confirm whether the plan was saved/)).toBeVisible();
  await expect(
    budgets.getByText(/No further save is allowed until the current plan is read successfully/),
  ).toBeVisible();
  await expect(budgets.getByText("Plan saved.")).not.toBeVisible();
  await expect(budgets.getByRole("button", { name: "Reload current plan" })).toBeVisible();

  await scenario(page, "budget-conflict");
  await page.goto("/budgets?mode=calendar&preset=month_to_date");
  await budgets.getByRole("button", { name: "Edit plan" }).click();
  await budgets.getByLabel("Planned amount for Household essentials and groceries").fill("6200");
  await budgets.getByRole("button", { name: "Save changed amounts" }).click();

  await expect(budgets.getByText(/changed in another tab/)).toBeVisible();
  await expect(budgets.getByRole("button", { name: "Reload current plan" })).toBeVisible();
});

for (const theme of ["light", "dark"] as const) {
  for (const width of [320, 375, 1280]) {
    test(`${theme} ${width}px: Budgets labels, focus and reflow stay usable`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await login(page, "ready", theme);
      await page.goto("/budgets");
      await expect(page.locator("html")).toHaveClass(
        theme === "dark" ? /\bdark\b/ : /^(?!.*\bdark\b).*$/,
      );

      const budgets = page.getByRole("region", { name: "Budgets" });
      const toggle = page.locator("#budget-plan-editor-toggle");
      await expect(budgets.getByRole("heading", { name: "Budgets" })).toBeVisible();
      await toggle.focus();
      await expect(toggle).toBeFocused();
      await toggle.click();
      await expect(toggle).toHaveAttribute("aria-expanded", "true");

      const amount = budgets.getByLabel("Planned amount for Household essentials and groceries");
      await expect(amount).toBeVisible();
      for (const control of [
        toggle,
        amount,
        budgets.getByRole("button", { name: /Save changed amounts/ }),
      ]) {
        const box = await control.boundingBox();
        expect(box?.height ?? 0).toBeGreaterThanOrEqual(24);
      }

      const remaining = budgets.getByText(/Remaining R 4 000\.00 so far/).first();
      await expect(remaining).toBeVisible();
      const ratio = await remaining.evaluate((node) => {
        const parse = (value: string) => {
          const match = /^rgba?\((\d+), (\d+), (\d+)/.exec(value);
          if (!match) throw new Error(`unexpected color ${value}`);
          return match.slice(1, 4).map(Number);
        };
        const luminance = (channels: number[]) => {
          const [r, g, b] = channels
            .map((channel) => channel / 255)
            .map((channel) =>
              channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4,
            );
          return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        };
        let background = "rgba(0, 0, 0, 0)";
        for (let ancestor: Element | null = node; ancestor; ancestor = ancestor.parentElement) {
          background = getComputedStyle(ancestor).backgroundColor;
          if (background !== "rgba(0, 0, 0, 0)") break;
        }
        const foreground = luminance(parse(getComputedStyle(node).color));
        const backdrop = luminance(parse(background));
        return (Math.max(foreground, backdrop) + 0.05) / (Math.min(foreground, backdrop) + 0.05);
      });
      expect(ratio).toBeGreaterThanOrEqual(4.5);

      expect(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      ).toBe(true);

      await page.evaluate(() => {
        document.documentElement.style.fontSize = "200%";
      });
      expect(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      ).toBe(true);
    });
  }
}

test("keyboard, error focus, dark theme and forced colors keep the editor usable", async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 900 });
  await login(page);
  await page.goto("/budgets");

  const budgets = page.getByRole("region", { name: "Budgets" });
  const toggle = page.locator("#budget-plan-editor-toggle");
  await toggle.focus();
  await page.keyboard.press("Enter");
  await expect(toggle).toHaveAttribute("aria-expanded", "true");

  const amount = budgets.getByLabel("Planned amount for Household essentials and groceries");
  await amount.focus();
  await page.keyboard.press("ControlOrMeta+a");
  await page.keyboard.type("12.345");
  await budgets.getByRole("button", { name: "Save changed amounts" }).focus();
  await page.keyboard.press("Enter");
  const alert = budgets.getByRole("alert");
  await expect(alert).toContainText(/at most two decimals/);
  await expect(alert).toBeFocused();

  await page.emulateMedia({ colorScheme: "dark", forcedColors: "active" });
  await expect(amount).toBeVisible();
  await expect(budgets.getByRole("heading", { name: "Standing plan" })).toBeVisible();

  const overflow = await page.evaluate(
    () => document.documentElement.scrollWidth - window.innerWidth,
  );
  expect(overflow).toBeLessThanOrEqual(1);
});
