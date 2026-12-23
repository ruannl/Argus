import { expect, test, type Page } from "@playwright/test";
import { writeFile } from "node:fs/promises";
import path from "node:path";

/**
 * Thread #31 Phase 4: real-stack commit recovery and rollback evidence.
 *
 * 1. Hold the first commit's server-action response after the backend has
 *    committed, reload, and recover with the exact tuple.
 * 2. Delete the committed import, repeat the same tuple (deleted receipt), and
 *    send a different tuple to prove the deleted response does not identify
 *    the exact attempt.
 * 3. Archive a selected category before commit and prove the real backend
 *    refusal leaves no statement, transactions or receipt.
 */
test.setTimeout(900_000);

const ROOT = path.resolve(process.cwd(), "..");
type RecoveryConfig = {
  run: string;
  backend: string;
  origin: string;
  token: string;
  categories: { travel: { id: string; display_name: string } };
};

type FixtureCase = {
  case_key: string;
  review_id: string;
  review_version: number;
  review_hash: string;
  targets: { description: string; category_id: string; category_name: string }[];
};

async function signIn(page: Page, expected: RegExp = /\/home/) {
  if (new URL(page.url()).pathname !== "/login") {
    await page.goto("/login");
  }
  await page
    .getByLabel("Email", { exact: true })
    .fill(process.env.T31_EMAIL ?? "user@example.test");
  await page
    .getByLabel("Password", { exact: true })
    .fill(process.env.T31_PASSWORD ?? "walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(expected);
}

function reviewCategorySelect(page: Page, description: string) {
  return page
    .getByRole("row")
    .filter({ hasText: description })
    .filter({ has: page.locator('select[aria-label^="Category for row"]') })
    .locator('select[aria-label^="Category for row"]');
}

test.beforeAll(() => {
  const backendUrl = process.env.T31_BACKEND_URL;
  const frontendOrigin = process.env.T31_FRONTEND_ORIGIN;
  if (backendUrl !== "http://127.0.0.1:3101" || frontendOrigin !== "http://127.0.0.1:3100") {
    throw new Error(
      "Phase 4 recovery must run against the isolated backend 127.0.0.1:3101 and frontend 127.0.0.1:3100",
    );
  }
  if (process.env.T31_WALKTHROUGH_ISOLATED !== "1") {
    throw new Error("Phase 4 recovery requires T31_WALKTHROUGH_ISOLATED=1");
  }
});

test("commit recovery distinguishes a lost reply, a deleted receipt and a rollback", async ({
  page,
}) => {
  const browserOrigin = test.info().project.use.baseURL ?? "";
  if (!/^http:\/\/(localhost|127\.0\.0\.1):3100$/.test(browserOrigin)) {
    throw new Error(
      `Phase 4 recovery must use the isolated frontend at :3100, not ${browserOrigin}`,
    );
  }

  const setup = await import("./06-import-classification-fixture.mjs");
  const config = (await setup.createFixtureSession(process.env)) as unknown as RecoveryConfig;
  const evidence: Record<string, unknown> = {
    run_id: config.run,
    lost_reply: null,
    deleted_receipt: null,
    rollback: null,
    limits: [
      "The browser fault is a held server-action response after the real backend commit; the reload aborts that held response.",
      "The rollback case is a real archived-category refusal, not the test-only precommit fault injector.",
      "No production process, normal development stack or development database was used.",
    ],
  };

  try {
    await page.setViewportSize({ width: 1280, height: 900 });
    await signIn(page);

    // 1. Reload while the first commit response is held after the durable commit.
    const lostFixture = (await setup.prepareCase(config, {
      task: "accept_suggestion",
      scenario: "first_import",
      caseKey: "R1F",
      label: "recovery lost reply",
      priorIndex: 0,
    })) as unknown as FixtureCase;
    await page.goto(`/imports/review/${lostFixture.review_id}`);
    const commitKey = `argus.import-review.commit.${lostFixture.review_id}`;

    let releaseReply!: () => void;
    const replyGate = new Promise<void>((resolve) => {
      releaseReply = resolve;
    });
    let fetchedReply!: () => void;
    const replyFetched = new Promise<void>((resolve) => {
      fetchedReply = resolve;
    });
    let held = false;
    const actionPattern = `**/imports/review/${lostFixture.review_id}*`;
    await page.route(actionPattern, async (route) => {
      const request = route.request();
      const headers = request.headers();
      const isAction =
        request.method() === "POST" &&
        (headers["next-action"] !== undefined || headers["Next-Action"] !== undefined);
      if (held || !isAction) {
        await route.continue();
        return;
      }
      held = true;
      const response = await route.fetch();
      fetchedReply();
      await replyGate;
      try {
        await route.fulfill({ response });
      } catch {
        // The page reload aborted the held response.
      }
    });

    const commitClick = page
      .getByRole("button", { name: "Commit import", exact: true })
      .click()
      .catch(() => undefined);
    await replyFetched;
    const opaqueToken = await page.evaluate((key) => window.sessionStorage.getItem(key), commitKey);
    expect(opaqueToken).not.toBeNull();

    await page.reload();
    releaseReply();
    await commitClick;
    await page.unroute(actionPattern);

    // R31-07: a real same-tab access lapse. Clear the Next session cookie, let
    // the proxy redirect to the login page with the review return path, sign
    // back in, and check that the frozen tuple survived the round trip.
    await page.context().clearCookies();
    await page.goto(`/imports/review/${lostFixture.review_id}`);
    await expect(page).toHaveURL(/\/login\?returnTo=/);
    const loginUrl = new URL(page.url());
    const returnTo = loginUrl.searchParams.get("returnTo");
    expect(returnTo).toContain(`/imports/review/${lostFixture.review_id}`);
    await signIn(page, new RegExp(`/imports/review/${lostFixture.review_id}`));
    expect(await page.evaluate((key) => window.sessionStorage.getItem(key), commitKey)).toBe(
      opaqueToken,
    );

    await expect(page.getByRole("heading", { name: "Check the earlier import" })).toBeVisible();
    await page.getByRole("button", { name: "Check earlier commit" }).click();
    await expect(page).toHaveURL(/\/imports\/[0-9a-f-]{36}/);
    const statementMatch = page.url().match(/\/imports\/([0-9a-f-]{36})/);
    if (!statementMatch) throw new Error("statement id not found after recovery");
    const statementId = statementMatch[1];
    const recoveredDetail = (await setup.getStatement(config, statementId)) as {
      statement: { total_rows: number; imported_count: number };
    };
    expect(recoveredDetail.statement.total_rows).toBe(8);
    expect(recoveredDetail.statement.imported_count).toBe(8);
    evidence.lost_reply = {
      review_id: lostFixture.review_id,
      statement_id: statementId,
      statement_total_rows_before_delete: recoveredDetail.statement.total_rows,
      statement_imported_count_before_delete: recoveredDetail.statement.imported_count,
      opaque_tuple_present_while_reply_held: true,
      recovered_after_reload: true,
      real_sign_in_after_access_lapse: true,
      sign_in_return_to: returnTo,
    };

    // 2. A deleted receipt is terminal and does not identify the exact tuple.
    await setup.deleteStatement(config, statementId);
    await page.evaluate(
      ([key, value]) => window.sessionStorage.setItem(key, value),
      [commitKey, opaqueToken as string],
    );
    await page.goto(`/imports/review/${lostFixture.review_id}`);
    await expect(page.getByRole("heading", { name: "Check the earlier import" })).toBeVisible();
    await page.getByRole("button", { name: "Check earlier commit" }).click();
    await expect(page.getByText(/committed and then deleted/)).toBeVisible();
    expect(page.url()).not.toContain(`/imports/${statementId}`);
    expect(await page.evaluate((key) => window.sessionStorage.getItem(key), commitKey)).toBeNull();

    const differentTuple = await setup.commitTupleRequest(
      config,
      lostFixture.review_id,
      lostFixture.review_version + 1,
      "different-hash",
    );
    evidence.deleted_receipt = {
      review_id: lostFixture.review_id,
      deleted_statement_id: statementId,
      same_attempt_browser: "import_deleted",
      different_tuple_status: differentTuple.status,
      different_tuple_error: (differentTuple.body as { error?: string } | null)?.error ?? null,
    };
    expect(differentTuple.status).toBe(410);
    expect((differentTuple.body as { error?: string } | null)?.error).toBe("import_deleted");

    // 3. A real archived-category refusal leaves no durable import. The
    // category belongs to this run so an interrupted restore cannot archive a
    // category another case or a developer is using.
    const rollbackFixture = (await setup.prepareCase(config, {
      task: "accept_suggestion",
      scenario: "first_import",
      caseKey: "F1F",
      label: "recovery rollback",
      priorIndex: 0,
    })) as unknown as FixtureCase;
    const rollbackCategory = (await setup.createCategory(
      config,
      `T31 ROLLBACK ${String(config.run)
        .slice(0, 8)
        .toUpperCase()
        .replace(/[^A-Z0-9]/g, "")}`,
      "Expense",
    )) as unknown as { id: string; display_name: string };
    await page.goto(`/imports/review/${rollbackFixture.review_id}`);
    const targetSelect = reviewCategorySelect(page, rollbackFixture.targets[0].description);
    await targetSelect.selectOption(rollbackCategory.id);
    await expect(targetSelect).toHaveValue(rollbackCategory.id);

    await setup.setCategoryArchived(config, rollbackCategory.id, true);
    try {
      await page.getByRole("button", { name: "Commit import", exact: true }).click();
      await expect(page.getByText(/deleted, archived, or is not selectable/)).toBeVisible();
      expect(page.url()).toContain(`/imports/review/${rollbackFixture.review_id}`);
      expect(
        await page.evaluate(
          (key) => window.sessionStorage.getItem(key),
          `argus.import-review.commit.${rollbackFixture.review_id}`,
        ),
      ).toBeNull();
      await expect(page.getByRole("heading", { name: "Check the earlier import" })).toHaveCount(0);
      evidence.rollback = {
        review_id: rollbackFixture.review_id,
        target_category: rollbackCategory.display_name,
        screen: "category_unavailable",
        routed_to_statement: false,
      };
    } finally {
      await setup.setCategoryArchived(config, rollbackCategory.id, false);
    }

    await writeFile(
      path.join(ROOT, "docs/evidence/thread-31/recovery-manifest.json"),
      JSON.stringify(evidence, null, 2) + "\n",
      "utf8",
    );
  } finally {
    await setup.abandonOwnedReviews(config);
  }
});
