"use client";

import { useState } from "react";

/**
 * Shared client-side paging for the Settings management tables. The backend
 * already returns the complete owned list; filtering and paging stay local so
 * a write never depends on a page cursor.
 */
export function useTablePage<T>(rows: T[], initialPageSize = 10) {
  const [requestedPage, setRequestedPage] = useState(1);
  const [pageSize, setPageSizeState] = useState(initialPageSize);
  const pageCount = Math.max(1, Math.ceil(rows.length / pageSize));
  const page = Math.min(requestedPage, pageCount);
  const start = (page - 1) * pageSize;
  const visible = rows.slice(start, start + pageSize);

  return {
    page,
    pageCount,
    pageSize,
    start,
    end: start + visible.length,
    visible,
    setPage: setRequestedPage,
    resetPage: () => setRequestedPage(1),
    setPageSize: (size: number) => {
      setPageSizeState(size);
      setRequestedPage(1);
    },
  };
}

export const SETTINGS_PAGE_SIZES = [10, 25, 50] as const;

export function SettingsTablePager({
  label,
  page,
  pageCount,
  pageSize,
  start,
  end,
  total,
  onPage,
  onPageSize,
}: {
  label: string;
  page: number;
  pageCount: number;
  pageSize: number;
  start: number;
  end: number;
  total: number;
  onPage: (page: number) => void;
  onPageSize: (pageSize: number) => void;
}) {
  return (
    <div className="mt-2 flex flex-wrap items-center justify-between gap-2 text-xs text-muted">
      <p aria-live="polite">
        {total === 0
          ? `No ${label} match these filters`
          : `Showing ${start + 1}–${end} of ${total} ${label}`}
      </p>
      <div className="flex flex-wrap items-center gap-3">
        <label className="flex items-center gap-1.5">
          Rows per page
          <select
            aria-label={`Rows per page for ${label}`}
            className="rounded-md border border-line bg-page px-1.5 py-1 text-xs text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
            onChange={(event) => onPageSize(Number(event.target.value))}
            value={pageSize}
          >
            {SETTINGS_PAGE_SIZES.map((size) => (
              <option key={size} value={size}>
                {size}
              </option>
            ))}
          </select>
        </label>
        <nav aria-label={`${label} pages`} className="flex items-center gap-2">
          <button
            className="inline-flex items-center justify-center rounded-md border border-line px-2 py-1 text-xs font-semibold text-ink transition hover:border-ink disabled:opacity-50"
            disabled={page <= 1}
            onClick={() => onPage(page - 1)}
            type="button"
          >
            Previous
          </button>
          <span>
            Page {page} of {pageCount}
          </span>
          <button
            className="inline-flex items-center justify-center rounded-md border border-line px-2 py-1 text-xs font-semibold text-ink transition hover:border-ink disabled:opacity-50"
            disabled={page >= pageCount}
            onClick={() => onPage(page + 1)}
            type="button"
          >
            Next
          </button>
        </nav>
      </div>
    </div>
  );
}
