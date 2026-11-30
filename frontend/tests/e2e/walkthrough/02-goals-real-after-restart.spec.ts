import { readFile } from "node:fs/promises";
import { expect, test } from "@playwright/test";

const STATE_FILE = "/home/ruann/.local/share/herdr-workbench/tmp/opencode/walkthrough-state.json";

// The backend is stopped and restarted by the operator-run walkthrough process
// between spec 01 and this spec. This spec starts no service; it verifies the
// persisted goal, timeline and reversal after that external restart.
test("persisted goals are readable after the external backend restart", async ({ page }) => {
  const state = JSON.parse(await readFile(STATE_FILE, "utf8")) as {
    name: string;
    target: string;
    remaining: string;
  };

  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("user@example.test");
  await page.getByLabel("Password", { exact: true }).fill("walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home$/);

  await page.goto("/goals");
  const card = page.getByRole("article").filter({ hasText: state.name });
  await expect(page.getByRole("heading", { name: state.name })).toBeVisible();
  await expect(card).toContainText(state.target);
  await expect(card).toContainText(state.remaining);

  await card.getByRole("link", { name: "Open goal and movements" }).click();
  await expect(page).toHaveURL(/\/goals\/[0-9a-f-]{36}$/);
  await expect(page.getByRole("heading", { name: "Movements" })).toBeVisible();
  await expect(page.getByText(/Reverses /)).toBeVisible();
});
