export type ReviewCategorySuggestionRow = {
  row_id: string;
  description: string;
  transaction_date: string | null;
  amount: string | null;
  validation_codes: string[];
  duplicate_state: string;
  override: boolean;
  within_file_state: string;
  skip: boolean;
  suggested_category_id: string | null;
  selected_category_id: string | null;
  category_decided: boolean;
};

export type ReviewCategoryOption = {
  id: string;
  display_name: string;
  kind: string;
  is_archived: boolean;
};

export type ReviewCategoryChoiceHint = {
  rowId: string;
  description: string;
  categoryId: string;
};

export type SameReviewCategorySuggestion = {
  categoryId: string;
  categoryName: string;
  sourceCount: number;
};

const MONTHS = new Set([
  "jan",
  "feb",
  "mar",
  "apr",
  "may",
  "jun",
  "jul",
  "aug",
  "sep",
  "oct",
  "nov",
  "dec",
]);

// Mirrors backend MerchantKey generic-token filtering so the two suggestion
// sources stay predictable. Bank-specific words are added per customer in
// Settings as excluded keywords.
const GENERIC_MERCHANT_TOKENS = new Set([
  "account",
  "adjustment",
  "adjustments",
  "app",
  "atm",
  "balance",
  "bank",
  "card",
  "cash",
  "charge",
  "charges",
  "cheque",
  "cr",
  "credit",
  "credits",
  "debit",
  "debits",
  "deposit",
  "deposits",
  "dr",
  "eft",
  "electronic",
  "fee",
  "fees",
  "fixed",
  "for",
  "from",
  "fuel",
  "immediate",
  "instalment",
  "instalments",
  "instant",
  "int",
  "interest",
  "internal",
  "into",
  "merchant",
  "mobile",
  "monthly",
  "on",
  "online",
  "order",
  "overdraft",
  "payment",
  "payments",
  "pos",
  "purchase",
  "purchases",
  "rebate",
  "ref",
  "reference",
  "retail",
  "reversal",
  "savings",
  "scheduled",
  "service",
  "services",
  "shop",
  "statement",
  "store",
  "the",
  "to",
  "transfer",
  "transfers",
  "unpaid",
  "vat",
  "via",
  "with",
  "withdrawal",
  "withdrawals",
]);

const MINIMUM_FAMILY_TOKEN_LENGTH = 4;

type Descriptor = {
  merchantKey: string;
  primaryToken: string | null;
};

function significantTokens(description: string): string[] {
  const tokens: string[] = [];
  for (const token of description.toLowerCase().split(/[^a-z0-9]+/)) {
    if (
      token.length <= 1 ||
      /^[0-9]+$/.test(token) ||
      MONTHS.has(token) ||
      GENERIC_MERCHANT_TOKENS.has(token)
    ) {
      continue;
    }
    tokens.push(token);
    // The merchant key uses only the first two significant tokens.
    if (tokens.length === 2) {
      break;
    }
  }
  return tokens;
}

function describe(
  description: string,
  excludedTokens: ReadonlySet<string> = new Set(),
): Descriptor {
  const builtIn = significantTokens(description).slice(0, 2);
  const tokens =
    excludedTokens.size === 0 ? builtIn : builtIn.filter((token) => !excludedTokens.has(token));
  const primaryToken = tokens[0] ?? null;
  return {
    merchantKey: tokens.join(" "),
    primaryToken:
      primaryToken !== null && primaryToken.length >= MINIMUM_FAMILY_TOKEN_LENGTH
        ? primaryToken
        : null,
  };
}

function sameMerchantFamily(left: Descriptor, right: Descriptor): boolean {
  if (left.merchantKey !== "" && left.merchantKey === right.merchantKey) {
    return true;
  }
  if (left.primaryToken === null || right.primaryToken === null) {
    return false;
  }
  if (left.primaryToken === right.primaryToken) {
    return true;
  }
  const [shorter, longer] =
    left.primaryToken.length <= right.primaryToken.length
      ? [left.primaryToken, right.primaryToken]
      : [right.primaryToken, left.primaryToken];
  return longer.endsWith(shorter);
}

function isCategorisable(row: ReviewCategorySuggestionRow): boolean {
  const suppressed =
    row.duplicate_state === "suppressed" || row.duplicate_state === "suppressed_within_file";
  return (
    !row.skip &&
    !(suppressed && !row.override) &&
    row.within_file_state !== "pending" &&
    row.validation_codes.length === 0 &&
    row.transaction_date !== null &&
    row.amount !== null
  );
}

function activeAssignableCategory(
  categoriesById: ReadonlyMap<string, ReviewCategoryOption>,
  categoryId: string,
): ReviewCategoryOption | undefined {
  const category = categoriesById.get(categoryId);
  return category !== undefined && !category.is_archived && category.kind !== "Uncategorised"
    ? category
    : undefined;
}

/**
 * Advisory category hints from explicit category choices made elsewhere in
 * the same open import review. They are transient, row-scoped and never
 * replace persisted confirmed-history suggestions.
 */
export function sameReviewCategorySuggestions(
  rows: readonly ReviewCategorySuggestionRow[],
  categoriesById: ReadonlyMap<string, ReviewCategoryOption>,
  extraChoices: readonly ReviewCategoryChoiceHint[] = [],
  excludedTokens: ReadonlySet<string> = new Set(),
): Map<string, SameReviewCategorySuggestion> {
  const sources = new Map<
    string,
    { description: string; categoryId: string; descriptor: Descriptor }
  >();
  for (const row of rows) {
    if (!isCategorisable(row) || !row.category_decided || row.selected_category_id === null) {
      continue;
    }
    if (activeAssignableCategory(categoriesById, row.selected_category_id) === undefined) {
      continue;
    }
    sources.set(row.row_id, {
      description: row.description,
      categoryId: row.selected_category_id,
      descriptor: describe(row.description, excludedTokens),
    });
  }

  const visibleRowIds = new Set(rows.map((row) => row.row_id));
  for (const choice of extraChoices) {
    if (visibleRowIds.has(choice.rowId)) {
      continue;
    }
    if (activeAssignableCategory(categoriesById, choice.categoryId) === undefined) {
      continue;
    }
    sources.set(choice.rowId, {
      description: choice.description,
      categoryId: choice.categoryId,
      descriptor: describe(choice.description, excludedTokens),
    });
  }

  if (sources.size === 0) {
    return new Map();
  }

  const suggestions = new Map<string, SameReviewCategorySuggestion>();
  for (const row of rows) {
    if (
      !isCategorisable(row) ||
      row.category_decided ||
      row.selected_category_id !== null ||
      row.suggested_category_id !== null
    ) {
      continue;
    }

    const target = describe(row.description, excludedTokens);
    const matchedCategories = new Set<string>();
    let sourceCount = 0;
    for (const source of sources.values()) {
      if (!sameMerchantFamily(target, source.descriptor)) {
        continue;
      }
      matchedCategories.add(source.categoryId);
      sourceCount++;
    }
    if (matchedCategories.size !== 1) {
      continue;
    }

    const [categoryId] = matchedCategories;
    const category = activeAssignableCategory(categoriesById, categoryId);
    if (category === undefined) {
      continue;
    }
    suggestions.set(row.row_id, {
      categoryId,
      categoryName: category.display_name,
      sourceCount,
    });
  }

  return suggestions;
}
