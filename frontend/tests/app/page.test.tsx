import { render, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import Home from "@/app/page";
import { PRODUCT_NAME } from "@/lib/brand";
import {
  AUDIENCE_OUTCOME_DETAIL,
  AUDIENCE_OUTCOME_LEAD,
  FEATURE_HIGHLIGHTS,
  FORBIDDEN_UI_PHRASES,
  HOW_IT_WORKS_STEPS,
  LANDING_EXAMPLE,
  PRIMARY_CTA_LABEL,
  PRODUCT_TAGLINE,
  STATUS_EXAMPLE,
} from "@/lib/landing-content";

function displayedRand(value: string | null): number {
  const match = /^([−-])?R([\d,]+)$/.exec(value?.trim() ?? "");
  if (!match) {
    throw new Error(`Expected a displayed whole-rand amount, received ${value}`);
  }
  const magnitude = Number(match[2].replace(/,/g, ""));
  return match[1] ? -magnitude : magnitude;
}

describe("landing page", () => {
  it("presents the Zargus finance story and tagline", () => {
    render(<Home />);

    expect(screen.getByRole("img", { name: PRODUCT_NAME })).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { level: 1, name: AUDIENCE_OUTCOME_LEAD }),
    ).toBeInTheDocument();
    expect(screen.getByText(PRODUCT_TAGLINE)).toBeInTheDocument();
    expect(screen.getByText(AUDIENCE_OUTCOME_DETAIL)).toBeInTheDocument();

    for (const feature of FEATURE_HIGHLIGHTS) {
      expect(screen.getByRole("heading", { level: 3, name: feature.heading })).toBeInTheDocument();
    }

    for (const step of HOW_IT_WORKS_STEPS) {
      expect(screen.getByText(step)).toBeInTheDocument();
    }

    expect(screen.getByText(STATUS_EXAMPLE)).toBeInTheDocument();
    expect(screen.getByText("Example: November 2026")).toBeInTheDocument();
    expect(screen.getByText("Spending by category · complete")).toBeInTheDocument();
    expect(screen.getByText(/Zargus does not connect to your bank/)).toBeInTheDocument();
    expect(
      screen.getByText(/grocery transactions shown sum to the Groceries category total/),
    ).toBeInTheDocument();

    for (const category of LANDING_EXAMPLE.categories) {
      expect(screen.getByText(category.name, { exact: true })).toBeInTheDocument();
    }
    expect(screen.getByText("R24,000", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R17,350", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R6,650", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R8,900", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R2,480", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R1,650", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("R4,320", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("−R1,460", { exact: true })).toBeInTheDocument();
    expect(screen.getByText("−R1,020", { exact: true })).toBeInTheDocument();
  });

  it("points the primary call to action at registration", () => {
    render(<Home />);

    const hero = screen.getByRole("region", { name: AUDIENCE_OUTCOME_LEAD });
    const cta = within(hero).getByRole("link", { name: PRIMARY_CTA_LABEL });
    expect(cta).toHaveAttribute("href", "/register");
  });

  it("uses only invented example values that reconcile exactly", () => {
    const { container } = render(<Home />);
    const example = container.querySelector('[data-testid="landing-example"]');
    expect(example).not.toBeNull();
    if (!example) {
      throw new Error("The homepage must render its labelled invented example.");
    }

    const displayedTotals = Array.from(example.querySelectorAll(".landing-totals dd")).map(
      (value) => displayedRand(value.textContent),
    );
    const categoryRows = Array.from(example.querySelectorAll(".landing-category-list li"));
    const displayedCategories = categoryRows.map((row) => ({
      name: row.querySelector("span")?.textContent?.trim(),
      value: displayedRand(row.querySelector("strong")?.textContent ?? null),
    }));
    const displayedTransactions = Array.from(
      example.querySelectorAll(".landing-transaction-list strong"),
    ).map((value) => displayedRand(value.textContent));

    const expectedMoneyOut = LANDING_EXAMPLE.categories.reduce(
      (sum, category) => sum + category.value,
      0,
    );
    expect(displayedTotals).toEqual([
      LANDING_EXAMPLE.moneyIn,
      expectedMoneyOut,
      LANDING_EXAMPLE.moneyIn - expectedMoneyOut,
    ]);
    expect(displayedTotals).toEqual([24_000, 17_350, 6_650]);
    expect(displayedTotals[0] - displayedTotals[1]).toBe(displayedTotals[2]);
    expect(displayedCategories).toEqual(
      LANDING_EXAMPLE.categories.map((category) => ({
        name: category.name,
        value: category.value,
      })),
    );
    expect(displayedCategories.map((category) => category.value)).toEqual([
      8_900, 2_480, 1_650, 4_320,
    ]);
    expect(displayedCategories.reduce((sum, category) => sum + category.value, 0)).toBe(
      displayedTotals[1],
    );

    const groceryCategory = LANDING_EXAMPLE.categories.find(
      (category) => "transactions" in category,
    );
    expect(groceryCategory).toBeDefined();
    if (!groceryCategory || !("transactions" in groceryCategory)) {
      throw new Error("The invented grocery category must contain its matching transactions.");
    }
    expect(displayedTransactions).toEqual(groceryCategory.transactions.map(({ value }) => value));
    expect(displayedTransactions).toEqual([-1_460, -1_020]);
    expect(Math.abs(displayedTransactions.reduce((sum, amount) => sum + amount, 0))).toBe(
      displayedCategories.find((category) => category.name === groceryCategory.name)?.value,
    );

    const maxCategoryAmount = Math.max(...displayedCategories.map((category) => category.value));
    const visibleBarWidths = Array.from(
      example.querySelectorAll(".landing-category-track > span"),
    ).map((bar) => Number.parseFloat((bar as HTMLElement).style.getPropertyValue("--bar-width")));
    expect(visibleBarWidths).toHaveLength(displayedCategories.length);
    for (const [index, category] of displayedCategories.entries()) {
      expect(visibleBarWidths[index]).toBeCloseTo((category.value / maxCategoryAmount) * 100, 1);
    }
  });

  it("keeps the existing header account routes", () => {
    render(<Home />);

    const cta = screen.getAllByRole("link", { name: PRIMARY_CTA_LABEL });
    expect(cta).toHaveLength(2);
    expect(cta[0]).toHaveAttribute("href", "/register");
    expect(cta[1]).toHaveAttribute("href", "/register");
    expect(screen.getByRole("navigation", { name: "Account" })).toContainElement(
      screen.getByRole("link", { name: "Log in" }),
    );
  });

  it("does not render conversion or unsupported-claim language", () => {
    render(<Home />);

    const renderedText = document.body.textContent ?? "";
    for (const phrase of FORBIDDEN_UI_PHRASES) {
      expect(renderedText).not.toContain(phrase);
    }
  });
});
