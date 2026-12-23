import { expect, test, type Locator, type Page } from "@playwright/test";
import { readFileSync } from "node:fs";
import path from "node:path";

/**
 * Thread #31 Phase 4: proposed-workflow comparison on the isolated real stack.
 *
 * The six measured cases use the Phase 3 review controls:
 * - accept a named suggestion with one control,
 * - select explicit rows across pages and assign one category,
 * - use the persistent quick chooser for two adjacent different categories.
 *
 * A seventh, non-measured case crosses pagination, reverse date sort and a
 * filter to prove the selected UUIDs and the committed outcome survive view
 * changes. The comparison against the Phase 1 current-workflow ledgers is
 * written into proposed-manifest.json; a tie or loss is recorded there rather
 * than averaged away.
 */
test.setTimeout(1_800_000);

const ROOT = path.resolve(process.cwd(), "..");
const BASELINE_MANIFEST = path.join(ROOT, "docs/evidence/thread-31/fixture-manifest.json");
const PROPOSED_DEFAULT = "docs/evidence/thread-31/proposed-manifest.json";

const requestedManifest = path.resolve(ROOT, process.env.T31_MANIFEST ?? PROPOSED_DEFAULT);
if (requestedManifest === path.resolve(ROOT, "docs/evidence/thread-31/fixture-manifest.json")) {
  throw new Error("Phase 4 must not overwrite the Phase 1 baseline manifest");
}
process.env.T31_MANIFEST = path.relative(ROOT, requestedManifest);

type Bucket = "category" | "navigation" | "commit" | "verification";

type Ledger = {
  case_key: string;
  task: string;
  scenario: string;
  review_id: string;
  category: number;
  navigation: number;
  commit: number;
  verification: number;
  classification_total: number;
  steps: { bucket: Bucket; action: string; detail: string }[];
};

type FinalFact = {
  description: string;
  role: "target" | "untouched" | "no_evidence";
  category: string;
  confirmed: boolean;
  unconfirmed: boolean;
};

type FixtureCase = {
  case_key: string;
  task: string;
  scenario: string;
  account_id: string;
  account_display_name: string;
  review_id: string;
  review_version: number;
  review_hash: string;
  total_rows: number;
  alias_display: string;
  descriptions: {
    alias: string;
    noEvidence: string;
    shared: string[];
    plain: string[];
    adjacent: string[];
  };
  alias_row: {
    description: string;
    suggested_category_id: string;
    suggested_tag_ids: string[];
    category_decided: boolean;
  };
  previous_imports: { id: string; source_type: string; start_date: string; end_date: string }[];
  prior_import: { statement_id: string; total_rows: number } | null;
  targets: { description: string; category_id: string; category_name: string }[];
  untouched: string[];
  no_evidence: string;
};

type CompletedCase = FixtureCase & {
  statement_id: string;
  final: FinalFact[];
  ledger: Ledger;
  full_row_verification: Record<string, unknown>;
};

const CASES = [
  {
    task: "accept_suggestion",
    scenario: "first_import",
    caseKey: "T1F",
    label: "accept suggestion first",
    priorIndex: 0,
  },
  {
    task: "accept_suggestion",
    scenario: "later_statement",
    caseKey: "T1L",
    label: "accept suggestion later",
    priorIndex: 0,
  },
  {
    task: "shared_category",
    scenario: "first_import",
    caseKey: "T2F",
    label: "shared category first",
    priorIndex: 1,
  },
  {
    task: "shared_category",
    scenario: "later_statement",
    caseKey: "T2L",
    label: "shared category later",
    priorIndex: 1,
  },
  {
    task: "adjacent_categories",
    scenario: "first_import",
    caseKey: "T3F",
    label: "adjacent categories first",
    priorIndex: 2,
  },
  {
    task: "adjacent_categories",
    scenario: "later_statement",
    caseKey: "T3L",
    label: "adjacent categories later",
    priorIndex: 2,
  },
] as const;

function add(ledger: Ledger, bucket: Bucket, action: string, detail: string) {
  ledger.steps.push({ bucket, action, detail });
  ledger[bucket] += 1;
  ledger.classification_total = ledger.category + ledger.navigation;
}

function escapeRegExp(value: string) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function reviewRow(page: Page, description: string): Locator {
  return page
    .getByRole("row")
    .filter({ hasText: description })
    .filter({ has: page.locator('select[aria-label^="Category for row"]') });
}

function transactionRow(page: Page, description: string): Locator {
  return page
    .getByRole("row")
    .filter({ hasText: description })
    .filter({ has: page.locator('td[data-label="Classification"]') });
}

async function readTransactionFact(
  page: Page,
  description: string,
  role: FinalFact["role"],
): Promise<FinalFact> {
  const row = transactionRow(page, description);
  await expect(row).toBeVisible();
  const classification = row.locator('td[data-label="Classification"]');
  const category = (await classification.innerText()).replace(/\s+/g, " ").trim();
  return {
    description,
    role,
    category,
    confirmed: (await classification.locator('[data-confirmed="true"]').count()) > 0,
    unconfirmed: (await classification.locator("button.category-confirm-button").count()) > 0,
  };
}

async function signIn(page: Page) {
  await page.goto("/login");
  await page
    .getByLabel("Email", { exact: true })
    .fill(process.env.T31_EMAIL ?? "user@example.test");
  await page
    .getByLabel("Password", { exact: true })
    .fill(process.env.T31_PASSWORD ?? "walkthrough-user-pass-7Qv2!mango");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page).toHaveURL(/\/home/);
}

async function openTransactionsFromStatement(page: Page, ledger: Ledger, bucket: Bucket) {
  const link = page.getByRole("link", {
    name: /Open this statement’s rows in the Transactions workspace/,
  });
  await expect(link).toBeVisible();
  await link.click();
  add(ledger, bucket, "open statement transactions", page.url());
  await expect(page).toHaveURL(/\/transactions\?/);
}

async function commitReview(page: Page, ledger: Ledger): Promise<string> {
  const commit = page.getByRole("button", { name: "Commit import", exact: true });
  await expect(commit).toBeEnabled();
  await commit.click();
  add(ledger, "commit", "commit import", "ordinary import commit, excluded from classification");
  await expect(page).toHaveURL(/\/imports\/[0-9a-f-]{36}/);
  const match = page.url().match(/\/imports\/([0-9a-f-]{36})/);
  if (!match) {
    throw new Error("statement id not found after commit");
  }
  await expect(page.getByText("Committing…")).toHaveCount(0);
  return match[1];
}

async function openReviewPageThree(page: Page, ledger: Ledger) {
  const pages = page.getByRole("navigation", { name: "Review pages" });
  const pageLink = pages.getByRole("link", { name: "3", exact: true });
  await expect(pageLink).toBeVisible();
  await pageLink.click();
  add(ledger, "navigation", "open review page 3", "target rows are on the third review page");
  await expect(page).toHaveURL(/page=3/);
}

async function verifyTargetRows(page: Page, fixture: FixtureCase): Promise<FinalFact[]> {
  const facts: FinalFact[] = [];
  for (const target of fixture.targets) {
    const fact = await readTransactionFact(page, target.description, "target");
    expect(fact.category).toContain(target.category_name);
    expect(fact.confirmed).toBe(true);
    facts.push(fact);
  }
  for (const description of fixture.untouched) {
    const fact = await readTransactionFact(page, description, "untouched");
    expect(fact.confirmed).toBe(false);
    facts.push(fact);
  }
  const noEvidence = await readTransactionFact(page, fixture.no_evidence, "no_evidence");
  expect(noEvidence.category).toContain("Uncategorised");
  expect(noEvidence.confirmed).toBe(false);
  facts.push(noEvidence);
  return facts;
}

async function runAcceptSuggestion(
  page: Page,
  fixture: FixtureCase,
  ledger: Ledger,
): Promise<{ statementId: string; facts: FinalFact[] }> {
  await page.goto(`/imports/review/${fixture.review_id}`);
  if (fixture.scenario === "later_statement") {
    await openReviewPageThree(page, ledger);
  }

  const target = fixture.targets[0];
  const row = reviewRow(page, target.description);
  await expect(row).toBeVisible();
  const accept = row.getByRole("button", { name: /^Accept / });
  await expect(accept).toBeVisible();
  await accept.click();
  add(ledger, "category", "accept suggested category", target.description);
  await expect(row.getByText("Saved for import")).toBeVisible();
  await expect(row.locator('select[aria-label^="Category for row"]')).toHaveValue(
    target.category_id,
  );

  const statementId = await commitReview(page, ledger);
  await openTransactionsFromStatement(page, ledger, "verification");
  return { statementId, facts: await verifyTargetRows(page, fixture) };
}

async function runSharedCategory(
  page: Page,
  fixture: FixtureCase,
  ledger: Ledger,
): Promise<{ statementId: string; facts: FinalFact[] }> {
  await page.goto(`/imports/review/${fixture.review_id}`);
  if (fixture.scenario === "later_statement") {
    await openReviewPageThree(page, ledger);
  }

  for (const target of fixture.targets) {
    const row = reviewRow(page, target.description);
    await expect(row).toBeVisible();
    await row.getByRole("checkbox", { name: /^Select row / }).check();
    add(ledger, "category", "select row for shared category", target.description);
  }

  const categoryName = fixture.targets[0].category_name;
  const assign = page.getByRole("button", {
    name: `Assign ${categoryName} to ${fixture.targets.length} selected rows`,
  });
  await expect(assign).toBeEnabled();
  await assign.click();
  add(ledger, "category", "choose shared category", categoryName);
  await expect(
    page.getByText(`Category saved for ${fixture.targets.length} selected rows.`),
  ).toBeVisible();
  for (const target of fixture.targets) {
    await expect(
      reviewRow(page, target.description).locator('select[aria-label^="Category for row"]'),
    ).toHaveValue(target.category_id);
  }

  const statementId = await commitReview(page, ledger);
  await openTransactionsFromStatement(page, ledger, "verification");
  return { statementId, facts: await verifyTargetRows(page, fixture) };
}

async function runAdjacentCategories(
  page: Page,
  fixture: FixtureCase,
  ledger: Ledger,
): Promise<{ statementId: string; facts: FinalFact[] }> {
  await page.goto(`/imports/review/${fixture.review_id}`);
  if (fixture.scenario === "later_statement") {
    await openReviewPageThree(page, ledger);
  }

  const [firstTarget, secondTarget] = fixture.targets;
  const firstRow = reviewRow(page, firstTarget.description);
  await expect(firstRow).toBeVisible();
  await firstRow.getByRole("button", { name: /^Choose category for row / }).click();
  add(ledger, "category", "open quick chooser", firstTarget.description);

  const firstAssign = page.getByRole("button", {
    name: new RegExp(`^Assign ${escapeRegExp(firstTarget.category_name)} to row \\d+$`),
  });
  await expect(firstAssign).toBeEnabled();
  await firstAssign.click();
  add(ledger, "category", "choose first adjacent category", firstTarget.category_name);
  await expect(firstRow.locator('select[aria-label^="Category for row"]')).toHaveValue(
    firstTarget.category_id,
  );

  const secondRow = reviewRow(page, secondTarget.description);
  await expect(
    page.getByText(new RegExp(`Row \\d+ — ${escapeRegExp(secondTarget.description)}`)),
  ).toBeVisible();
  const secondAssign = page.getByRole("button", {
    name: new RegExp(`^Assign ${escapeRegExp(secondTarget.category_name)} to row \\d+$`),
  });
  await expect(secondAssign).toBeEnabled();
  await secondAssign.click();
  add(ledger, "category", "choose second adjacent category", secondTarget.category_name);
  await expect(secondRow.locator('select[aria-label^="Category for row"]')).toHaveValue(
    secondTarget.category_id,
  );

  const statementId = await commitReview(page, ledger);
  await openTransactionsFromStatement(page, ledger, "verification");
  return { statementId, facts: await verifyTargetRows(page, fixture) };
}

async function runTraversalVerification(
  page: Page,
  fixture: FixtureCase,
): Promise<{ statementId: string; facts: FinalFact[]; ledger: Ledger }> {
  const ledger: Ledger = {
    case_key: fixture.case_key,
    task: fixture.task,
    scenario: fixture.scenario,
    review_id: fixture.review_id,
    category: 0,
    navigation: 0,
    commit: 0,
    verification: 0,
    classification_total: 0,
    steps: [],
  };

  await page.goto(`/imports/review/${fixture.review_id}`);
  const pages = page.getByRole("navigation", { name: "Review pages" });
  await pages.getByRole("link", { name: "3", exact: true }).click();
  add(ledger, "navigation", "open review page 3", "target rows are on the third review page");
  await expect(page).toHaveURL(/page=3/);

  for (const target of fixture.targets) {
    const row = reviewRow(page, target.description);
    await expect(row).toBeVisible();
    await row.getByRole("checkbox", { name: /^Select row / }).check();
    add(ledger, "category", "select row for traversal", target.description);
  }
  await expect(page.getByText(/3 of 200 rows selected/)).toBeVisible();

  // Leave the target page, reverse the date sort so the measured rows come
  // first, and prove the explicit UUID selection survives the view changes.
  await pages.getByRole("link", { name: "1", exact: true }).click();
  add(ledger, "navigation", "open review page 1", "leave the selected rows off-page");
  await expect(page).toHaveURL(/page=1/);
  await page.getByLabel("Sort by date").selectOption("desc");
  add(ledger, "navigation", "reverse date sort", "targets become visible on page one");
  await expect(page).toHaveURL(/sort_direction=desc/);
  for (const target of fixture.targets) {
    const row = reviewRow(page, target.description);
    await expect(row).toBeVisible();
    await expect(row.getByRole("checkbox", { name: /^Select row / })).toBeChecked();
  }
  await expect(page.getByText(/3 of 200 rows selected/)).toBeVisible();

  // Hide the measured rows with an existing filter, then bring them back.
  // A controlled filter checkbox navigates; click and wait for the URL rather
  // than asking Playwright to observe the pre-navigation checked state.
  await page.getByRole("checkbox", { name: /Possible duplicates only/ }).click();
  add(ledger, "navigation", "apply possible-duplicates filter", "hide every selected row");
  await expect(page).toHaveURL(/duplicates=possible/);
  await expect(page.getByText("No rows match this filter.")).toBeVisible();
  await expect(page.getByText(/3 of 200 rows selected/)).toBeVisible();
  await page.getByRole("checkbox", { name: /Possible duplicates only/ }).click();
  add(ledger, "navigation", "clear possible-duplicates filter", "return the selected rows");
  await expect(page).toHaveURL(/page=1/);
  await expect(page).not.toHaveURL(/duplicates=possible/);
  for (const target of fixture.targets) {
    const row = reviewRow(page, target.description);
    await expect(row).toBeVisible();
    await expect(row.getByRole("checkbox", { name: /^Select row / })).toBeChecked();
  }

  const categoryName = fixture.targets[0].category_name;
  const assign = page.getByRole("button", {
    name: `Assign ${categoryName} to ${fixture.targets.length} selected rows`,
  });
  await expect(assign).toBeEnabled();
  await assign.click();
  add(ledger, "category", "choose shared category after traversal", categoryName);
  await expect(
    page.getByText(`Category saved for ${fixture.targets.length} selected rows.`),
  ).toBeVisible();

  const commit = page.getByRole("button", { name: "Commit import", exact: true });
  await expect(commit).toBeEnabled();
  await commit.click();
  await expect(page).toHaveURL(/\/imports\/[0-9a-f-]{36}/);
  const match = page.url().match(/\/imports\/([0-9a-f-]{36})/);
  if (!match) {
    throw new Error("statement id not found after traversal commit");
  }
  const statementId = match[1];

  await openTransactionsFromStatement(page, ledger, "verification");
  return { statementId, facts: await verifyTargetRows(page, fixture), ledger };
}

function compareWithBaseline(completed: CompletedCase[]) {
  const baseline = JSON.parse(readFileSync(BASELINE_MANIFEST, "utf8")) as {
    run_id: string;
    cases: { case_key: string; ledger: Ledger }[];
  };
  const byKey = new Map(baseline.cases.map((item) => [item.case_key, item]));
  return {
    baseline_run_id: baseline.run_id,
    cases: completed.map((item) => {
      const base = byKey.get(item.case_key)?.ledger;
      return {
        case_key: item.case_key,
        task: item.task,
        scenario: item.scenario,
        baseline: base
          ? {
              category: base.category,
              navigation: base.navigation,
              total: base.classification_total,
            }
          : null,
        proposed: {
          category: item.ledger.category,
          navigation: item.ledger.navigation,
          total: item.ledger.classification_total,
        },
        strict_improvement:
          base !== undefined && item.ledger.classification_total < base.classification_total,
        delta:
          base === undefined ? null : base.classification_total - item.ledger.classification_total,
      };
    }),
  };
}

test.beforeAll(() => {
  const backendUrl = process.env.T31_BACKEND_URL;
  const frontendOrigin = process.env.T31_FRONTEND_ORIGIN;
  if (backendUrl !== "http://127.0.0.1:3101" || frontendOrigin !== "http://127.0.0.1:3100") {
    throw new Error(
      "Phase 4 must run against the isolated walkthrough backend 127.0.0.1:3101 and frontend origin 127.0.0.1:3100",
    );
  }
  if (process.env.T31_WALKTHROUGH_ISOLATED !== "1") {
    throw new Error("Phase 4 requires T31_WALKTHROUGH_ISOLATED=1 for the disposable stack");
  }
});

test("the proposed import-classification workflow records six matched comparisons", async ({
  page,
}) => {
  const browserOrigin = test.info().project.use.baseURL ?? "";
  if (!/^http:\/\/(localhost|127\.0\.0\.1):3100$/.test(browserOrigin)) {
    throw new Error(`Phase 4 must use the isolated frontend at :3100, not ${browserOrigin}`);
  }
  const setup = await import("./06-import-classification-fixture.mjs");
  const config = await setup.createFixtureSession(process.env);
  const measured: CompletedCase[] = [];

  try {
    await page.setViewportSize({ width: 1280, height: 900 });
    await signIn(page);

    for (const spec of CASES) {
      const fixture = (await setup.prepareCase(config, {
        task: spec.task,
        scenario: spec.scenario,
        caseKey: spec.caseKey,
        label: spec.label,
        priorIndex: spec.priorIndex,
      })) as FixtureCase;

      const ledger: Ledger = {
        case_key: fixture.case_key,
        task: fixture.task,
        scenario: fixture.scenario,
        review_id: fixture.review_id,
        category: 0,
        navigation: 0,
        commit: 0,
        verification: 0,
        classification_total: 0,
        steps: [],
      };

      const result =
        fixture.task === "accept_suggestion"
          ? await runAcceptSuggestion(page, fixture, ledger)
          : fixture.task === "shared_category"
            ? await runSharedCategory(page, fixture, ledger)
            : await runAdjacentCategories(page, fixture, ledger);

      ledger.classification_total = ledger.category + ledger.navigation;
      const fullRow = await setup.verifyStatementRows(config, fixture, result.statementId);
      expect(fullRow.expected_rows).toBe(fixture.total_rows);
      expect(fullRow.actual_rows).toBe(fixture.total_rows);
      expect(fullRow.missing).toBe(0);
      expect(fullRow.unexpected).toBe(0);
      expect(fullRow.mismatches).toBe(0);
      measured.push({
        ...fixture,
        statement_id: result.statementId,
        final: result.facts,
        ledger,
        full_row_verification: fullRow,
      });
      await setup.writeManifest(config, measured, {
        comparisons: compareWithBaseline(measured),
        traversal_verification: null,
        harness:
          "Phase 4 proposed-workflow comparison: named Accept, explicit row UUID selection with the persistent quick chooser, and the same Transactions outcome checks as Phase 1.",
      });
    }

    expect(measured).toHaveLength(6);

    // The explicit fitter traversal is recorded separately so its extra view
    // changes do not inflate the six-task comparison.
    const traversalFixture = (await setup.prepareCase(config, {
      task: "shared_category",
      scenario: "later_statement",
      caseKey: "V1L",
      label: "visibility trace later",
      priorIndex: 1,
    })) as FixtureCase;
    const traversal = await runTraversalVerification(page, traversalFixture);
    expect(traversal.facts.filter((fact) => fact.role === "target")).toHaveLength(3);
    expect(
      traversal.facts.filter((fact) => fact.role === "target").every((fact) => fact.confirmed),
    ).toBe(true);
    const traversalFullRow = await setup.verifyStatementRows(
      config,
      traversalFixture,
      traversal.statementId,
    );
    expect(traversalFullRow.expected_rows).toBe(traversalFixture.total_rows);
    expect(traversalFullRow.actual_rows).toBe(traversalFixture.total_rows);
    expect(traversalFullRow.missing).toBe(0);
    expect(traversalFullRow.unexpected).toBe(0);
    expect(traversalFullRow.mismatches).toBe(0);

    await setup.writeManifest(config, measured, {
      comparisons: compareWithBaseline(measured),
      traversal_verification: {
        ...traversalFixture,
        statement_id: traversal.statementId,
        final: traversal.facts,
        ledger: traversal.ledger,
        full_row_verification: traversalFullRow,
      },
      harness:
        "Phase 4 proposed-workflow comparison: named Accept, explicit row UUID selection with the persistent quick chooser, and the same Transactions outcome checks as Phase 1. The traversal case separately crosses page 3, page 1, reverse date sort and the possible-duplicates filter before applying the shared category.",
    });
  } finally {
    await setup.abandonOwnedReviews(config);
  }
});
