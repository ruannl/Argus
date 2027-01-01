import { render } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import { bucketDays, TrendLinePlot, trendMaximum } from "@/app/home/trend-chart";
import type { ReportBucket } from "@/lib/server/backend-client";

function bucket(overrides: Partial<ReportBucket> = {}): ReportBucket {
  return {
    start_date: "2026-11-01",
    end_date: "2026-11-07",
    label: "2026-11-01 – 2026-11-07",
    granularity: "week",
    money_in: "0.00",
    money_out: "0.00",
    money_in_share: "0.0",
    money_out_share: "0.0",
    count: 0,
    coverage: "covered",
    money_in_descriptor: {} as ReportBucket["money_in_descriptor"],
    money_out_descriptor: {} as ReportBucket["money_out_descriptor"],
    ...overrides,
  };
}

describe("trendMaximum", () => {
  it("takes the largest single series value across every bucket", () => {
    expect(
      trendMaximum([
        bucket({ money_in: "82354.47", money_out: "10063.18" }),
        bucket({ money_in: "500.63", money_out: "47624.08" }),
      ]),
    ).toBe("82354.47");
  });

  it("returns zero when no bucket has activity", () => {
    expect(trendMaximum([bucket(), bucket({ label: "second" })])).toBe("0.00");
  });
});

describe("bucketDays", () => {
  it("counts both the first and last day", () => {
    expect(bucketDays("2026-11-01", "2026-11-07")).toBe(7);
  });

  it("keeps a clipped final bucket at its real length", () => {
    expect(bucketDays("2026-11-12", "2026-11-15")).toBe(4);
  });

  it("handles a leap February", () => {
    expect(bucketDays("2028-02-01", "2028-02-29")).toBe(29);
  });
});

describe("TrendLinePlot", () => {
  it("draws money in and out series with their own chart colours", () => {
    const { container } = render(
      <TrendLinePlot
        buckets={[
          bucket({
            money_in: "100.00",
            money_out: "40.00",
            money_in_share: "100.0",
            money_out_share: "40.0",
          }),
        ]}
        today="2026-11-15"
      />,
    );

    const series = container.querySelectorAll("g[stroke]");

    expect(series).toHaveLength(2);
    expect(series[0]).toHaveAttribute("stroke", "var(--chart-in)");
    expect(series[1]).toHaveAttribute("stroke", "var(--chart-out)");
    expect(container.querySelectorAll("circle")).toHaveLength(2);

    const averages = container.querySelectorAll("line[data-average]");
    expect(averages).toHaveLength(2);
    expect(averages[0]).toHaveAttribute("stroke", "var(--chart-in)");
    expect(averages[1]).toHaveAttribute("stroke", "var(--chart-out)");
    for (const average of averages) {
      expect(average).toHaveAttribute("stroke-dasharray", "7 5");
    }
    const totals = container.querySelectorAll('span[data-average-total="true"]');
    expect(totals).toHaveLength(2);
    expect(totals[0]).toHaveTextContent("In R 100.00");
    expect(totals[1]).toHaveTextContent("Out R 40.00");
    expect(container.textContent).toContain("Money in average: R 100.00");
    expect(container.textContent).toContain("Money out average: R 40.00");
    expect(container.textContent).toContain("Averages over 1 complete week");
  });

  it("shows the average total on the left for a single series even without a complete bucket", () => {
    const { container } = render(
      <TrendLinePlot
        ariaLabel="Merchant tag trend line chart"
        buckets={[
          bucket({
            start_date: "2026-11-01",
            end_date: "2026-11-21",
            label: "November to date",
            granularity: "month",
            money_in: "50.00",
            money_out: "80.00",
            money_in_share: "62.5",
            money_out_share: "100.0",
            coverage: "partial",
          }),
        ]}
        direction="out"
        today="2026-11-15"
      />,
    );

    const averages = container.querySelectorAll("line[data-average]");
    expect(averages).toHaveLength(1);
    expect(averages[0]).toHaveAttribute("stroke", "var(--chart-out)");
    expect(averages[0]).toHaveAttribute("stroke-dasharray", "7 5");
    expect(container.querySelectorAll('span[data-average-total="true"]')).toHaveLength(1);
    expect(container.querySelector('span[data-average-total="true"]')).toHaveTextContent("R 80.00");
    expect(container.textContent).toContain("Average: R 80.00 · 1 displayed month");
  });

  it("labels the shared scale with its maximum and a zero baseline", () => {
    const { container } = render(
      <TrendLinePlot
        buckets={[
          bucket({
            money_in: "82354.47",
            money_out: "0.00",
            money_in_share: "100.0",
            money_out_share: "0.0",
          }),
        ]}
        today="2026-11-15"
      />,
    );

    expect(container.textContent).toContain("R 82 354.47");
    expect(container.textContent).toContain("R 0.00");
  });

  it("uses the supplied accessible label for the scrollable plot region", () => {
    const { container } = render(
      <TrendLinePlot
        ariaLabel="Merchant tag trend line chart"
        buckets={[bucket()]}
        today="2026-11-15"
      />,
    );

    expect(container.querySelector('[role="region"]')).toHaveAttribute(
      "aria-label",
      "Merchant tag trend line chart",
    );
  });
});
