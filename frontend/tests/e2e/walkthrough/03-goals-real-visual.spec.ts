import { expect, test } from "@playwright/test";

const EVIDENCE = "../docs/evidence/thread-13";

test("real goals workspace remains readable in dark theme at narrow and wide widths", async ({
  page,
}) => {
  await page.addInitScript(() => localStorage.setItem("argus-theme", "dark"));
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("user@example.test");
  await page.getByLabel("Password", { exact: true }).fill("walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home$/);
  await page.goto("/goals");

  for (const width of [320, 1280]) {
    await page.setViewportSize({ width, height: 900 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
    await expect(page.getByRole("heading", { name: "Savings goals" })).toBeVisible();
    await expect(page.getByText("Zargus records your statements.")).toBeVisible();
    await page.screenshot({
      path: `${EVIDENCE}/walkthrough-dark-${width}.png`,
      fullPage: true,
    });
  }
});
