"use client";

import Link from "next/link";

import type { ReportResponse } from "@/lib/server/backend-client";
import type { ReportingState } from "@/lib/reporting-state";
import { formatMoney } from "@/lib/money-format";

import { transactionHref } from "./reporting-links";
import { bucketDays, TrendLinePlot } from "./trend-chart";
import { TREND_RANGES, useTrendRange } from "./trend-range";

export default function TrendPanel({
  report,
  state,
}: {
  report: ReportResponse;
  state: ReportingState;
}) {
  const { range, setRange } = useTrendRange();
  const cycleBuckets = report.salary_cycle_trend ?? [];
  const salaryCycles = state.mode === "salary_cycle" && cycleBuckets.length > 0;
  const buckets = salaryCycles ? cycleBuckets.slice(-range) : (report.trend ?? []);
  if (buckets.length === 0) {
    return null;
  }

  const cycleCount = Math.min(range, cycleBuckets.length);

  return (
    <section
      aria-labelledby="trend-title"
      className="mt-5 rounded-[1.25rem] border border-line bg-surface p-4 card-shadow"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h2 className="text-lg font-semibold text-ink" id="trend-title">
            Trend
          </h2>
          <p className="mt-1 text-xs leading-5 text-muted">
            Lines share one scale from zero, so points compare across buckets. The table carries the
            same values.
          </p>
        </div>
        {salaryCycles ? (
          <div aria-label="Trend range" className="flex flex-wrap gap-1" role="group">
            {TREND_RANGES.map((option) => (
              <button
                aria-pressed={range === option}
                className="rounded-full border border-line px-3 py-1.5 text-xs font-semibold text-ink"
                key={option}
                onClick={() => setRange(option)}
                type="button"
              >
                {option} salary cycles
              </button>
            ))}
          </div>
        ) : null}
      </div>
      {salaryCycles ? (
        <p className="mt-1 text-xs text-muted">
          {`One bucket per salary cycle. Showing the latest ${cycleCount} ${cycleCount === 1 ? "cycle" : "cycles"}.`}
        </p>
      ) : null}
      <TrendLinePlot
        ariaLabel="Trend line chart"
        buckets={buckets}
        direction={state.direction}
        today={report.today}
      />
      <details className="mt-3 rounded-xl border border-line bg-page p-3">
        <summary className="cursor-pointer text-sm font-semibold text-ink">
          Trend as a table
        </summary>
        <div className="mt-2 overflow-x-auto">
          <table className="w-full caption-bottom text-left text-xs">
            <caption className="sr-only">Money in and money out by trend bucket</caption>
            <thead>
              <tr className="text-muted">
                <th scope="col">Bucket</th>
                <th scope="col">Money in</th>
                <th scope="col">Money out</th>
                <th scope="col">Transactions</th>
                <th scope="col">Coverage</th>
              </tr>
            </thead>
            <tbody>
              {buckets.map((bucket) => (
                <tr
                  className="border-t border-line"
                  key={`table-${bucket.start_date}-${bucket.end_date}`}
                >
                  <th className="py-1 font-semibold text-ink" scope="row">
                    {`${bucket.label} · ${bucketDays(bucket.start_date, bucket.end_date)} ${bucket.start_date === bucket.end_date ? "day" : "days"}`}
                  </th>
                  <td className="py-1">
                    <Link
                      className="underline underline-offset-4"
                      href={transactionHref(bucket.money_in_descriptor, state)}
                    >
                      {formatMoney(bucket.money_in)}
                    </Link>
                  </td>
                  <td className="py-1">
                    <Link
                      className="underline underline-offset-4"
                      href={transactionHref(bucket.money_out_descriptor, state)}
                    >
                      {formatMoney(bucket.money_out)}
                    </Link>
                  </td>
                  <td className="py-1">{bucket.count}</td>
                  <td className="py-1">{bucket.coverage}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </section>
  );
}
