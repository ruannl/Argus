import { expect, test, type Locator, type Page } from "@playwright/test";

/**
 * Thread #31 Phase 1: current-workflow baseline on the isolated real stack.
 *
 * Each case prepares one measured review through the real backend API, then
 * performs the current UI path and records the observed actions and final
 * row/category/confirmation state. Proposed review controls do not exist here;
 * this is the baseline only.
 *
 * The run needs T31_API_SECRET and the isolated backend/frontend. See
 * 06-import-classification-fixture.mjs.
 */
test.setTimeout(900_000);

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

async function chooseCategory(
  page: Page,
  row: Locator,
  categoryId: string,
  categoryName: string,
  ledger: Ledger,
  detail: string,
) {
  const select = row.locator('select[aria-label^="Category for row"]');
  await select.click();
  add(ledger, "category", "open category picker", detail);
  await select.selectOption(categoryId);
  add(ledger, "category", "choose category", `${detail} -> ${categoryName}`);
  await expect(select).toHaveValue(categoryId);
  await expect(select).toBeEnabled();
  await expect(row.getByText(`${categoryName} (Expense)`, { exact: false }).first()).toBeVisible();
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
  // The baseline renders a separate "Confirmed" badge; the candidate exposes
  // the same state on the chip. This spec must run against either revision.
  const confirmed =
    (await classification.locator('[data-confirmed="true"]').count()) > 0 ||
    (await classification.getByText("Confirmed", { exact: true }).count()) > 0;
  return {
    description,
    role,
    category,
    confirmed,
    unconfirmed: (await classification.locator("button.category-confirm-button").count()) > 0,
  };
}

async function expectRowConfirmed(row: Locator) {
  const classification = row.locator('td[data-label="Classification"]');
  await expect
    .poll(
      async () =>
        (await classification.locator('[data-confirmed="true"]').count()) > 0 ||
        (await classification.getByText("Confirmed", { exact: true }).count()) > 0,
    )
    .toBe(true);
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
  return match[1];
}

async function runAcceptSuggestion(
  page: Page,
  fixture: FixtureCase,
  ledger: Ledger,
): Promise<{ statementId: string; facts: FinalFact[] }> {
  await page.goto(`/imports/review/${fixture.review_id}`);
  const statementId = await commitReview(page, ledger);
  await openTransactionsFromStatement(page, ledger, "navigation");

  const target = fixture.targets[0];
  const row = transactionRow(page, target.description);
  const confirm = row.locator("button.category-confirm-button");
  await expect(confirm).toBeVisible();
  await confirm.click();
  add(ledger, "category", "confirm suggested category", target.description);
  await expectRowConfirmed(row);

  const facts: FinalFact[] = [await readTransactionFact(page, target.description, "target")];
  for (const description of fixture.untouched) {
    facts.push(await readTransactionFact(page, description, "untouched"));
  }
  return { statementId, facts };
}

async function runReviewCategoryTask(
  page: Page,
  fixture: FixtureCase,
  ledger: Ledger,
  openLaterPage: boolean,
): Promise<{ statementId: string; facts: FinalFact[] }> {
  await page.goto(`/imports/review/${fixture.review_id}`);
  if (openLaterPage) {
    const pages = page.getByRole("navigation", { name: "Review pages" });
    const pageLink = pages.getByRole("link", { name: "3", exact: true });
    await expect(pageLink).toBeVisible();
    await pageLink.click();
    add(ledger, "navigation", "open review page 3", "targets are on the third review page");
    await expect(page).toHaveURL(/page=3/);
  }

  for (const target of fixture.targets) {
    const row = reviewRow(page, target.description);
    await expect(row).toBeVisible();
    await chooseCategory(
      page,
      row,
      target.category_id,
      target.category_name,
      ledger,
      target.description,
    );
  }

  const statementId = await commitReview(page, ledger);
  await openTransactionsFromStatement(page, ledger, "verification");

  const facts: FinalFact[] = [];
  for (const target of fixture.targets) {
    const fact = await readTransactionFact(page, target.description, "target");
    expect(fact.category).toContain(target.category_name);
    expect(fact.confirmed).toBe(true);
    facts.push(fact);
  }
  for (const description of fixture.untouched) {
    facts.push(await readTransactionFact(page, description, "untouched"));
  }
  facts.push(await readTransactionFact(page, fixture.no_evidence, "no_evidence"));
  return { statementId, facts };
}

test("the current import-classification workflow records the six Phase 1 ledgers", async ({
  page,
}) => {
  const browserOrigin = test.info().project.use.baseURL ?? "";
  if (!/^http:\/\/(localhost|127\.0\.0\.1):3100$/.test(browserOrigin)) {
    throw new Error(`Phase 1 must use the isolated frontend at :3100, not ${browserOrigin}`);
  }
  const setup = await import("./06-import-classification-fixture.mjs");
  const config = await setup.createFixtureSession(process.env);
  const completed: unknown[] = [];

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
          : await runReviewCategoryTask(
              page,
              fixture,
              ledger,
              fixture.scenario === "later_statement",
            );

      ledger.classification_total = ledger.category + ledger.navigation;

      // The acceptance task's target is the only suggested row; the other cases
      // leave the alias suggestion untouched and prove a no-evidence row stays
      // Uncategorised.
      if (fixture.task === "accept_suggestion") {
        expect(result.facts[0].confirmed).toBe(true);
        expect(result.facts[0].category).toContain("Groceries");
        for (const fact of result.facts.slice(1)) {
          expect(fact.confirmed).toBe(false);
        }
      } else {
        for (const target of fixture.targets) {
          const fact = result.facts.find((item) => item.description === target.description);
          expect(fact?.confirmed).toBe(true);
          expect(fact?.category).toContain(target.category_name);
        }
        const aliasFact = result.facts.find((item) => item.description === fixture.alias_display);
        expect(aliasFact?.unconfirmed).toBe(true);
        expect(aliasFact?.confirmed).toBe(false);
        expect(aliasFact?.category).toContain("Groceries");
        const noEvidenceFact = result.facts.find(
          (item) => item.description === fixture.no_evidence,
        );
        expect(noEvidenceFact?.category).toContain("Uncategorised");
        expect(noEvidenceFact?.confirmed).toBe(false);
      }

      completed.push({
        ...fixture,
        statement_id: result.statementId,
        final: result.facts,
        ledger,
      });
      await setup.writeManifest(config, completed, {
        base_url: test.info().project.use.baseURL,
        harness:
          "Temporary Phase 1 harness: the current workflow is driven through the existing review category selects and the Transactions single-row category confirmation. The alternate 3100/3101 origin is operator-approved.",
      });
    }
  } finally {
    await setup.abandonOwnedReviews(config);
  }

  // Six independent ledgers, each with its own browser outcome.
  expect(completed).toHaveLength(6);
});
