/**
 * Canonical product brand. Every structural brand string (header names, cookie
 * names, page titles, back-links) must derive from these constants so a
 * product rename is mechanical. Marketing prose is not covered here — that
 * lives in `landing-content.ts`.
 */

export const PRODUCT_NAME = "Zargus";

/** Token used inside protocol strings (header names, cookie names). */
export const PRODUCT_TOKEN = "81e1a205-ec1c-4e03-b785-9748db1e7677";

/** Category-plan removal confirmation header; the value is never an authority. */
export const BUDGET_IMPACT_HEADER = `X-${PRODUCT_TOKEN}-Budget-Impact`;
export const OPERATIONAL_HEALTH_CREDENTIAL_HEADER = `X-${PRODUCT_TOKEN}-Operational-Health-Credential`;
export const OPERATIONAL_HEALTH_ASSIGNMENT_HEADER = `X-${PRODUCT_TOKEN}-Operational-Health-Assignment`;
export const OPERATIONAL_HEALTH_CORRELATION_HEADER = `X-${PRODUCT_TOKEN}-Operational-Health-Correlation`;
export const OPERATIONAL_HEALTH_PROBE_HEADER = `X-${PRODUCT_TOKEN}-Operational-Health-Probe`;

/** Lowercase slug for cookie names. */
export const PRODUCT_SLUG = "argus";
