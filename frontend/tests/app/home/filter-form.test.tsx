import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it } from "vitest";

import { testRouter } from "../../../vitest.setup";
import FilterForm from "@/app/home/filter-form";

const account = {
  id: "11111111-1111-1111-1111-111111111111",
  display_name: "Cheque",
  institution: null,
  currency: "ZAR",
  is_archived: false,
  transaction_count: 1,
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

const category = {
  id: "22222222-2222-2222-2222-222222222222",
  display_name: "Groceries",
  kind: "Expense" as const,
  is_system: false,
  is_default: false,
  is_archived: false,
  transaction_count: 1,
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

describe("overview filter form", () => {
  it("uses account checkboxes with institution labels and the archived suffix", () => {
    const bankAccount = {
      ...account,
      id: "55555555-5555-5555-5555-555555555555",
      institution: "Example Bank",
    };
    const otherAccount = {
      ...account,
      id: "33333333-3333-3333-3333-333333333333",
      institution: "Another Bank",
    };
    const archivedAccount = {
      ...account,
      id: "44444444-4444-4444-4444-444444444444",
      display_name: "Old Cheque",
      institution: "Old Bank",
      is_archived: true,
    };
    render(
      <FilterForm
        accounts={[bankAccount, otherAccount, archivedAccount, account]}
        categories={[category]}
        state={{ view: "overview", mode: "salary_cycle" }}
        tags={[]}
      />,
    );

    const group = screen.getByRole("group", { name: "Account" });
    expect(within(group).queryByRole("combobox")).not.toBeInTheDocument();
    expect(within(group).getByRole("checkbox", { name: "Cheque — Example Bank" })).toHaveAttribute(
      "value",
      bankAccount.id,
    );
    expect(within(group).getByRole("checkbox", { name: "Cheque — Another Bank" })).toHaveAttribute(
      "value",
      otherAccount.id,
    );
    expect(within(group).getByRole("checkbox", { name: "Cheque" })).toHaveAttribute(
      "value",
      account.id,
    );
    expect(
      within(group).getByRole("checkbox", { name: "Old Cheque — Old Bank (archived)" }),
    ).toHaveAttribute("value", archivedAccount.id);
  });

  it("selects multiple accounts and canonicalizes them in the address", async () => {
    const user = userEvent.setup();
    const secondAccount = {
      ...account,
      id: "33333333-3333-3333-3333-333333333333",
      display_name: "Savings",
    };
    testRouter.push.mockReset();
    render(
      <FilterForm
        accounts={[account, secondAccount]}
        categories={[category]}
        state={{ view: "categories", mode: "salary_cycle" }}
        tags={[]}
      />,
    );

    await user.click(screen.getByRole("checkbox", { name: "Savings" }));
    await user.click(screen.getByRole("checkbox", { name: "Cheque" }));
    await user.click(screen.getByRole("button", { name: "Apply filters" }));

    expect(testRouter.push).toHaveBeenCalledWith(
      `/home?view=categories&account=${account.id}%2C${secondAccount.id}`,
    );
    expect(testRouter.push.mock.calls[0][0]).not.toContain("category=");
    expect(testRouter.push.mock.calls[0][0]).not.toContain("merchant_tag=");
    expect(testRouter.push.mock.calls[0][0]).not.toContain("direction=");
  });

  it("omits unchecked account choices instead of emitting empty parameters", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    render(
      <FilterForm
        accounts={[account]}
        categories={[category]}
        state={{
          view: "categories",
          mode: "salary_cycle",
          accounts: [account.id],
        }}
        tags={[]}
      />,
    );

    const checkbox = screen.getByRole("checkbox", { name: "Cheque" });
    expect(checkbox).toBeChecked();
    await user.click(checkbox);
    await user.click(screen.getByRole("button", { name: "Apply filters" }));

    expect(testRouter.push).toHaveBeenCalledWith("/home?view=categories");
    expect(testRouter.push.mock.calls[0][0]).not.toContain("account=");
  });

  it("preserves the selected period and clears expansion pages when filters change", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    render(
      <FilterForm
        accounts={[account]}
        categories={[category]}
        state={{
          view: "summary",
          mode: "custom",
          start: "2026-01-01",
          end: "2026-01-31",
          coveragePage: 2,
        }}
        tags={[]}
      />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), category.id);
    await user.click(screen.getByRole("button", { name: "Apply filters" }));

    expect(testRouter.push).toHaveBeenCalledWith(
      `/home?view=summary&mode=custom&start_date=2026-01-01&end_date=2026-01-31&category=${category.id}`,
    );
  });

  it("orders category and tag dropdowns by name", () => {
    const transport = {
      ...category,
      id: "33333333-3333-3333-3333-333333333333",
      display_name: "Transport",
    };
    const archivedBills = {
      ...category,
      id: "44444444-4444-4444-4444-444444444444",
      display_name: "Bills",
      is_archived: true,
    };
    const tag = (id: string, displayName: string) => ({
      id,
      display_name: displayName,
      is_archived: false,
      transaction_count: 0,
      created_at: "2026-01-01T00:00:00Z",
      updated_at: "2026-01-01T00:00:00Z",
    });
    render(
      <FilterForm
        accounts={[account]}
        categories={[transport, archivedBills, category]}
        state={{ view: "overview", mode: "salary_cycle" }}
        tags={[tag("tag-z", "Zoo"), tag("tag-a", "Alpha"), tag("tag-m", "Middle")]}
      />,
    );

    expect(
      within(screen.getByLabelText("Category"))
        .getAllByRole("option")
        .map((option) => option.textContent),
    ).toEqual(["All categories", "Bills (archived)", "Groceries", "Transport"]);
    expect(
      within(screen.getByLabelText("Merchant tag"))
        .getAllByRole("option")
        .map((option) => option.textContent),
    ).toEqual(["All tags", "Untagged", "Alpha", "Middle", "Zoo"]);
  });

  it("disables additional account checkboxes at the selection limit", () => {
    const accounts = Array.from({ length: 21 }, (_, index) => ({
      ...account,
      id: `00000000-0000-0000-0000-${String(index + 1).padStart(12, "0")}`,
      display_name: `Account ${index + 1}`,
    }));
    render(
      <FilterForm
        accounts={accounts}
        categories={[category]}
        state={{
          view: "overview",
          mode: "salary_cycle",
          accounts: accounts.slice(0, 20).map((item) => item.id),
        }}
        tags={[]}
      />,
    );

    expect(screen.getByRole("checkbox", { name: "Account 1" })).toBeChecked();
    expect(screen.getByRole("checkbox", { name: "Account 1" })).toBeEnabled();
    expect(screen.getByRole("checkbox", { name: "Account 21" })).toBeDisabled();
    expect(screen.getByText("Up to 20 accounts can be selected.")).toBeInTheDocument();
  });
});
