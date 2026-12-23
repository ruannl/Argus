import { expect, test, type Page } from "@playwright/test";

function required(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`${name} is required for operational-health fault checks`);
  return value;
}

async function control<T>(pathname: string, body: unknown): Promise<T> {
  const controlURL = required("ARGUS_OH_E2E_CONTROL_URL");
  const controlToken = required("ARGUS_OH_E2E_CONTROL_TOKEN");
  const response = await fetch(`${controlURL}${pathname}`, {
    method: "POST",
    headers: { authorization: `Bearer ${controlToken}`, "content-type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    throw new Error(`control ${pathname} failed with ${response.status}`);
  }
  return (await response.json()) as T;
}

async function signIn(page: Page, origin: string): Promise<void> {
  await page.goto(`${origin}/login`);
  await page.waitForLoadState("networkidle");
  await page.getByLabel("Email", { exact: true }).fill(required("ARGUS_OH_E2E_ADMIN_EMAIL"));
  await page.getByLabel("Password", { exact: true }).fill(required("ARGUS_OH_E2E_ADMIN_PASSWORD"));
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await page.waitForURL(/\/(?:home|admin)$/, { timeout: 30_000 });
  await page.waitForLoadState("networkidle");
}

test("[fault] live render failure, unattributed diagnostic, commit transport loss and retry", async ({
  page,
}) => {
  test.setTimeout(240_000);
  const origin = new URL(required("ARGUS_OH_E2E_FAULT_URL")).origin;
  const reviewPath = required("ARGUS_OH_E2E_FAULT_REVIEW_PATH");
  await signIn(page, origin);

  // A render failure after the observed page code throws is retained by its
  // owning operation and produces a separate durationless framework diagnostic.
  await control("/fault/arm", {
    mode: "malformed-success",
    method: "GET",
    path: "/v1/finance/salary-cycles",
    status: 200,
    body: "null",
    oneShot: true,
  });
  await page.goto(`${origin}/home/cycles`, { waitUntil: "domcontentloaded" }).catch(() => null);

  // A child render error after the owning page operation has already closed
  // produces an unattributed durationless diagnostic, not a second sample.
  await control("/fault/arm", {
    mode: "malformed-success",
    method: "GET",
    path: "/v1/finance/accounts",
    status: 200,
    body: "{}",
    oneShot: true,
  });
  await page.goto(`${origin}/imports`, { waitUntil: "domcontentloaded" }).catch(() => null);

  // Commit reaches the backend and commits, but the response is lost. The
  // recovery check retries the exact saved tuple and receives the replay.
  await control("/fault/arm", { mode: "passthrough" });
  await page.goto(`${origin}${reviewPath}`, { waitUntil: "domcontentloaded" });
  const commit = page.getByRole("button", { name: "Commit import", exact: true });
  await expect(commit).toBeEnabled({ timeout: 30_000 });
  await control("/fault/arm", {
    mode: "drop-response-after-forward",
    method: "POST",
    pathSuffix: "/commit",
    oneShot: true,
  });
  await commit.click();
  await expect(
    page.getByText("The commit result could not be confirmed", { exact: false }),
  ).toBeVisible({
    timeout: 30_000,
  });
  const checkEarlier = page.getByRole("button", { name: "Check earlier commit", exact: true });
  await expect(checkEarlier).toBeEnabled({ timeout: 30_000 });
  await checkEarlier.click();
  await page.waitForURL(
    /\/imports\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,
    {
      timeout: 30_000,
    },
  );

  // A call dropped before it reaches the backend has a frontend call failure
  // reference and no backend observation for that reference.
  await control("/fault/arm", {
    mode: "drop-before-forward",
    method: "GET",
    path: "/v1/finance/imports",
  });
  await page.goto(`${origin}/imports`, { waitUntil: "domcontentloaded" });
});
