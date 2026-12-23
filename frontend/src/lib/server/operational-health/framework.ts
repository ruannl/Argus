import "server-only";
import { frameworkDiagnostic } from "./observations";

// Only exact matched templates are admitted. Neither request path, query, nor
// the framework's error object is included in a diagnostic.
const templates = new Map([
  ["/admin", "admin"],
  ["/budgets", "budgets"],
  ["/goals", "goals"],
  ["/goals/[id]", "goal"],
  ["/home", "home"],
  ["/home/categories/[id]", "category"],
  ["/home/merchant-tags/[id]", "merchant_tag"],
  ["/home/untagged", "untagged"],
  ["/home/cycles", "salary_cycles"],
  ["/home/comparison", "comparison"],
  ["/imports", "imports"],
  ["/imports/[id]", "statement"],
  ["/imports/review/[id]", "import_review"],
  ["/imports/upload", "upload"],
  ["/settings", "settings"],
  ["/transactions", "transactions"],
  ["/transactions/[id]", "transaction"],
  ["/login", "login"],
  ["/reset", "reset"],
  ["/verify", "verify"],
  ["/api/auth/[...nextauth]", "auth"],
]);
const stages = new Set(["render", "route", "action", "proxy"]);

export function observeFrameworkError(error: unknown, route: string, stage: string) {
  const template = templates.get(route);
  if (template !== undefined && stages.has(stage)) {
    frameworkDiagnostic(`framework.${stage}.${template}`, error);
  }
}
