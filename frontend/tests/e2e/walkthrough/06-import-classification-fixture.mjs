/**
 * Thread #31 Phase 1 fixture library for the isolated real stack.
 *
 * The browser walkthrough prepares each review immediately before running its
 * task, so at most one measured review is open at a time and the backend's
 * five-open-reviews-per-customer limit is not consumed by prepared fixtures.
 *
 * All fixture state is created through the real backend API. The measured
 * reviews are not committed here; the browser spec commits them.
 *
 * Environment:
 *   T31_API_SECRET=... T31_FRONTEND_ORIGIN=http://127.0.0.1:3100
 *   T31_BACKEND_URL=http://127.0.0.1:3101
 *   T31_EMAIL=user@example.test
 *   T31_PASSWORD=walkthrough-user-pass-7Qv2!mango
 *   T31_MANIFEST=docs/evidence/thread-31/fixture-manifest.json
 */
import { readFileSync } from "node:fs";
import { mkdir, writeFile } from "node:fs/promises";
import { createHash, randomUUID } from "node:crypto";
import { fileURLToPath } from "node:url";
import path from "node:path";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../../..");
const DEFAULT_BACKEND = "http://127.0.0.1:3101";
const DEFAULT_FRONTEND_ORIGIN = "http://127.0.0.1:3100";
const DEFAULT_MANIFEST = "docs/evidence/thread-31/fixture-manifest.json";
const EMAIL = process.env.T31_EMAIL ?? "user@example.test";
const PASSWORD = process.env.T31_PASSWORD ?? "walkthrough-user-pass-7Qv2!mango";

/**
 * A mutating walkthrough must name the isolated target and the explicit
 * disposable flag. The normal development frontend/backend at 3000/3001 is
 * never a valid target, and no request is sent before this check passes.
 */
export function assertIsolatedTarget(env) {
  if (env.T31_WALKTHROUGH_ISOLATED !== "1") {
    throw new Error(
      "Thread #31 walkthrough requires T31_WALKTHROUGH_ISOLATED=1 for the disposable stack",
    );
  }
  if (env.T31_BACKEND_URL !== DEFAULT_BACKEND) {
    throw new Error(
      `Thread #31 walkthrough refuses backend ${env.T31_BACKEND_URL ?? "(unset)"}; use ${DEFAULT_BACKEND}`,
    );
  }
  if (env.T31_FRONTEND_ORIGIN !== DEFAULT_FRONTEND_ORIGIN) {
    throw new Error(
      `Thread #31 walkthrough refuses frontend origin ${env.T31_FRONTEND_ORIGIN ?? "(unset)"}; use ${DEFAULT_FRONTEND_ORIGIN}`,
    );
  }
  return { backend: DEFAULT_BACKEND, origin: DEFAULT_FRONTEND_ORIGIN };
}

const GENERIC_CONFIG = {
  format: "generic",
  header_line: 1,
  delimiter: ",",
  date_format: "yyyy-MM-dd",
  decimal_separator: ".",
  thousands_separator: "none",
  amount_mode: "signed",
  date_column: 0,
  description_column: 1,
  amount_column: 2,
  direction: "normal",
};

export function descriptionsFor(short, caseKey) {
  // The merchant key is the first two significant words. Put the run and case
  // in the first word so neither another case nor another run can leak a
  // history suggestion into this fixture.
  const key = `${caseKey}${short}`;
  return {
    alias: `${key} ALIAS`,
    noEvidence: `${key} NO EVIDENCE`,
    shared: [`${key} SHARED A`, `${key} SHARED B`, `${key} SHARED C`],
    plain: [`${key} PLAIN A`, `${key} PLAIN B`],
    adjacent: [`${key} ADJACENT A`, `${key} ADJACENT B`],
  };
}

export function firstRowsFor(descriptions) {
  return [
    ["2025-02-21", descriptions.alias, "-100.00"],
    ["2025-02-22", descriptions.noEvidence, "-20.00"],
    ["2025-02-23", descriptions.shared[0], "-30.00"],
    ["2025-02-24", descriptions.plain[0], "-40.00"],
    ["2025-02-25", descriptions.shared[1], "-50.00"],
    ["2025-02-26", descriptions.adjacent[0], "-60.00"],
    ["2025-02-27", descriptions.adjacent[1], "-70.00"],
    ["2025-02-28", descriptions.shared[2], "-80.00"],
  ];
}

function backgroundRowsFor(short, caseKey) {
  const rows = [];
  for (let index = 1; index <= 112; index += 1) {
    const day = 1 + ((index - 1) % 20);
    rows.push([
      `2025-02-${String(day).padStart(2, "0")}`,
      `${caseKey}${short} BACKGROUND ${String(index).padStart(3, "0")}`,
      `-${index}.00`,
    ]);
  }
  return rows;
}

export function laterRowsFor(short, caseKey, descriptions) {
  return [...backgroundRowsFor(short, caseKey), ...firstRowsFor(descriptions)];
}

function priorRowsFor(short, caseKey, index) {
  const day = 10 + index;
  return [
    [`2025-01-${String(day).padStart(2, "0")}`, `${caseKey}${short} PRIOR COFFEE`, "-12.34"],
    [`2025-01-${String(day + 1).padStart(2, "0")}`, `${caseKey}${short} PRIOR FUEL`, "-45.67"],
  ];
}

function csvText(rows) {
  return ["Date,Description,Amount", ...rows.map((row) => row.join(","))].join("\n") + "\n";
}

function brandToken() {
  const brand = readFileSync(path.join(ROOT, "backend", "Brand.cs"), "utf8");
  const match = brand.match(/ProductToken\s*=\s*"([^"]+)"/);
  if (!match) {
    throw new Error("could not read ProductToken from backend/Brand.cs");
  }
  return match[1];
}

const PRODUCT_TOKEN = brandToken();

function headers(secret, origin, token, json = true) {
  const values = {
    "X-Request-Id": randomUUID(),
    [`X-${PRODUCT_TOKEN}-Application-Secret`]: secret,
    [`X-${PRODUCT_TOKEN}-Frontend-Origin`]: origin,
    ...(token ? { [`X-${PRODUCT_TOKEN}-Session`]: token } : {}),
  };
  if (json) {
    values["Content-Type"] = "application/json";
  }
  return values;
}

function envConfig(env) {
  const target = assertIsolatedTarget(env);
  const secret = env.T31_API_SECRET ?? process.env.T31_API_SECRET;
  if (!secret) {
    throw new Error("T31_API_SECRET is required");
  }
  return {
    backend: target.backend,
    origin: target.origin,
    secret,
    manifest: path.resolve(ROOT, env.T31_MANIFEST ?? DEFAULT_MANIFEST),
  };
}

async function jsonRequest(config, pathname, { method = "GET", body, token, expected } = {}) {
  const response = await fetch(`${config.backend}${pathname}`, {
    method,
    headers: headers(config.secret, config.origin, token),
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: "no-store",
  });
  const text = await response.text();
  let value = null;
  try {
    value = text.length === 0 ? null : JSON.parse(text);
  } catch {
    // The caller sees the status; the body is not echoed.
  }
  if (expected !== undefined ? response.status !== expected : !response.ok) {
    throw new Error(
      `${method} ${pathname} returned ${response.status}${value?.error ? ` (${value.error})` : ""}`,
    );
  }
  return value;
}

async function formRequest(config, pathname, { token, options, rows, filename }) {
  const form = new FormData();
  form.append("options", JSON.stringify(options));
  form.append("file", new Blob([csvText(rows)], { type: "text/csv" }), filename);
  const response = await fetch(`${config.backend}${pathname}`, {
    method: "POST",
    headers: headers(config.secret, config.origin, token, false),
    body: form,
    cache: "no-store",
  });
  const text = await response.text();
  let value = null;
  try {
    value = text.length === 0 ? null : JSON.parse(text);
  } catch {
    // The caller sees the status.
  }
  if (response.status !== 200 && response.status !== 201) {
    throw new Error(
      `POST ${pathname} returned ${response.status}${value?.error ? ` (${value.error})` : ""}`,
    );
  }
  return value;
}

function optionsFor(accountId, rows, { dates = false } = {}) {
  const sorted = [...rows].sort((left, right) => left[0].localeCompare(right[0]));
  return {
    financial_account_id: accountId,
    source_kind: "generic_csv",
    parser_config: GENERIC_CONFIG,
    ...(dates ? { start_date: sorted[0][0], end_date: sorted.at(-1)[0] } : {}),
    currency: "ZAR",
    confirm_zar: true,
  };
}

async function prepareReview(config, accountId, rows, filename) {
  const review = await formRequest(config, "/v1/finance/imports/reviews", {
    token: config.token,
    options: optionsFor(accountId, rows, { dates: true }),
    rows,
    filename,
  });
  config.createdReviews.set(review.summary.id, review.summary.version);
  return review;
}

async function inspectReview(config, accountId, rows, filename) {
  return formRequest(config, "/v1/finance/imports/inspect", {
    token: config.token,
    options: optionsFor(accountId, rows),
    rows,
    filename,
  });
}

async function commitReview(config, review) {
  const committed = await jsonRequest(
    config,
    `/v1/finance/imports/reviews/${review.summary.id}/commit`,
    {
      method: "POST",
      token: config.token,
      body: {
        expected_review_version: review.summary.version,
        confirmed_summary_hash: review.summary.summary_hash,
      },
      expected: 201,
    },
  );
  config.createdReviews.delete(review.summary.id);
  return committed;
}

async function getReviewPage(config, reviewId, page) {
  return jsonRequest(
    config,
    `/v1/finance/imports/reviews/${reviewId}?page=${page}&page_size=50&sort_direction=asc`,
    { token: config.token, expected: 200 },
  );
}

async function assertNoOpenReviews(config) {
  const open = await jsonRequest(config, "/v1/finance/imports/reviews", {
    token: config.token,
    expected: 200,
  });
  const reviews = open.reviews ?? [];
  if (reviews.length > 0) {
    throw new Error(
      `isolated target already has ${reviews.length} open review(s); refusing to abandon drafts this run does not own`,
    );
  }
}

/**
 * Best-effort cleanup for reviews this exact run created and did not commit.
 * It never lists or abandons any other draft.
 */
export async function abandonOwnedReviews(config) {
  for (const reviewId of [...config.createdReviews.keys()]) {
    try {
      const current = await jsonRequest(config, `/v1/finance/imports/reviews/${reviewId}`, {
        token: config.token,
        expected: 200,
      });
      await jsonRequest(config, `/v1/finance/imports/reviews/${reviewId}/abandon`, {
        method: "POST",
        token: config.token,
        body: { expected_review_version: current.summary.version },
        expected: 200,
      });
    } catch {
      // A committed or already-abandoned review is no longer owned cleanup.
    }
    config.createdReviews.delete(reviewId);
  }
}

function findRow(review, description) {
  return review.page.rows.find((row) => row.description === description) ?? null;
}

function targetsFor(task, descriptions, categories) {
  if (task === "accept_suggestion") {
    return [
      {
        description: descriptions.alias,
        category_id: categories.groceries.id,
        category_name: categories.groceries.display_name,
      },
    ];
  }
  if (task === "shared_category") {
    return descriptions.shared.map((description) => ({
      description,
      category_id: categories.dining.id,
      category_name: categories.dining.display_name,
    }));
  }
  return [
    {
      description: descriptions.adjacent[0],
      category_id: categories.dining.id,
      category_name: categories.dining.display_name,
    },
    {
      description: descriptions.adjacent[1],
      category_id: categories.travel.id,
      category_name: categories.travel.display_name,
    },
  ];
}

export async function createFixtureSession(env = process.env) {
  const config = envConfig(env);
  config.run = randomUUID();
  config.short = config.run.slice(0, 8).toUpperCase();
  const login = await jsonRequest(config, "/v1/login", {
    method: "POST",
    body: { email: EMAIL, password: PASSWORD },
    expected: 200,
  });
  config.token = login.token;
  config.createdReviews = new Map();
  await assertNoOpenReviews(config);
  const categoryResponse = await jsonRequest(config, "/v1/finance/categories", {
    token: config.token,
    expected: 200,
  });
  const byName = (name) => {
    const found = categoryResponse.categories.find((category) => category.display_name === name);
    if (!found) {
      throw new Error(`category ${name} not found`);
    }
    return found;
  };
  config.categories = {
    groceries: byName("Groceries"),
    dining: byName("Dining and takeaways"),
    travel: byName("Travel"),
    uncategorised: byName("Uncategorised"),
  };
  config.tag = await jsonRequest(config, "/v1/finance/merchant-tags", {
    method: "POST",
    token: config.token,
    body: { display_name: `T31 ALIAS TAG ${config.short}` },
    expected: 201,
  });
  if (config.tag.is_archived) {
    throw new Error("alias tag was created archived");
  }
  return config;
}

export async function prepareCase(config, { task, scenario, caseKey, label, priorIndex = 0 }) {
  const descriptions = descriptionsFor(config.short, caseKey);
  const rows =
    scenario === "later_statement"
      ? laterRowsFor(config.short, caseKey, descriptions)
      : firstRowsFor(descriptions);
  const account = await jsonRequest(config, "/v1/finance/accounts", {
    method: "POST",
    token: config.token,
    body: { display_name: `T31 ${label} ${config.short}` },
    expected: 201,
  });
  const alias = await jsonRequest(config, "/v1/finance/merchant-aliases", {
    method: "POST",
    token: config.token,
    body: {
      display_alias: descriptions.alias,
      merchant_tag_id: config.tag.id,
      category_id: config.categories.groceries.id,
    },
    expected: 201,
  });
  if (alias.display_alias !== descriptions.alias) {
    throw new Error(`alias display mismatch for ${caseKey}`);
  }

  let prior = null;
  if (scenario === "later_statement") {
    const priorRows = priorRowsFor(config.short, caseKey, priorIndex);
    const priorReview = await prepareReview(config, account.id, priorRows, "prior.csv");
    const committed = await commitReview(config, priorReview);
    prior = {
      review_id: priorReview.summary.id,
      statement_id: committed.statement.id,
      total_rows: committed.statement.total_rows,
      start_date: committed.statement.start_date,
      end_date: committed.statement.end_date,
    };
  }

  const inspected = await inspectReview(config, account.id, rows, "measured.csv");
  const previousImports = inspected.previous_imports ?? [];
  if (scenario === "first_import" && previousImports.length !== 0) {
    throw new Error(
      `first-import account unexpectedly has ${previousImports.length} prior imports`,
    );
  }
  if (scenario === "later_statement" && previousImports.length === 0) {
    throw new Error("later account has no prior import");
  }

  const review = await prepareReview(config, account.id, rows, "measured.csv");
  if (review.summary.total_rows !== rows.length) {
    throw new Error(`review total ${review.summary.total_rows} does not match ${rows.length} rows`);
  }
  const reviewPage =
    scenario === "later_statement" ? await getReviewPage(config, review.summary.id, 3) : review;
  const aliasRow = findRow(reviewPage, descriptions.alias);
  if (!aliasRow) {
    throw new Error(`alias row not found in ${scenario} ${task} review page`);
  }
  if (aliasRow.suggested_category_id !== config.categories.groceries.id) {
    throw new Error(
      `${scenario} ${task} alias row suggestion ${aliasRow.suggested_category_id} is not Groceries`,
    );
  }
  if (!aliasRow.suggested_tag_ids.includes(config.tag.id)) {
    throw new Error(`${scenario} ${task} alias row has no suggested alias tag`);
  }
  if (aliasRow.category_decided) {
    throw new Error(`${scenario} ${task} alias row is unexpectedly decided before the task`);
  }

  return {
    case_key: caseKey,
    task,
    scenario,
    account_id: account.id,
    account_display_name: account.display_name,
    review_id: review.summary.id,
    review_version: review.summary.version,
    review_hash: review.summary.summary_hash,
    total_rows: review.summary.total_rows,
    dates:
      scenario === "later_statement" ? ["2025-02-01", "2025-02-28"] : ["2025-02-21", "2025-02-28"],
    alias_display: descriptions.alias,
    descriptions,
    alias_row: {
      description: descriptions.alias,
      suggested_category_id: aliasRow.suggested_category_id,
      suggested_tag_ids: aliasRow.suggested_tag_ids,
      category_decided: aliasRow.category_decided,
    },
    previous_imports: previousImports.map((item) => ({
      id: item.id,
      source_type: item.source_type,
      start_date: item.start_date,
      end_date: item.end_date,
    })),
    prior_import: prior,
    targets: targetsFor(task, descriptions, config.categories),
    untouched:
      task === "accept_suggestion"
        ? [descriptions.noEvidence, descriptions.shared[0]]
        : [descriptions.alias],
    no_evidence: descriptions.noEvidence,
  };
}

export async function getStatement(config, statementId) {
  return jsonRequest(config, `/v1/finance/imports/${statementId}`, {
    token: config.token,
    expected: 200,
  });
}

/** Returns the import detail needed for a confirmed delete. */
export async function deleteStatement(config, statementId) {
  const detail = await jsonRequest(config, `/v1/finance/imports/${statementId}`, {
    token: config.token,
    expected: 200,
  });
  const statement = detail.statement;
  return jsonRequest(config, `/v1/finance/imports/${statementId}`, {
    method: "DELETE",
    token: config.token,
    body: {
      expected_version: statement.version,
      expected_transaction_count: detail.expected_transaction_count,
      confirm: true,
    },
    expected: 200,
  });
}

export async function setCategoryArchived(config, categoryId, archived) {
  return jsonRequest(
    config,
    `/v1/finance/categories/${categoryId}/${archived ? "archive" : "restore"}`,
    { method: "POST", token: config.token, expected: 200 },
  );
}

/** Creates a category owned by this walkthrough run instead of mutating a shared one. */
export async function createCategory(config, displayName, kind = "Expense") {
  return jsonRequest(config, "/v1/finance/categories", {
    method: "POST",
    body: { display_name: displayName, kind },
    token: config.token,
    expected: 201,
  });
}

async function queryStatementTransactions(config, statementId) {
  const rows = [];
  let page = 1;
  let filteredTotal = null;
  while (filteredTotal === null || rows.length < filteredTotal) {
    const result = await jsonRequest(config, "/v1/finance/transactions/query", {
      method: "POST",
      token: config.token,
      body: {
        filters: { statement_import_id: statementId, visibility: "all" },
        page,
        page_size: 100,
        sort_by: "date",
        sort_direction: "asc",
      },
      expected: 200,
    });
    rows.push(...result.transactions);
    filteredTotal = result.filtered_total;
    if (result.transactions.length === 0) break;
    page += 1;
  }
  return { rows, filtered_total: filteredTotal };
}

function expectedRow(fixture, categories, description) {
  const { descriptions, task } = fixture;
  const categoryFor = (name) => ({
    category: categories[name].display_name,
    category_id: categories[name].id,
  });
  if (description === descriptions.alias) {
    return { ...categoryFor("groceries"), confirmed: task === "accept_suggestion" };
  }
  if (descriptions.shared.includes(description)) {
    return {
      ...categoryFor(task === "shared_category" ? "dining" : "uncategorised"),
      confirmed: task === "shared_category",
    };
  }
  if (description === descriptions.adjacent[0]) {
    return {
      ...categoryFor(task === "adjacent_categories" ? "dining" : "uncategorised"),
      confirmed: task === "adjacent_categories",
    };
  }
  if (description === descriptions.adjacent[1]) {
    return {
      ...categoryFor(task === "adjacent_categories" ? "travel" : "uncategorised"),
      confirmed: task === "adjacent_categories",
    };
  }
  return { ...categoryFor("uncategorised"), confirmed: false };
}

const ROW_HASH_FIELDS = [
  "description",
  "date",
  "amount",
  "account_id",
  "currency",
  "direction",
  "statement_id",
  "hidden",
  "effective_hidden",
  "tag_ids",
  "category",
  "category_id",
  "confirmed",
];

function rowHash(rows) {
  const text = [...rows]
    .sort((left, right) => left.description.localeCompare(right.description))
    .map((row) =>
      ROW_HASH_FIELDS.map((field) =>
        field === "tag_ids" ? row.tag_ids.join(",") : String(row[field]),
      ).join("\u0000"),
    )
    .join("\n");
  return createHash("sha256").update(text).digest("hex");
}

function rowsMatch(expectedRowValue, actualRow) {
  return ROW_HASH_FIELDS.every((field) => {
    if (field === "tag_ids") {
      return JSON.stringify(actualRow.tag_ids) === JSON.stringify(expectedRowValue.tag_ids);
    }
    return actualRow[field] === expectedRowValue[field];
  });
}

/**
 * Verifies every transaction in one committed measured statement against the
 * exact fixture rows, not only the marked target/alias/no-evidence sample.
 * Returns counts and a canonical hash of the expected and actual sets.
 */
export async function verifyStatementRows(config, fixture, statementId) {
  const sourceRows =
    fixture.scenario === "later_statement"
      ? laterRowsFor(config.short, fixture.case_key, fixture.descriptions)
      : firstRowsFor(fixture.descriptions);
  const expected = sourceRows.map(([date, description, amount]) => ({
    description,
    date,
    amount,
    account_id: fixture.account_id,
    currency: "ZAR",
    direction: "out",
    statement_id: statementId,
    hidden: false,
    effective_hidden: false,
    tag_ids: [],
    ...expectedRow(fixture, config.categories, description),
  }));
  const expectedByDescription = new Map(expected.map((row) => [row.description, row]));
  if (expectedByDescription.size !== expected.length) {
    throw new Error(`fixture ${fixture.case_key} has duplicate descriptions`);
  }

  const actualResult = await queryStatementTransactions(config, statementId);
  if (actualResult.filtered_total !== expected.length) {
    throw new Error(
      `statement ${statementId} filtered_total ${actualResult.filtered_total} does not match ${expected.length} expected rows`,
    );
  }
  const actual = actualResult.rows.map((row) => ({
    description: row.description,
    date: row.transaction_date,
    amount: row.amount,
    account_id: row.financial_account.id,
    currency: row.currency,
    direction: row.direction,
    statement_id: row.statement_import.id,
    hidden: row.is_hidden_by_user,
    effective_hidden: row.effective_hidden,
    tag_ids: row.merchant_tags.map((tag) => tag.id).sort(),
    category: row.category.display_name,
    category_id: row.category.id,
    confirmed: row.category_confirmed,
  }));
  const actualByDescription = new Map(actual.map((row) => [row.description, row]));
  if (actualByDescription.size !== actual.length) {
    throw new Error(`statement ${statementId} returned duplicate descriptions`);
  }

  const missing = [...expectedByDescription.keys()].filter(
    (description) => !actualByDescription.has(description),
  );
  const unexpected = [...actualByDescription.keys()].filter(
    (description) => !expectedByDescription.has(description),
  );
  const mismatches = [];
  for (const [description, expectedRowValue] of expectedByDescription) {
    const actualRow = actualByDescription.get(description);
    if (!actualRow) continue;
    if (!rowsMatch(expectedRowValue, actualRow)) {
      mismatches.push({
        description,
        expected: expectedRowValue,
        actual: actualRow,
      });
    }
  }

  return {
    statement_id: statementId,
    expected_rows: expected.length,
    actual_rows: actual.length,
    missing: missing.length,
    unexpected: unexpected.length,
    mismatches: mismatches.length,
    missing_descriptions: missing.slice(0, 10),
    unexpected_descriptions: unexpected.slice(0, 10),
    mismatch_samples: mismatches.slice(0, 10),
    compared_fields: ROW_HASH_FIELDS,
    expected_sha256: rowHash(expected),
    actual_sha256: rowHash(actual),
  };
}

/**
 * Sends one commit attempt without throwing on a refusal. The Phase 4 fault
 * evidence uses this to compare a deleted receipt with a different tuple.
 */
export async function commitTupleRequest(config, reviewId, version, hash) {
  const response = await fetch(`${config.backend}/v1/finance/imports/reviews/${reviewId}/commit`, {
    method: "POST",
    headers: headers(config.secret, config.origin, config.token),
    body: JSON.stringify({
      expected_review_version: version,
      confirmed_summary_hash: hash,
    }),
    cache: "no-store",
  });
  const text = await response.text();
  let body = null;
  try {
    body = text.length === 0 ? null : JSON.parse(text);
  } catch {
    // The caller records the status and the fixed error code only.
  }
  return { status: response.status, body };
}

export async function writeManifest(config, cases, extra = {}) {
  const firstCases = cases.filter((item) => item.scenario === "first_import");
  const laterCases = cases.filter((item) => item.scenario === "later_statement");
  const manifest = {
    run_id: config.run,
    prepared_at: new Date().toISOString(),
    source_kind: "generic_csv",
    backend_url: config.backend,
    frontend_origin: config.origin,
    account_format_history:
      "first_import cases use new accounts with no prior import; later_statement cases use separate accounts with one committed prior generic CSV import",
    alias_tag: {
      id: config.tag.id,
      display_name: config.tag.display_name,
      is_archived: config.tag.is_archived,
    },
    categories: config.categories,
    first_import: {
      total_rows: 8,
      dates: ["2025-02-21", "2025-02-28"],
      cases: firstCases,
    },
    later_statement: {
      total_rows: 120,
      dates: ["2025-02-01", "2025-02-28"],
      cases: laterCases,
    },
    cases,
    limits: [
      "Setup used the real backend API, not direct database inserts.",
      "Each case has distinct synthetic descriptions so one committed case cannot suppress another through the customer-scoped duplicate policy.",
      "The native category picker is opened by a pointer click and the option is then selected programmatically; the browser automation cannot click the operating-system popup.",
      "Reviews are prepared one case at a time; the measured review is committed by the browser before the next case is prepared.",
      ...(extra.limits ?? []),
    ],
    ...extra,
  };
  await mkdir(path.dirname(config.manifest), { recursive: true });
  await writeFile(config.manifest, JSON.stringify(manifest, null, 2) + "\n", "utf8");
  return config.manifest;
}
