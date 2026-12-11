/** Shared styles for the settings tab panels and their tables. */

import { TABLE_CLASS } from "@/components/table-styles";

export const FIELD_CLASS =
  "mt-2 w-full rounded-2xl border border-line bg-page px-4 py-3 text-base text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring";
export const LABEL_CLASS = "text-sm font-semibold text-muted";
export const BUTTON_CLASS =
  "inline-flex items-center justify-center rounded-full border border-line px-4 py-2 text-sm font-bold text-ink transition hover:border-ink";
export const PRIMARY_BUTTON_CLASS =
  "inline-flex items-center justify-center rounded-full bg-ink px-5 py-2.5 text-sm font-bold text-page transition hover:bg-ink-hover";

/** Compact table styles for the Settings management lists. */
export const COMPACT_TABLE_CLASS = `${TABLE_CLASS} text-xs`;
export const COMPACT_TH_CLASS =
  "px-2 py-2 text-xs font-semibold tracking-[0.08em] text-muted uppercase";
export const COMPACT_TD_CLASS = "px-2 py-1.5 align-middle";
/** Narrow icon-only status column; its header text is assistive-only. */
export const STATUS_TH_CLASS = "w-9 px-1 py-2 text-center";
export const STATUS_TD_CLASS = "w-9 px-1 py-1.5 text-center align-middle";
export const COMPACT_ROW_CLASS = "border-b border-line last:border-0";
export const COMPACT_BUTTON_CLASS =
  "inline-flex items-center justify-center rounded-md border border-line px-2 py-1 text-xs font-semibold text-ink transition hover:border-ink disabled:opacity-60";
export const COMPACT_FIELD_CLASS =
  "rounded-lg border border-line bg-page px-2 py-1 text-xs text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring";
export const FILTER_LABEL_CLASS = "text-xs font-semibold text-muted";

export {
  EDITOR_ROW_CLASS,
  EMPTY_STATE_CLASS,
  STATUS_PILL_CLASS,
  TABLE_CLASS,
  TABLE_HEAD_CLASS,
  TABLE_ROW_CLASS,
  TABLE_WRAPPER_CLASS,
  TD_CLASS,
  TH_CLASS,
} from "@/components/table-styles";
