import { expect, test, type Page } from "@playwright/test";

import { ids } from "./fixture-backend";

async function scenario(page: Page) {
  await page.request.post("http://127.0.0.1:3211/__scenario", { data: { scenario: "ready" } });
}

async function login(page: Page) {
  await scenario(page);
  await page.goto("/login");
  await page.getByLabel("Email", { exact: true }).fill("synthetic@example.test");
  await page.getByLabel("Password", { exact: true }).fill("Synthetic-only-password1!");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);
}

async function openEditor(page: Page) {
  await page.goto("/settings");
  await page.getByRole("tab", { name: "Categories" }).click();
  await page.getByRole("button", { name: "Edit Household essentials and groceries" }).click();

  return page.locator(`[id="category-editor-${ids.category}"]`);
}

test("category kind change previews and announces the removed plan amount", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page);
  const editor = await openEditor(page);

  await editor.getByLabel("Kind for Household essentials and groceries").selectOption("Income");
  await expect(editor.getByText(/current planned amount is/)).toBeVisible();
  await expect(editor.getByText(/R 5 000\.00/)).toBeVisible();

  await editor.getByLabel("I understand and want to change the kind.").check();
  await editor.getByRole("button", { name: "Save category" }).click();

  await expect(page.getByText(/R 5 000\.00 planned amount removed/)).toBeVisible();
  await expect(page.getByText(/Category updated/)).toBeVisible();
});

test("category delete previews and announces the removed plan amount", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await login(page);
  const editor = await openEditor(page);

  await editor.getByText("Delete category", { exact: true }).click();
  await expect(editor.getByText(/current planned amount is/)).toBeVisible();
  await expect(editor.getByText(/R 5 000\.00/)).toBeVisible();

  await editor.getByRole("button", { name: "Confirm delete category" }).click();

  await expect(page.getByText(/R 5 000\.00 planned amount removed/)).toBeVisible();
  await expect(page.getByText("No categories yet.")).toBeVisible();
});
