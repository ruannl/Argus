import { Fragment } from "react";

import type {
  BudgetComparison,
  BudgetPlannedRow,
  BudgetSnapshot,
  CategoryGroup,
  CategoryGroupSnapshot,
} from "@/lib/server/backend-client";
import { formatMoney } from "@/lib/money-format";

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

/** The canonical two-decimal amount string for an exact non-negative cent total. */
function amount(total: bigint): string {
  const whole = total / BigInt(100);
  const fraction = (total % BigInt(100)).toString().padStart(2, "0");

  return `${whole.toString()}.${fraction}`;
}

function signedAmount(total: bigint): string {
  const negative = total < BigInt(0);
  const magnitude = negative ? -total : total;

  return `${negative ? "-" : ""}${amount(magnitude)}`;
}

function categoryName(
  plan: BudgetSnapshot,
  categoryId: string,
): { name: string; archived: boolean } {
  const category = plan.categories.find((row) => row.category_id === categoryId);

  return { name: category?.display_name ?? "Category", archived: category?.is_archived ?? false };
}

function recordedSummary(net: bigint, count: bigint): string {
  if (net < BigInt(0)) {
    return `Net refund ${formatMoney(amount(-net))}`;
  }
  if (count === BigInt(0)) {
    return "No recorded spending";
  }

  return net === BigInt(0) ? formatMoney("0.00") : formatMoney(amount(net));
}

function recordedLabel(row: BudgetPlannedRow): string {
  return recordedSummary(cents(row.actual.net_spending), BigInt(row.actual.count));
}

type ChartRow = {
  key: string;
  name: string;
  archived: boolean;
  isGroup: boolean;
  planned: string;
  plannedCents: bigint;
  netCents: bigint;
  recorded: string;
  difference: string;
  members: ChartRow[];
};

function memberChartRow(plan: BudgetSnapshot, row: BudgetPlannedRow): ChartRow {
  const category = categoryName(plan, row.category_id);

  return {
    key: row.category_id,
    name: category.name,
    archived: category.archived,
    isGroup: false,
    planned: row.planned_amount,
    plannedCents: cents(row.planned_amount),
    netCents: cents(row.actual.net_spending),
    recorded: recordedLabel(row),
    difference: row.difference,
    members: [],
  };
}

function groupChartRow(
  plan: BudgetSnapshot,
  group: CategoryGroup,
  members: BudgetPlannedRow[],
): ChartRow {
  let planned = BigInt(0);
  let net = BigInt(0);
  let count = BigInt(0);
  let difference = BigInt(0);
  const memberRows = members.map((row) => {
    const member = memberChartRow(plan, row);
    planned += member.plannedCents;
    net += member.netCents;
    count += BigInt(row.actual.count);
    difference += cents(row.difference);
    return member;
  });

  return {
    key: `group-${group.id}`,
    name: group.display_name,
    archived: false,
    isGroup: true,
    planned: amount(planned),
    plannedCents: planned,
    netCents: net,
    recorded: recordedSummary(net, count),
    difference: signedAmount(difference),
    members: memberRows,
  };
}

/**
 * The standing plan against recorded spending for the selected period. Every bar
 * is drawn on one shared scale, set by the largest planned or recorded amount, so
 * categories are comparable but the top category always fills the track. The
 * filled part is recorded net spending, the remainder is the unspent plan, and
 * spending over the plan extends beyond the bar in the warning colour. A net
 * refund never draws a negative segment. When configured Expense groups are
 * available, one aggregate bar is shown per group with planned categories,
 * summing only those planned members; ungrouped planned categories follow
 * individually. The bars are decorative; the disclosure table carries the same
 * group subtotals and member values for assistive technology.
 */
export default function PlanChart({
  comparison,
  plan,
  categoryGroups = null,
}: {
  comparison: BudgetComparison;
  plan: BudgetSnapshot;
  categoryGroups?: CategoryGroupSnapshot | null;
}) {
  const rows = comparison.planned_rows;
  if (rows.length === 0) {
    return null;
  }

  const configuredGroups = categoryGroups?.groups ?? [];
  const groupById = new Map(configuredGroups.map((group) => [group.id, group]));
  const groupIdByCategory = new Map(
    (categoryGroups?.categories ?? []).map((category) => [category.id, category.group_id]),
  );
  const groupedRows = new Map<string, BudgetPlannedRow[]>();
  const ungroupedRows: BudgetPlannedRow[] = [];
  for (const row of rows) {
    const groupId = groupIdByCategory.get(row.category_id);
    if (groupId && groupById.has(groupId)) {
      const members = groupedRows.get(groupId) ?? [];
      members.push(row);
      groupedRows.set(groupId, members);
    } else {
      ungroupedRows.push(row);
    }
  }
  const hasGroupedRows = configuredGroups.some(
    (group) => (groupedRows.get(group.id)?.length ?? 0) > 0,
  );
  const chartRows: ChartRow[] = hasGroupedRows
    ? [
        ...configuredGroups
          .map((group) => {
            const members = groupedRows.get(group.id);
            return members && members.length > 0 ? groupChartRow(plan, group, members) : null;
          })
          .filter((row): row is ChartRow => row !== null),
        ...ungroupedRows.map((row) => memberChartRow(plan, row)),
      ]
    : rows.map((row) => memberChartRow(plan, row));

  let maximum = BigInt(0);
  for (const row of chartRows) {
    maximum = [
      maximum,
      row.plannedCents,
      row.netCents > BigInt(0) ? row.netCents : BigInt(0),
    ].reduce((left, right) => (right > left ? right : left));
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
        {hasGroupedRows
          ? "Configured Expense groups with planned categories are shown first as group totals over their planned members; ungrouped planned categories follow. "
          : null}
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
        {chartRows.map((row) => {
          const spent = row.netCents > BigInt(0) ? row.netCents : BigInt(0);
          const within = spent < row.plannedCents ? spent : row.plannedCents;
          const over = spent > row.plannedCents ? spent - row.plannedCents : BigInt(0);

          return (
            <li key={row.key}>
              <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1">
                <span className="text-sm font-semibold text-ink">
                  {row.name}
                  {row.isGroup ? " (group)" : row.archived ? " (archived)" : ""}
                </span>
                <span className="text-xs text-muted tabular-nums">
                  Planned {formatMoney(row.planned)} · Recorded {row.recorded}
                </span>
              </div>
              <div aria-hidden="true" className="budget-bar-track mt-1">
                <div
                  className="budget-bar-planned"
                  style={{ width: share(row.plannedCents, maximum) }}
                >
                  <div
                    className={
                      over > BigInt(0) || spent < row.plannedCents
                        ? "budget-bar-actual budget-bar-actual-under"
                        : "budget-bar-actual budget-bar-actual-match"
                    }
                    style={{ width: share(within, row.plannedCents) }}
                  />
                </div>
                {over > BigInt(0) ? (
                  <div
                    className="budget-bar-over"
                    style={{
                      left: share(row.plannedCents, maximum),
                      width: share(over, maximum),
                    }}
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
                <th scope="col">Expense group or category</th>
                <th scope="col">Planned</th>
                <th scope="col">Recorded</th>
                <th scope="col">Difference</th>
              </tr>
            </thead>
            <tbody>
              {chartRows.map((row) => {
                if (!row.isGroup) {
                  return (
                    <tr className="border-t border-line" key={`chart-table-${row.key}`}>
                      <th className="py-1 font-semibold text-ink" scope="row">
                        {row.name}
                        {row.archived ? " (archived)" : ""}
                      </th>
                      <td className="py-1 tabular-nums">{formatMoney(row.planned)}</td>
                      <td className="py-1 tabular-nums">{row.recorded}</td>
                      <td className="py-1 tabular-nums">{formatMoney(row.difference)}</td>
                    </tr>
                  );
                }

                return (
                  <Fragment key={`chart-table-${row.key}`}>
                    <tr className="border-t border-line font-semibold">
                      <th className="py-1 text-ink" scope="row">
                        {row.name} (group)
                      </th>
                      <td className="py-1 tabular-nums">{formatMoney(row.planned)}</td>
                      <td className="py-1 tabular-nums">{row.recorded}</td>
                      <td className="py-1 tabular-nums">{formatMoney(row.difference)}</td>
                    </tr>
                    {row.members.map((member) => (
                      <tr
                        className="border-t border-line text-muted"
                        key={`chart-table-${member.key}`}
                      >
                        <th className="py-1 pl-4 font-normal text-ink" scope="row">
                          <span className="sr-only">{row.name} group:</span> {member.name}
                          {member.archived ? " (archived)" : ""}
                        </th>
                        <td className="py-1 tabular-nums">{formatMoney(member.planned)}</td>
                        <td className="py-1 tabular-nums">{member.recorded}</td>
                        <td className="py-1 tabular-nums">{formatMoney(member.difference)}</td>
                      </tr>
                    ))}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>
      </details>
    </section>
  );
}
