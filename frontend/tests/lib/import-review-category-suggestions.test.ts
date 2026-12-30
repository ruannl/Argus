import { describe, expect, it } from "vitest";
import {
  sameReviewCategorySuggestions,
  type ReviewCategoryOption,
  type ReviewCategorySuggestionRow,
} from "@/lib/import-review-category-suggestions";

const categories: ReviewCategoryOption[] = [
  { id: "groceries", display_name: "Groceries", kind: "Expense", is_archived: false },
  { id: "travel", display_name: "Travel", kind: "Expense", is_archived: false },
  { id: "archived", display_name: "Archived", kind: "Expense", is_archived: true },
  { id: "uncategorised", display_name: "Uncategorised", kind: "Uncategorised", is_archived: false },
];
const categoriesById = new Map(categories.map((category) => [category.id, category]));

function row(
  overrides: Partial<ReviewCategorySuggestionRow> & { row_id: string; description: string },
): ReviewCategorySuggestionRow {
  return {
    transaction_date: "2026-08-25",
    amount: "-10.00",
    validation_codes: [],
    duplicate_state: "none",
    override: false,
    within_file_state: "none",
    skip: false,
    suggested_category_id: null,
    selected_category_id: null,
    category_decided: false,
    ...overrides,
  };
}

describe("same-review category suggestions", () => {
  it("suggests an explicit category for a similar Woolworths row", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "WOOLWORTHS 410586*6466 22 AUG",
        selected_category_id: "groceries",
        category_decided: true,
      }),
      row({
        row_id: "row-2",
        description: "WOOLWORTHS 410586*6466 24 AUG",
      }),
    ];

    const suggestions = sameReviewCategorySuggestions(rows, categoriesById);

    expect(suggestions.get("row-2")).toEqual({
      categoryId: "groceries",
      categoryName: "Groceries",
      sourceCount: 1,
    });
    expect(suggestions.has("row-1")).toBe(false);
  });

  it("matches compound merchant families such as Spar and SuperSpar", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "SPAR MENLYN",
        selected_category_id: "groceries",
        category_decided: true,
      }),
      row({ row_id: "row-2", description: "SUPERSPAR DELY ROAD" }),
    ];

    expect(sameReviewCategorySuggestions(rows, categoriesById).get("row-2")).toEqual({
      categoryId: "groceries",
      categoryName: "Groceries",
      sourceCount: 1,
    });
  });

  it("does not match unrelated merchants, lookalikes or generic prefixes", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "SPAR MENLYN",
        selected_category_id: "groceries",
        category_decided: true,
      }),
      row({ row_id: "row-2", description: "SPARKLES STATIONERY" }),
      row({ row_id: "row-3", description: "WOOLWORTHS FOOD MENLYN" }),
      row({
        row_id: "row-4",
        description: "CARD PURCHASE ONE",
        selected_category_id: "travel",
        category_decided: true,
      }),
      row({ row_id: "row-5", description: "CARD PAYMENT OTHER MERCHANT" }),
    ];

    const suggestions = sameReviewCategorySuggestions(rows, categoriesById);

    expect(suggestions.has("row-2")).toBe(false);
    expect(suggestions.has("row-3")).toBe(false);
    expect(suggestions.has("row-5")).toBe(false);
  });

  it("does not suggest when similar explicit rows disagree", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "WOOLWORTHS ROSEBANK",
        selected_category_id: "groceries",
        category_decided: true,
      }),
      row({
        row_id: "row-2",
        description: "WOOLWORTHS SANDTON",
        selected_category_id: "travel",
        category_decided: true,
      }),
      row({ row_id: "row-3", description: "WOOLWORTHS MENLYN" }),
    ];

    expect(sameReviewCategorySuggestions(rows, categoriesById).has("row-3")).toBe(false);
  });

  it("ignores untouched suggestions, cleared, skipped, invalid and archived choices", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "WOOLWORTHS ROSEBANK",
        suggested_category_id: "groceries",
        selected_category_id: "groceries",
        category_decided: false,
      }),
      row({
        row_id: "row-2",
        description: "WOOLWORTHS SANDTON",
        selected_category_id: null,
        category_decided: true,
      }),
      row({
        row_id: "row-3",
        description: "WOOLWORTHS MENLYN",
        selected_category_id: "groceries",
        category_decided: true,
        skip: true,
      }),
      row({
        row_id: "row-4",
        description: "WOOLWORTHS FOURWAYS",
        selected_category_id: "archived",
        category_decided: true,
      }),
      row({
        row_id: "row-5",
        description: "WOOLWORTHS CENTURION",
        selected_category_id: "uncategorised",
        category_decided: true,
      }),
      row({ row_id: "row-6", description: "WOOLWORTHS PRETORIA" }),
    ];

    expect(sameReviewCategorySuggestions(rows, categoriesById).size).toBe(0);
  });

  it("uses explicit choices carried from another review page", () => {
    const rows = [row({ row_id: "row-2", description: "WOOLWORTHS 410586*6466 24 AUG" })];

    const suggestions = sameReviewCategorySuggestions(rows, categoriesById, [
      {
        rowId: "row-1",
        description: "WOOLWORTHS 410586*6466 22 AUG",
        categoryId: "groceries",
      },
    ]);

    expect(suggestions.get("row-2")).toEqual({
      categoryId: "groceries",
      categoryName: "Groceries",
      sourceCount: 1,
    });
  });

  it("uses substantive merchant tokens instead of shared POS Purchase framing", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "POS Purchase 10.00 Opencode Monthly",
        selected_category_id: "travel",
        category_decided: true,
      }),
      row({ row_id: "row-2", description: "POS Purchase 10.00 Woolworths" }),
      row({ row_id: "row-3", description: "POS Purchase 10.00 Opencode Pro" }),
    ];

    const suggestions = sameReviewCategorySuggestions(rows, categoriesById);

    expect(suggestions.has("row-2")).toBe(false);
    expect(suggestions.get("row-3")).toEqual({
      categoryId: "travel",
      categoryName: "Travel",
      sourceCount: 1,
    });
  });

  it("produces no suggestion when a description contains only generic banking words", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "POS PURCHASE 111",
        selected_category_id: "travel",
        category_decided: true,
      }),
      row({ row_id: "row-2", description: "POS PURCHASE 222" }),
    ];

    expect(sameReviewCategorySuggestions(rows, categoriesById).size).toBe(0);
  });

  it("honours excluded keywords without dropping genuine same-merchant matches", () => {
    const rows = [
      row({
        row_id: "row-1",
        description: "MAGTAPE WOOLWORTHS SANDTON",
        selected_category_id: "groceries",
        category_decided: true,
      }),
      row({ row_id: "row-2", description: "MAGTAPE WOOLWORTHS ROSEBANK" }),
      row({ row_id: "row-3", description: "MAGTAPE SPAR MENLYN" }),
    ];
    const excluded = new Set(["magtape"]);

    const withoutExclusions = sameReviewCategorySuggestions(rows, categoriesById);
    expect(withoutExclusions.has("row-3")).toBe(true);

    const suggestions = sameReviewCategorySuggestions(rows, categoriesById, [], excluded);
    expect(suggestions.get("row-2")).toEqual({
      categoryId: "groceries",
      categoryName: "Groceries",
      sourceCount: 1,
    });
    expect(suggestions.has("row-3")).toBe(false);
  });
});
