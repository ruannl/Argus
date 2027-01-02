/** Row counts offered by the import review table, shared by the page and the sign-in return validator. */
export const IMPORT_REVIEW_PAGE_SIZES = [25, 50, 100, 150, 200] as const;

/** Default to the largest supported page so the first view is less likely to hide remaining rows. */
export const DEFAULT_IMPORT_REVIEW_PAGE_SIZE = 200;

export const IMPORT_REVIEW_PAGE_SIZE_VALUES = new Set(
  IMPORT_REVIEW_PAGE_SIZES.map((size) => String(size)),
);

/** Advisory mirror of the backend's literal description-filter scalar bound. */
export const IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS = 200;

/** Customer-facing format name for a stored statement source kind. */
export function importSourceKindLabel(kind: string): string {
  if (kind === "standard_bank_pdf") return "Standard Bank PDF";
  if (kind === "fnb_credit_card_pdf") return "FNB Private Wealth Credit Card PDF";
  if (kind === "fnb_cheque_pdf") return "FNB Fusion Private Wealth Cheque PDF";
  if (kind === "generic_csv") return "Generic CSV";
  if (kind === "fnb_csv" || kind === "fnb_zip") return "FNB CSV or ZIP";
  return "statement";
}

/** Customer-facing explanation of a stored reconciliation pending reason. */
export function reconciliationPendingText(pending: string): string {
  switch (pending) {
    case "changed":
      return "The available saved purchases or their details changed. Any earlier choice for this row was cleared. Compare again and choose explicitly before importing.";
    case "claimed":
      return "A possible match was claimed by or released from another row. Decide whether to match a saved purchase, keep this row separate or skip it.";
    case "ambiguous":
      return "More than one saved purchase could be this event. Choose one match, keep this row separate or skip it.";
    case "description":
      return "The saved description is unavailable, so this row also needs a description-match decision. Skip it, include it as a distinct purchase, or replace the saved description; including it as distinct also needs an explicit cross-format separate choice when comparison candidates exist.";
    case "previous":
      return "This file was reviewed before. Choose again explicitly; no earlier choice was copied.";
    case "correction_exact":
      return "This row is now already represented by an exact saved occurrence. Review the earlier decision and explicitly accept exact protection or skip the row.";
    case "legacy":
      return "This review was created before comparison decisions were recorded. Confirm the saved comparison choice explicitly.";
    default:
      return "A decision is required. Choose explicitly before importing.";
  }
}

/** Customer-facing explanation of an earlier committed decision on this row. */
export function reconciliationPreviousText(previous: string): string {
  switch (previous) {
    case "match":
      return "An earlier upload confirmed this row as a match to a saved purchase.";
    case "separate":
      return "An earlier upload kept this row separate as a new purchase.";
    case "skip":
      return "An earlier upload skipped this row.";
    case "group":
      return "An earlier upload had indistinguishable copies for these rows.";
    case "conflict":
      return "Earlier uploads recorded conflicting decisions for these rows.";
    default:
      return "An earlier upload recorded a decision for this row.";
  }
}
