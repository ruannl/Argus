/** Row counts offered by the import review table, shared by the page and the sign-in return validator. */
export const IMPORT_REVIEW_PAGE_SIZES = [25, 50, 100, 150, 200] as const;

/** Default to the largest supported page so the first view is less likely to hide remaining rows. */
export const DEFAULT_IMPORT_REVIEW_PAGE_SIZE = 200;

export const IMPORT_REVIEW_PAGE_SIZE_VALUES = new Set(
  IMPORT_REVIEW_PAGE_SIZES.map((size) => String(size)),
);

/** Advisory mirror of the backend's literal description-filter scalar bound. */
export const IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS = 200;
