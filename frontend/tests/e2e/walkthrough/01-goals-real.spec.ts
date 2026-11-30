import { mkdir, writeFile } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";

const STATE_FILE = "/home/ruann/.local/share/herdr-workbench/tmp/opencode/walkthrough-state.json";
const EVIDENCE = "../docs/evidence/thread-13";

async function signIn(page: Page) {
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("user@example.test");
  await page.getByLabel("Password", { exact: true }).fill("walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home$/);
}

async function createGoal(
  page: Page,
  idea: string,
  name: string,
  target: string,
  setAside: string,
  paid?: string,
) {
  await page.getByRole("button", { name: idea }).click();
  await page.getByLabel("Goal name", { exact: true }).fill(name);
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
  if (source) await form.getByLabel("Paid from").selectOption(source);
  if (retained) await form.getByLabel("Refund kept for this goal?").selectOption(retained);
  await form.getByRole("button", { name: "Record movement" }).click();
}

test("real stack records ledger movements, refuses a stale append and keeps reports independent", async ({
  page,
  context,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await signIn(page);
  await page.goto("/home?mode=calendar&preset=month_to_date");
  await expect(page.getByText("R 12.34").first()).toBeVisible();

  await page.goto("/goals");
  await createGoal(page, "Emergency buffer", "Canary walkthrough goal", "10000", "3000");
  await openGoal(page, "Canary walkthrough goal");

  await addMovement(page, "contribution", "2000");
  await expect(page.getByText("R 5 000.00").first()).toBeVisible();
  await addMovement(page, "withdrawal", "500");
  await expect(page.getByText("R 4 500.00").first()).toBeVisible();
  await expect(page.getByText(/contribution R 2 000.00/)).toBeVisible();
  await expect(page.getByText(/withdrawal R 500.00/)).toBeVisible();

  // A second tab opens the same revision, then loses a movement append race.
  const staleTab = await context.newPage();
  await staleTab.goto(
    `/goals/${await page.evaluate(() => window.location.pathname.split("/").pop())}`,
  );
  const staleForm = staleTab.locator("form").filter({ hasText: "Add a movement" });
  const contributionRow = page.getByRole("listitem").filter({ hasText: "contribution R 2 000.00" });
  await contributionRow.getByRole("button", { name: "Reverse this movement" }).click();
  await page.getByRole("button", { name: "Confirm reversal" }).click();
  await expect(contributionRow.getByText("Already reversed")).toBeVisible();
  await expect(page.getByText("R 2 500.00").first()).toBeVisible();
  await staleForm.getByLabel("Movement type").selectOption("contribution");
  await staleForm.getByLabel("Amount").fill("100");
  await staleForm.getByRole("button", { name: "Record movement" }).click();
  await expect(staleTab.getByText(/This goal changed since you opened it/)).toBeVisible();
  await staleTab.close();

  await page.getByRole("button", { name: "Archive goal" }).click();
  await page.getByRole("button", { name: "Restore to edit" }).click();
  await expect(page.getByText(/were not reconfirmed/)).toBeVisible();

  await page.getByRole("link", { name: "Back to goals" }).click();
  await createGoal(page, "Holiday", "Walkthrough holiday", "10000", "6000", "4000");
  await openGoal(page, "Walkthrough holiday");
  await addMovement(page, "paid_cost", "1000", "reserve");
  await expect(page.getByText("R 5 000.00").first()).toBeVisible();
  await addMovement(page, "refund", "1000", undefined, "true");
  await expect(page.getByText("R 6 000.00").first()).toBeVisible();
  await expect(page.getByText(/Target reached/)).toBeVisible();
  await addMovement(page, "refund", "500", undefined, "false");
  await expect(page.getByText("R 3 500.00").first()).toBeVisible();
  await expect(page.getByText("R 9 500.00").first()).toBeVisible();
  await expect(page.getByText(/Target not yet reached/)).toBeVisible();

  await page.goto("/home?mode=calendar&preset=month_to_date");
  await expect(page.getByText("R 12.34").first()).toBeVisible();

  await page.goto("/goals");
  for (const storage of [
    await page.evaluate(() => JSON.stringify({ ...localStorage })),
    await page.evaluate(() => JSON.stringify({ ...sessionStorage })),
  ]) {
    expect(storage).not.toContain("Canary walkthrough");
    expect(storage).not.toContain("4500");
  }
  expect(page.url()).not.toContain("Canary");

  await page.screenshot({ path: `${EVIDENCE}/walkthrough-desktop.png`, fullPage: true });
  await page.setViewportSize({ width: 375, height: 900 });
  await page.reload();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
  await page.screenshot({ path: `${EVIDENCE}/walkthrough-mobile.png`, fullPage: true });

  await mkdir("/home/ruann/.local/share/herdr-workbench/tmp/opencode", { recursive: true });
  await writeFile(
    STATE_FILE,
    JSON.stringify({
      name: "Canary walkthrough goal",
      target: "R 10 000.00",
      remaining: "R 7 500.00",
    }),
  );
});
