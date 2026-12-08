import { expect, test, type Page } from "@playwright/test";

import { PRODUCT_TOKEN } from "@/lib/brand";

const SECRET_HEADER = `X-${PRODUCT_TOKEN}-Application-Secret`;
const SESSION_HEADER = `X-${PRODUCT_TOKEN}-Session`;

async function scenario(page: Page, name: string) {
  await page.request.post("http://127.0.0.1:3211/__scenario", { data: { scenario: name } });
}

async function signIn(
  page: Page,
  theme = "light",
  destination: RegExp = /\/home$/,
  alreadyAtLogin = false,
) {
  await page.context().clearCookies();
  await page.addInitScript((value) => localStorage.setItem("argus-theme", value), theme);
  if (!alreadyAtLogin) {
    await page.goto("/login");
  }
  await page.getByLabel("Email", { exact: true }).fill("synthetic@example.test");
  await page.getByLabel("Password", { exact: true }).fill("Synthetic-only-password1!");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(destination);
}

async function login(page: Page, theme = "light") {
  await scenario(page, "ready");
  await signIn(page, theme);
}

async function createGoal(
  page: Page,
  idea: string,
  target: string,
  setAside: string,
  paid?: string,
) {
  await page.getByRole("button", { name: idea }).click();
  await page.getByLabel("Target amount (ZAR)", { exact: true }).fill(target);
  await page.getByLabel("Opening money still set aside", { exact: true }).fill(setAside);
  if (paid !== undefined) {
    await page.getByLabel("Opening costs already paid from outside", { exact: true }).fill(paid);
  }
  await page.getByRole("button", { name: "Create goal" }).click();
}

async function openGoal(page: Page, name: string) {
  const card = page.getByRole("article").filter({ hasText: name });
  await card.getByRole("link", { name: "Open goal and movements" }).click();
  await expect(page).toHaveURL(/\/goals\/[0-9a-f-]{36}$/);
  await expect(page.getByRole("heading", { name, level: 2 })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Movements" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Add a movement" })).toBeVisible();
}

async function addMovement(
  page: Page,
  kind: string,
  amount: string,
  source?: "reserve" | "outside",
  retained?: "true" | "false",
) {
  const form = page.locator("form").filter({ hasText: "Add a movement" });
  await form.getByLabel("Movement type").selectOption(kind);
  await form.getByLabel("Amount").fill(amount);
  if (source) {
    await form.getByLabel("Paid from").selectOption(source);
  }
  if (retained) {
    await form.getByLabel("Refund kept for this goal?").selectOption(retained);
  }
  await form.getByRole("button", { name: "Record movement" }).click();
}

test("goal ledger records both meanings, contributions, withdrawals, payments, refunds and reversals", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await login(page, "light");
  await page.goto("/goals");

  await createGoal(page, "Emergency buffer", "10000", "3000");
  await expect(page.getByRole("heading", { name: "Emergency buffer" })).toBeVisible();
  await openGoal(page, "Emergency buffer");
  await expect(page.getByText("R 3 000.00").first()).toBeVisible();

  await addMovement(page, "contribution", "2000");
  await expect(page.getByText("R 5 000.00").first()).toBeVisible();
  await addMovement(page, "withdrawal", "500");
  await expect(page.getByText("R 4 500.00").first()).toBeVisible();
  await expect(page.getByText(/contribution R 2 000.00/)).toBeVisible();
  await expect(page.getByText(/withdrawal R 500.00/)).toBeVisible();

  await page.getByRole("button", { name: "Reverse this movement" }).first().click();
  await page.getByRole("button", { name: "Confirm reversal" }).click();
  await expect(page.getByText("Already reversed")).toBeVisible();

  await page.getByRole("button", { name: "Archive goal" }).click();
  await expect(page.getByText(/Restore before editing/)).toBeVisible();
  await page.getByRole("button", { name: "Restore to edit" }).click();
  await expect(page.getByText(/were not reconfirmed/)).toBeVisible();

  await page.getByRole("link", { name: "Back to goals" }).click();
  await createGoal(page, "Holiday", "10000", "6000", "4000");
  await openGoal(page, "Holiday");
  await addMovement(page, "paid_cost", "1000", "reserve");
  await expect(page.getByText("R 5 000.00").first()).toBeVisible();
  await addMovement(page, "refund", "1000", undefined, "true");
  await expect(page.getByText("R 6 000.00").first()).toBeVisible();
  await expect(page.getByText(/Target reached/)).toBeVisible();
});

test("an uncertain create keeps one reference and retrieves the stored goal", async ({ page }) => {
  await scenario(page, "goal-unknown");
  await signIn(page, "light");
  await page.goto("/goals");

  await createGoal(page, "Planned purchase", "5000", "1500");
  await expect(page.getByRole("heading", { name: "The save outcome is uncertain" })).toBeVisible();
  await expect(page).toHaveURL(/\/goals\?recover=[0-9a-f-]{36}$/);

  await page.getByRole("button", { name: "Retrieve stored values" }).click();
  await expect(page.getByRole("heading", { name: "Stored values now" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Planned purchase" })).toBeVisible();
});

test("a missing session returns to the same validated goal reference after sign-in", async ({
  page,
}) => {
  await login(page, "light");
  const id = "99999999-9999-4999-8999-999999999999";
  const response = await page.request.post("http://127.0.0.1:3211/v1/finance/goals", {
    headers: {
      [SECRET_HEADER]: "synthetic-only-application-placeholder",
      [SESSION_HEADER]: "synthetic-only-session",
    },
    data: {
      id,
      goal_kind: "reserve",
      name: "Recovery goal",
      target_amount: "5000.00",
      target_date: null,
      opening: { set_aside_amount: "1000.00", paid_amount: "0.00", occurred_on: "2026-01-01" },
    },
  });
  expect(response.status()).toBe(201);

  await page.context().clearCookies();
  await page.goto(`/goals?recover=${id}`);
  await expect(page).toHaveURL(new RegExp(`/login\\?returnTo=%2Fgoals%3Frecover%3D${id}$`));

  await signIn(page, "light", new RegExp(`/goals\\?recover=${id}$`), true);
  await expect(page.getByRole("heading", { name: "Stored values now" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Recovery goal" })).toBeVisible();

  await page.goto("/goals?recover=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
  await expect(page.getByText(/No goal is currently visible at this reference/)).toBeVisible();
});

test("goal forms stay keyboard-operable and fit narrow screens in both themes", async ({
  page,
}) => {
  for (const theme of ["light", "dark"]) {
    for (const width of [320, 375, 1280]) {
      await page.setViewportSize({ width, height: 900 });
      await login(page, theme);
      await page.emulateMedia({ forcedColors: "active" });
      await page.goto("/goals");
      expect(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      ).toBe(true);

      await page.getByRole("button", { name: "Create goal" }).click();
      const summary = page.getByRole("alert").first();
      await expect(summary).toBeFocused();
      await page.getByRole("link", { name: /Enter an amount/ }).click();
      await expect(page.getByLabel("Target amount (ZAR)")).toBeFocused();
      await page.emulateMedia({ forcedColors: "none" });
    }
  }
});

test("selected goal-list links keep readable contrast and a current rule on hover", async ({
  page,
}) => {
  for (const theme of ["light", "dark"]) {
    await page.setViewportSize({ width: 1280, height: 900 });
    await login(page, theme);

    for (const [route, label] of [
      ["/goals", "Active goals"],
      ["/goals?status=archived", "Archived goals"],
    ] as const) {
      await page.goto(route);
      const current = page
        .getByRole("navigation", { name: "Goal lists" })
        .getByRole("link", { name: label, exact: true });
      await expect(current).toHaveAttribute("aria-current", "page");
      await current.hover();

      const hoverStyle = await current.evaluate((element) => {
        const style = getComputedStyle(element);
        const luminance = (color: string) =>
          (color.match(/\d+(?:\.\d+)?/g) ?? [])
            .slice(0, 3)
            .map(Number)
            .map((channel) => channel / 255)
            .map((channel) =>
              channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4,
            )
            .reduce((sum, channel, index) => sum + channel * [0.2126, 0.7152, 0.0722][index], 0);
        const [lighter, darker] = [luminance(style.color), luminance(style.backgroundColor)].sort(
          (a, b) => b - a,
        );
        return {
          contrast: (lighter + 0.05) / (darker + 0.05),
          boxShadow: style.boxShadow,
          textDecoration: style.textDecorationLine,
        };
      });

      expect(hoverStyle.contrast).toBeGreaterThanOrEqual(4.5);
      expect(hoverStyle.textDecoration).toContain("underline");
      expect(hoverStyle.boxShadow).not.toBe("none");
    }
  }
});
