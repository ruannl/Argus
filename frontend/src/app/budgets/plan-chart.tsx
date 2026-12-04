import type {
  BudgetComparison,
  BudgetPlannedRow,
  BudgetSnapshot,
} from "@/lib/server/backend-client";
import { formatMoney, isZeroAmount } from "@/lib/money-format";

function cents(value: string): bigint {
  const negative = value.startsWith("-");
  const body = negative ? value.slice(1) : value;
  const [whole, fraction = ""] = body.split(".");
  const amount = BigInt(whole) * BigInt(100) + BigInt((fraction + "00").slice(0, 2));

  return negative ? -amount : amount;
}

/** A display-only percentage of the chart's shared maximum, floored to 0.01%. */
function share(value: bigint, total: bigint): string {
  if (value <= BigInt(0) || total <= BigInt(0)) {
    return "0%";
  }
  const basis = (value * BigInt(10_000)) / total;

  return `${Number(basis) / 100}%`;
}

/** The canonical two-decimal amount string for an exact cent total. */
function amount(total: bigint): string {
  const whole = total / BigInt(100);
  const fraction = (total % BigInt(100)).toString().padStart(2, "0");

  return `${whole.toString()}.${fraction}`;
}

function categoryName(
  plan: BudgetSnapshot,
  categoryId: string,
): { name: string; archived: boolean } {
  const category = plan.categories.find((row) => row.category_id === categoryId);

  return { name: category?.display_name ?? "Category", archived: category?.is_archived ?? false };
}

function recordedLabel(row: BudgetPlannedRow): string {
  const net = row.actual.net_spending;
  if (net.startsWith("-")) {
    return `Net refund ${formatMoney(net.slice(1))}`;
  }
  if (BigInt(row.actual.count) === BigInt(0)) {
    return "No recorded spending";
  }

  return isZeroAmount(net) ? formatMoney("0.00") : formatMoney(net);
}

/**
 * The standing plan against recorded spending for the selected period. Every bar
 * is drawn on one shared scale, set by the largest planned or recorded amount, so
 * categories are comparable but the top category always fills the track. The
 * filled part is recorded net spending, the remainder is the unspent plan, and
 * spending over the plan extends beyond the bar in the warning colour. A net
 * refund never draws a negative segment. The bars are decorative; the disclosure
 * table carries the same values for assistive technology.
 */
export default function PlanChart({
  comparison,
  plan,
}: {
  comparison: BudgetComparison;
  plan: BudgetSnapshot;
}) {
  const rows = comparison.planned_rows;
  if (rows.length === 0) {
    return null;
  }

  let maximum = BigInt(0);
  for (const row of rows) {
    const planned = cents(row.planned_amount);
    const net = cents(row.actual.net_spending);
    maximum = [maximum, planned, net > BigInt(0) ? net : BigInt(0)].reduce((left, right) =>
      right > left ? right : left,
    );
  }
  if (maximum <= BigInt(0)) {
    maximum = BigInt(1);
  }

  return (
    <section
      aria-labelledby="budget-chart-title"
      className="mt-3 rounded-[1.25rem] border border-line bg-surface p-4"
    >
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h3 className="text-lg font-semibold text-ink" id="budget-chart-title">
          Planned versus recorded
        </h3>
        <p className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
          Selected period · all accounts
        </p>
      </div>
      <p className="mt-1 text-xs leading-5 text-muted">
        Every bar shares one scale so categories stay comparable. The scale runs from R 0.00 to{" "}
        {formatMoney(amount(maximum))}, the largest planned or recorded amount, so the longest bar
        always spans the full track and raising the largest amount changes this scale rather than
        its bar. The filled part is recorded net spending, green while the plan is covered, blue
        when it matches the plan exactly, and only the amount beyond the plan in red; the rest is
        unspent plan. A net refund draws no fill.
      </p>
      <div
        aria-hidden="true"
        className="mt-2 flex items-baseline justify-between border-b border-line pb-1 text-xs font-semibold tracking-[0.08em] text-muted tabular-nums uppercase"
      >
        <span>R 0.00</span>
        <span>Scale {formatMoney(amount(maximum))}</span>
      </div>

      <ul className="mt-3 space-y-3">
        {rows.map((row) => {
          const category = categoryName(plan, row.category_id);
          const planned = cents(row.planned_amount);
          const net = cents(row.actual.net_spending);
          const spent = net > BigInt(0) ? net : BigInt(0);
          const within = spent < planned ? spent : planned;
          const over = spent > planned ? spent - planned : BigInt(0);

          return (
            <li key={row.category_id}>
              <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1">
                <span className="text-sm font-semibold text-ink">
                  {category.name}
                  {category.archived ? " (archived)" : ""}
                </span>
                <span className="text-xs text-muted tabular-nums">
                  Planned {formatMoney(row.planned_amount)} · Recorded {recordedLabel(row)}
                </span>
              </div>
              <div aria-hidden="true" className="budget-bar-track mt-1">
                <div className="budget-bar-planned" style={{ width: share(planned, maximum) }}>
                  <div
                    className={
                      over > BigInt(0) || spent < planned
                        ? "budget-bar-actual budget-bar-actual-under"
                        : "budget-bar-actual budget-bar-actual-match"
                    }
                    style={{ width: share(within, planned) }}
                  />
                </div>
                {over > BigInt(0) ? (
                  <div
                    className="budget-bar-over"
                    style={{ left: share(planned, maximum), width: share(over, maximum) }}
                  />
                ) : null}
              </div>
            </li>
          );
        })}
      </ul>

      <details className="mt-3 rounded-xl border border-line bg-page p-2">
        <summary className="cursor-pointer text-xs font-semibold text-ink">
          View planned versus recorded as a table
        </summary>
        <div className="mt-2 overflow-x-auto">
          <table className="w-full caption-bottom text-left text-xs">
            <caption className="sr-only">
              Planned versus recorded, with the same values as the bars
            </caption>
            <thead>
              <tr className="text-muted">
                <th scope="col">Category</th>
                <th scope="col">Planned</th>
                <th scope="col">Recorded</th>
                <th scope="col">Difference</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((row) => {
                const category = categoryName(plan, row.category_id);

                return (
                  <tr className="border-t border-line" key={`chart-table-${row.category_id}`}>
                    <th className="py-1 font-semibold text-ink" scope="row">
                      {category.name}
                      {category.archived ? " (archived)" : ""}
                    </th>
                    <td className="py-1 tabular-nums">{formatMoney(row.planned_amount)}</td>
                    <td className="py-1 tabular-nums">{recordedLabel(row)}</td>
                    <td className="py-1 tabular-nums">{formatMoney(row.difference)}</td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </details>
    </section>
  );
}
