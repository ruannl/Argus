import type { ReportBucket } from "@/lib/server/backend-client";
import type { ReportingDirection } from "@/lib/reporting-state";
import { compareMoneyDescending, formatMoney, isZeroAmount, sumMoney } from "@/lib/money-format";

/**
 * Largest single bucket amount. Every trend plot is drawn against this one
 * value so heights compare across buckets rather than within a card.
 */
export function trendMaximum(buckets: ReportBucket[]): string {
  let maximum = "0.00";
  for (const bucket of buckets) {
    if (compareMoneyDescending(bucket.money_in, maximum) < 0) {
      maximum = bucket.money_in;
    }
    if (compareMoneyDescending(bucket.money_out, maximum) < 0) {
      maximum = bucket.money_out;
    }
  }
  return maximum;
}

/** Inclusive day count for a bucket, so clipped edge buckets are visible. */
export function bucketDays(start: string, end: string): number {
  const [startYear, startMonth, startDay] = start.split("-").map(Number);
  const [endYear, endMonth, endDay] = end.split("-").map(Number);
  const elapsed =
    Date.UTC(endYear, endMonth - 1, endDay) - Date.UTC(startYear, startMonth - 1, startDay);
  return Math.round(elapsed / 86_400_000) + 1;
}

function centsOf(value: string): bigint | null {
  const match = /^(-?)(\d+)(?:\.(\d+))?$/.exec(value.trim());
  if (!match) {
    return null;
  }

  const [, sign, whole, fraction = ""] = match;
  let cents = BigInt(whole) * BigInt(100) + BigInt((fraction + "00").slice(0, 2));
  if (fraction.length > 2 && Number(fraction[2]) >= 5) {
    cents += BigInt(1);
  }
  return sign === "-" ? -cents : cents;
}

function shareOfMaximum(amount: string, maximum: string): number {
  const value = centsOf(amount);
  const max = centsOf(maximum);
  if (value === null || max === null || max <= BigInt(0)) {
    return 0;
  }

  const bounded = value < BigInt(0) ? BigInt(0) : value > max ? max : value;
  return Number((bounded * BigInt(10_000)) / max) / 100;
}

const SERIES = [
  { direction: "in", label: "Money in", color: "var(--chart-in)" },
  { direction: "out", label: "Money out", color: "var(--chart-out)" },
] as const;

function isCompleteCoveredBucket(bucket: ReportBucket, today: string): boolean {
  if (bucket.coverage !== "covered" || bucket.end_date >= today) {
    return false;
  }
  if (bucket.granularity === "month") {
    if (!bucket.start_date.endsWith("-01")) {
      return false;
    }
    const [year, month] = bucket.start_date.split("-").map(Number);
    return bucket.end_date === new Date(Date.UTC(year, month, 0)).toISOString().slice(0, 10);
  }
  if (bucket.granularity === "week") {
    return bucketDays(bucket.start_date, bucket.end_date) === 7;
  }
  return bucket.granularity === "salary_cycle";
}

type AverageBuckets = {
  buckets: ReportBucket[];
  complete: boolean;
};

function selectAverageBuckets(buckets: ReportBucket[], today: string): AverageBuckets {
  const complete = buckets.filter((bucket) => isCompleteCoveredBucket(bucket, today));
  return complete.length > 0 ? { buckets: complete, complete: true } : { buckets, complete: false };
}

function averageOfSeries(
  buckets: ReportBucket[],
  direction: "in" | "out",
  maximum: string,
): { amount: string; height: number } {
  // Use exact cents rather than the backend's rounded chart shares.
  const count = BigInt(buckets.length);
  const totalCents =
    centsOf(sumMoney(buckets.map((bucket) => bucket[`money_${direction}`]))) ?? BigInt(0);
  const meanCents = (totalCents + count / BigInt(2)) / count;
  const whole = meanCents / BigInt(100);
  const fraction = (meanCents % BigInt(100)).toString().padStart(2, "0");
  const maximumCents = centsOf(maximum) ?? BigInt(0);
  const scale = maximumCents * count;
  return {
    amount: formatMoney(`${whole}.${fraction}`),
    height: scale === BigInt(0) ? 0 : Number((totalCents * BigInt(10_000)) / scale) / 100,
  };
}

function averageUnit(monthly: boolean, granularity: ReportBucket["granularity"] | null) {
  if (granularity === "salary_cycle") {
    return { singular: "salary cycle", plural: "salary cycles" };
  }
  if (granularity === "week") {
    return { singular: "week", plural: "weeks" };
  }
  if (monthly) {
    return { singular: "month", plural: "months" };
  }
  return { singular: "bucket", plural: "buckets" };
}

function singleAverageLabel(
  selection: AverageBuckets,
  amount: string,
  monthly: boolean,
  granularity: ReportBucket["granularity"] | null,
): string {
  const count = selection.buckets.length;
  const unit = averageUnit(monthly, granularity);
  const plural = count === 1 ? unit.singular : unit.plural;
  if (selection.complete) {
    return monthly
      ? `Monthly average: ${amount} · ${count} complete ${plural}`
      : `Average per ${unit.singular}: ${amount} · ${count} complete ${plural}`;
  }
  return `Average: ${amount} · ${count} displayed ${plural}`;
}

export function TrendLinePlot({
  buckets,
  ariaLabel = "Trend line chart",
  direction,
  today,
}: {
  buckets: ReportBucket[];
  ariaLabel?: string;
  direction?: ReportingDirection;
  today: string;
}) {
  if (buckets.length === 0) {
    return null;
  }

  const maximum = trendMaximum(buckets);
  const series = SERIES.filter(
    (item) => (direction !== "in" && direction !== "out") || direction === item.direction,
  );
  const monthly = buckets.every(
    (bucket) =>
      bucket.granularity === "month" &&
      bucket.start_date.slice(0, 7) === bucket.end_date.slice(0, 7),
  );
  const granularity = buckets.every((bucket) => bucket.granularity === buckets[0].granularity)
    ? buckets[0].granularity
    : null;
  const averageBuckets = selectAverageBuckets(buckets, today);
  const unit = averageUnit(monthly, granularity);
  const averages = series.map((item) => ({
    ...item,
    ...averageOfSeries(averageBuckets.buckets, item.direction, maximum),
  }));
  const averagesByDirection = new Map(averages.map((item) => [item.direction, item]));
  const singleAverage = averages.length === 1 ? averages[0] : null;
  const plots = series.map((item) => {
    const average = averagesByDirection.get(item.direction)!;
    return {
      ...item,
      points: buckets.map((bucket, index) => {
        const amount = bucket[`money_${item.direction}`];
        const zero = isZeroAmount(amount);
        if (bucket.coverage !== "covered" && zero) return null;
        const share = shareOfMaximum(amount, maximum);
        return {
          x: `${((index + 0.5) * 100) / buckets.length}%`,
          y: `${100 - share}%`,
          above: share >= average.height,
          amount,
        };
      }),
    };
  });
  const hasGaps = buckets.some((bucket) => bucket.coverage !== "covered");
  const columnWidth = Math.max(monthly ? 76 : 112, formatMoney(maximum).length * 7 + 8);
  const averageCount = averageBuckets.buckets.length;
  const averagePlural = averageCount === 1 ? unit.singular : unit.plural;
  return (
    <>
      <div className="mt-2 flex flex-wrap items-center gap-x-5 gap-y-1 text-xs text-muted">
        {series.map((item) => (
          <span key={item.direction} className="inline-flex items-center gap-2">
            <span
              aria-hidden="true"
              className="w-6 border-t-[3px]"
              style={{
                borderColor: item.color,
                borderTopStyle: series.length > 1 && item.direction === "in" ? "dashed" : "solid",
              }}
            />
            {item.label}
          </span>
        ))}
        {singleAverage ? (
          <span className="inline-flex items-center gap-2">
            <span
              aria-hidden="true"
              className="w-6 border-t-2 border-dashed"
              style={{ borderColor: singleAverage.color }}
            />
            {singleAverageLabel(averageBuckets, singleAverage.amount, monthly, granularity)}
          </span>
        ) : (
          <>
            {averages.map((item) => (
              <span key={`average-${item.direction}`} className="inline-flex items-center gap-2">
                <span
                  aria-hidden="true"
                  className="w-6 border-t-2 border-dashed"
                  style={{ borderColor: item.color }}
                />
                {`${item.label} average: ${item.amount}`}
              </span>
            ))}
            <span>
              {`Averages over ${averageCount} ${averageBuckets.complete ? "complete" : "displayed"} ${averagePlural}`}
            </span>
          </>
        )}
        {hasGaps && (
          <span>
            * Lines stop at gaps in statement coverage. Isolated points show recorded amounts.
          </span>
        )}
      </div>
      <div
        role="region"
        aria-label={ariaLabel}
        tabIndex={0}
        className="mt-3 overflow-x-auto px-1 pt-7 pb-2"
      >
        <div aria-hidden="true" className="flex gap-3 text-[11px] text-muted">
          <div className="relative flex h-52 shrink-0 flex-col justify-between text-right whitespace-nowrap">
            <span className={averages.some((item) => item.height > 88) ? "invisible" : undefined}>
              {isZeroAmount(maximum) ? "" : formatMoney(maximum)}
            </span>
            {averages.map((item) => (
              <span
                key={`average-label-${item.direction}`}
                data-average-total="true"
                className="absolute right-0 -translate-y-1/2 font-semibold"
                style={{ top: `${100 - item.height}%`, color: item.color }}
              >
                {series.length > 1
                  ? `${item.direction === "in" ? "In" : "Out"} ${item.amount}`
                  : item.amount}
              </span>
            ))}
            <span className={averages.some((item) => item.height < 12) ? "invisible" : undefined}>
              {formatMoney("0.00")}
            </span>
          </div>
          <div className="flex-1" style={{ minWidth: buckets.length * columnWidth }}>
            <div className="relative h-52 border-b border-line">
              {[0, 25, 50, 75].map((top) => (
                <span
                  key={top}
                  className="absolute inset-x-0 border-t border-dashed border-line"
                  style={{ top: `${top}%` }}
                />
              ))}
              <svg className="absolute inset-0 h-full w-full overflow-visible">
                {averages.map((item) => (
                  <line
                    key={`average-${item.direction}`}
                    data-average="true"
                    x1="0"
                    x2="100%"
                    y1={`${100 - item.height}%`}
                    y2={`${100 - item.height}%`}
                    stroke={item.color}
                    strokeWidth="2"
                    strokeDasharray="7 5"
                  />
                ))}
                {plots.map((item) => {
                  const points = item.points;
                  return (
                    <g
                      key={item.direction}
                      stroke={item.color}
                      strokeWidth="2.5"
                      fill="var(--surface)"
                    >
                      {points.map((point, index) => {
                        const previous = points[index - 1];
                        if (
                          !point ||
                          !previous ||
                          buckets[index - 1].coverage !== "covered" ||
                          buckets[index].coverage !== "covered"
                        )
                          return null;
                        return (
                          <line
                            key={buckets[index].start_date}
                            x1={previous.x}
                            y1={previous.y}
                            x2={point.x}
                            y2={point.y}
                            strokeDasharray={
                              series.length > 1 && item.direction === "in" ? "6 4" : undefined
                            }
                          />
                        );
                      })}
                    </g>
                  );
                })}
                {plots.map((item) =>
                  item.points.map((point, index) => {
                    if (!point) return null;
                    const { x, y, above, amount } = point;
                    return (
                      <g key={`${buckets[index].start_date}-${item.direction}`}>
                        <circle
                          cx={x}
                          cy={y}
                          r="4"
                          stroke={item.color}
                          strokeWidth="2.5"
                          fill="var(--surface)"
                        />
                        <text
                          x={x}
                          y={y}
                          dy={above ? -11 : 20}
                          textAnchor="middle"
                          fill={item.color}
                          stroke="var(--surface)"
                          strokeWidth="4"
                          paintOrder="stroke"
                          fontWeight="600"
                        >
                          {formatMoney(amount)}
                        </text>
                      </g>
                    );
                  }),
                )}
              </svg>
            </div>
            <div className="mt-7 flex text-center">
              {buckets.map((bucket) => (
                <span key={bucket.start_date} className="min-w-0 flex-1 px-1">
                  {monthly
                    ? `${bucket.label.slice(0, 3)} ${bucket.start_date.slice(0, 4)}`
                    : bucket.label}
                  {bucket.coverage !== "covered" ? "*" : ""}
                </span>
              ))}
            </div>
          </div>
        </div>
      </div>
    </>
  );
}
