/** Row counts offered by the import review table, shared by the page and the sign-in return validator. */
export const IMPORT_REVIEW_PAGE_SIZES = [25, 50, 100, 150, 200] as const;

export const DEFAULT_IMPORT_REVIEW_PAGE_SIZE = 50;

export const IMPORT_REVIEW_PAGE_SIZE_VALUES = new Set(
  IMPORT_REVIEW_PAGE_SIZES.map((size) => String(size)),
);
