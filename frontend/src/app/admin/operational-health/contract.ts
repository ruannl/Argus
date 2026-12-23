// Closed wire schema shared by the server adapter and in-memory display.
// Unknown keys fail the whole read; a future DTO cannot silently forward a
// new diagnostic field to the browser.
type Guard<T> = (value: unknown) => value is T;
type Shape<T> = { [K in keyof T]: Guard<T[K]> };
function exact<T extends object>(fields: Shape<T>): Guard<T> {
  const keys = Object.keys(fields) as (keyof T)[];
  return (value): value is T =>
    typeof value === "object" &&
    value !== null &&
    !Array.isArray(value) &&
    Object.keys(value).length === keys.length &&
    keys.every((key) => Object.hasOwn(value, key) && fields[key]((value as T)[key]));
}
function list<T>(valid: Guard<T>): Guard<T[]> {
  return (value): value is T[] => Array.isArray(value) && value.every(valid);
}
function nullable<T>(valid: Guard<T>): Guard<T | null> {
  return (value): value is T | null => value === null || valid(value);
}
function choice<const T extends string>(...values: T[]): Guard<T> {
  return (value): value is T => typeof value === "string" && values.some((item) => item === value);
}
function matches(pattern: RegExp): Guard<string> {
  return (value): value is string => typeof value === "string" && pattern.test(value);
}
const count = (value: unknown): value is number =>
  typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
const timestamp = (value: unknown): value is string =>
  typeof value === "string" &&
  /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|\+00:00)$/.test(value) &&
  Number.isFinite(Date.parse(value));
const reference = matches(/^[A-Za-z0-9_.-]{1,128}$/);
const customerReference = matches(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
const service = choice("frontend", "backend");
// The independent v1 reader must not accept arbitrary dotted names (for
// example a filename) as operation labels from a newer server.
const operationNames = new Set<string>();
function labels(prefix: string, names: string) {
  for (const name of names.split(" ")) operationNames.add(`${prefix}.${name}`);
}
const account =
  "current login logout register verify resend_verification request_password_reset reset_password";
labels("account", account);
labels("action.account", account.replace("current ", ""));
labels("billing", "webhook");
labels("health", "http database");
labels("accounts", "list create update archive restore");
labels("action.accounts", "create rename set_institution archive restore");
labels("aliases", "list create update delete");
labels("action.aliases", "create update delete");
labels("budgets", "current update query category_impact");
labels("action.budgets", "read save");
labels("categories", "list create update archive restore delete");
labels("action.categories", "create update archive restore delete budget_impact");
labels("category_groups", "list create rename delete set_membership apply_suggested");
labels("action.category_groups", "reload create rename delete set_membership apply_suggested");
labels(
  "goals",
  "list current create update archive restore list_entries append_entry reverse_entry",
);
labels(
  "action.goals",
  "create update append_entry reverse_entry archive restore load load_entries",
);
labels(
  "imports",
  "inspect prepare list_reviews get_review review_ownership update_review refresh_review commit abandon list_history current hide restore delete",
);
labels("action.imports", "update_review refresh_review commit abandon set_visibility delete");
labels("merchant_tags", "list create update archive restore delete");
labels("action.merchant_tags", "create update archive restore delete");
labels("reports", "query");
labels("action.reports", "load");
labels("salary_cycles", "list preview confirm remove");
labels("action.salary_cycles", "load preview confirm remove");
labels(
  "transactions",
  "query health current update prepare_operation operation_status apply_operation abandon_operation",
);
labels("action.transactions", "query load load_operation save prepare apply abandon");
labels("route", "auth.get auth.post imports.upload");
const pages =
  "admin budgets goals goal home category merchant_tag untagged salary_cycles comparison imports statement import_review settings transactions transaction login reset verify";
for (const page of pages.split(" ")) operationNames.add(`page.${page}.data`);
for (const stage of ["render", "route", "action", "proxy"])
  labels(`framework.${stage}`, `${pages} upload auth`);
export const operations = Array.from(operationNames).sort();
const operation = (value: unknown): value is string =>
  typeof value === "string" && operationNames.has(value);
const boundaries = ["frontend_call", "frontend_operation", "backend_rest"] as const;
export const windows = ["15m", "1h", "24h", "7d"] as const;
export const categories = [
  "probe_failed",
  "runtime",
  "parser_internal",
  "provider_internal",
  "post_commit_response",
  "transport",
  "invalid_response",
  "upstream",
] as const;
const probe = nullable(
  exact({
    observed_at: timestamp,
    duration_ms: count,
    outcome: choice("success", "system_failure"),
  }),
);
const source = exact({
  service,
  instance: reference,
  roster: choice("expected", "missing", "extra", "unknown"),
  collection: choice("interrupted", "pending_handoff", "pending", "reported", "unknown"),
  last_observed: nullable(timestamp),
  http: probe,
  database: probe,
  intervals: list(
    exact({
      start: timestamp,
      end: timestamp,
      kind: matches(
        /^(?:extra_)?(?:covered|zero_traffic|partial|unsealed|no_history|unknown|gap|epoch_change_gap|overlapping|roster_change)$/,
      ),
    }),
  ),
});
const metric = exact({
  service,
  instance: nullable(reference),
  boundary: choice(...boundaries),
  operation,
  total: count,
  completed: count,
  failures: count,
  validation: count,
  access: count,
  lifecycle: count,
  rate_limit: count,
  cancelled: count,
  unknown: count,
  samples: count,
  p95_ms: nullable(count),
  failure_rate: nullable(
    (value: unknown): value is number => typeof value === "number" && value >= 0 && value <= 1,
  ),
  first_observed: timestamp,
  last_observed: timestamp,
});
const failure = exact({
  observed_at: timestamp,
  service,
  instance: reference,
  boundary: choice(...boundaries, "frontend_diagnostic", "http_probe", "database_probe"),
  operation,
  outcome: choice("system_failure"),
  status: nullable(count),
  duration_ms: nullable(count),
  category: choice(...categories),
  correlation_ref: nullable(matches(/^[0-9a-f]{32}$/)),
  customer_ref: nullable(customerReference),
});
const snapshot = exact({
  version: (value: unknown): value is 1 => value === 1,
  deployment: reference,
  as_of: timestamp,
  window: choice(...windows),
  from: timestamp,
  to: timestamp,
  membership: choice("known", "unknown", "expired", "overlapping"),
  sources: list(source),
  metrics: list(metric),
  failures: list(failure),
  imports: exact({
    inspected: count,
    prepared: count,
    first_commits: count,
    replays: count,
    rejections: count,
    failures: count,
    unconfirmed: count,
  }),
  next_cursor: nullable(matches(/^[0-9a-f]{112}$/)),
});
export type Snapshot = typeof snapshot extends Guard<infer T> ? T : never;
export function isSnapshot(value: unknown): value is Snapshot {
  return (
    snapshot(value) &&
    value.failures.length <= 25 &&
    value.metrics.every(
      (row) =>
        row.total === row.completed + row.cancelled + row.unknown &&
        row.samples <= row.completed &&
        (row.samples === 0) === (row.p95_ms === null) &&
        row.failure_rate === (row.completed ? row.failures / row.completed : null),
    )
  );
}
