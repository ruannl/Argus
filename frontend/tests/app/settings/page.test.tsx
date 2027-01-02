import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { UserEvent } from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  listFinancialAccounts: vi.fn(),
  listCategories: vi.fn(),
  listCategoryGroups: vi.fn(),
  listMerchantAliases: vi.fn(),
  listMerchantTags: vi.fn(),
  listSuggestionExclusions: vi.fn(),
}));

vi.mock("@/lib/server/category-group-actions", () => ({
  applySuggestedCategoryGroupAction: vi.fn(),
  createCategoryGroupAction: vi.fn(),
  deleteCategoryGroupAction: vi.fn(),
  reloadCategoryGroupsAction: vi.fn(),
  renameCategoryGroupAction: vi.fn(),
  setCategoryGroupMembershipAction: vi.fn(),
}));

vi.mock("@/lib/server/alias-actions", () => ({
  createAliasAction: vi.fn(),
  deleteAliasAction: vi.fn(),
  updateAliasAction: vi.fn(),
}));

vi.mock("@/lib/server/suggestion-exclusion-actions", () => ({
  createSuggestionExclusionAction: vi.fn(),
  deleteSuggestionExclusionAction: vi.fn(),
  updateSuggestionExclusionAction: vi.fn(),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  archiveAccountAction: vi.fn(),
  archiveCategoryAction: vi.fn(),
  archiveMerchantTagAction: vi.fn(),
  createAccountAction: vi.fn(),
  createCategoryAction: vi.fn(),
  createMerchantTagAction: vi.fn(),
  deleteCategoryAction: vi.fn(),
  deleteMerchantTagAction: vi.fn(),
  getCategoryBudgetImpactAction: vi.fn(),
  renameAccountAction: vi.fn(),
  restoreAccountAction: vi.fn(),
  restoreCategoryAction: vi.fn(),
  restoreMerchantTagAction: vi.fn(),
  updateAccountInstitutionAction: vi.fn(),
  updateCategoryAction: vi.fn(),
  updateMerchantTagAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import SettingsPage from "@/app/settings/page";
import { clearCategoryMutationNotice } from "@/app/settings/category-mutation-notice";
import { auth } from "@/auth";
import {
  getCurrentAccount,
  listCategories,
  listCategoryGroups,
  listFinancialAccounts,
  listMerchantAliases,
  listMerchantTags,
  listSuggestionExclusions,
} from "@/lib/server/backend-client";
import {
  archiveCategoryAction,
  createAccountAction,
  createMerchantTagAction,
  deleteCategoryAction,
  getCategoryBudgetImpactAction,
  updateCategoryAction,
} from "@/lib/server/finance-actions";
import {
  applySuggestedCategoryGroupAction,
  createCategoryGroupAction,
  deleteCategoryGroupAction,
  reloadCategoryGroupsAction,
  setCategoryGroupMembershipAction,
} from "@/lib/server/category-group-actions";
import { deleteAliasAction } from "@/lib/server/alias-actions";
import {
  createSuggestionExclusionAction,
  deleteSuggestionExclusionAction,
  updateSuggestionExclusionAction,
} from "@/lib/server/suggestion-exclusion-actions";

const account = {
  id: "account-id",
  email: "customer@example.test",
  email_verified: true,
  subscriber_active: true,
  subscription_started_at: "2030-01-01T00:00:00Z",
  next_billing_at: null,
  lifetime: false,
  admin: true,
};

const activeAccount = {
  id: "account-active",
  display_name: "Cheque",
  institution: "FNB",
  currency: "ZAR",
  is_archived: false,
  transaction_count: 4,
  created_at: "2026-01-01T00:00:00.0000000Z",
  updated_at: "2026-01-01T00:00:00.0000000Z",
};

const archivedAccount = {
  ...activeAccount,
  id: "account-archived",
  display_name: "Old card",
  institution: null,
  is_archived: true,
  transaction_count: 0,
};

const systemCategory = {
  id: "category-system",
  display_name: "Uncategorised",
  kind: "Uncategorised" as const,
  is_system: true,
  is_default: true,
  is_archived: false,
  transaction_count: 0,
  created_at: "2026-01-01T00:00:00.0000000Z",
  updated_at: "2026-01-01T00:00:00.0000000Z",
};

const groceries = {
  id: "category-groceries",
  display_name: "Groceries",
  kind: "Expense" as const,
  is_system: false,
  is_default: true,
  is_archived: false,
  transaction_count: 2,
  created_at: "2026-01-01T00:00:00.0000000Z",
  updated_at: "2026-01-01T00:00:00.0000000Z",
};

const travel = {
  ...groceries,
  id: "category-travel",
  display_name: "Travel",
  is_archived: true,
  transaction_count: 0,
};

const woolworths = {
  id: "tag-woolworths",
  display_name: "Woolworths",
  is_archived: false,
  transaction_count: 2,
  created_at: "2026-01-01T00:00:00.0000000Z",
  updated_at: "2026-01-01T00:00:00.0000000Z",
};

const pharmacyAlias = {
  id: "alias-id",
  display_alias: "apteek",
  merchant_tag_id: "tag-id",
  tag_display_name: "Serene Pharmacy",
  category_id: "category-id",
  category_display_name: "Health",
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

const transportGroup = {
  id: "11111111-1111-4111-8111-111111111111",
  display_name: "Transport",
};

const suggestedGroups = [
  {
    display_name: "Transport",
    already_exists: true,
    categories: ["Fuel", "Public transport and rides", "Vehicle maintenance", "Parking and tolls"],
  },
  {
    display_name: "Health",
    already_exists: false,
    categories: ["Medical aid", "Medical insurance", "Medical expenses"],
  },
  {
    display_name: "Insurance",
    already_exists: false,
    categories: ["Short-term insurance", "Life and funeral cover"],
  },
];

const groupSnapshot = {
  revision: "2",
  groups: [transportGroup],
  categories: [
    {
      id: groceries.id,
      display_name: groceries.display_name,
      is_archived: false,
      group_id: transportGroup.id,
    },
    {
      id: travel.id,
      display_name: travel.display_name,
      is_archived: true,
      group_id: null,
    },
  ],
  suggested_groups: suggestedGroups,
};

const duplicateGroupSnapshot = {
  ...groupSnapshot,
  revision: "3",
  groups: [
    transportGroup,
    { id: "22222222-2222-4222-8222-222222222222", display_name: "Essentials" },
  ],
};

function manyCategorySnapshot() {
  return {
    revision: "2",
    groups: [transportGroup],
    categories: Array.from({ length: 13 }, (_, index) => {
      const number = String(index + 1).padStart(2, "0");
      return {
        id: `10000000-0000-4000-8000-${number.padStart(12, "0")}`,
        display_name: `Category ${number}`,
        is_archived: index === 12,
        group_id: index === 0 ? transportGroup.id : null,
      };
    }),
    suggested_groups: [],
  };
}

function manyAccounts() {
  return Array.from({ length: 12 }, (_, index) => {
    const number = String(index + 1).padStart(2, "0");
    return {
      ...activeAccount,
      id: `20000000-0000-4000-8000-${number.padStart(12, "0")}`,
      display_name: `Account ${number}`,
      is_archived: index === 11,
    };
  });
}

function manyCategories() {
  return Array.from({ length: 12 }, (_, index) => {
    const number = String(index + 1).padStart(2, "0");
    return {
      ...groceries,
      id: `30000000-0000-4000-8000-${number.padStart(12, "0")}`,
      display_name: `Managed ${number}`,
      kind: index === 11 ? ("Income" as const) : ("Expense" as const),
      is_archived: index === 10,
    };
  });
}

function manyTags() {
  return Array.from({ length: 12 }, (_, index) => {
    const number = String(index + 1).padStart(2, "0");
    return {
      ...woolworths,
      id: `40000000-0000-4000-8000-${number.padStart(12, "0")}`,
      display_name: `Shop ${number}`,
      is_archived: index === 11,
    };
  });
}

function manyAliases() {
  return Array.from({ length: 12 }, (_, index) => {
    const number = String(index + 1).padStart(2, "0");
    return {
      ...pharmacyAlias,
      id: `50000000-0000-4000-8000-${number.padStart(12, "0")}`,
      display_alias: `alias ${number}`,
      tag_display_name: `Shop ${number}`,
    };
  });
}

function manyGroupsSnapshot() {
  return {
    revision: "2",
    groups: Array.from({ length: 12 }, (_, index) => {
      const number = String(index + 1).padStart(2, "0");
      return {
        id: `60000000-0000-4000-8000-${number.padStart(12, "0")}`,
        display_name: `Group ${number}`,
      };
    }),
    categories: [],
    suggested_groups: [],
  };
}

function signedIn() {
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00.000Z",
    authenticated: true,
    user: { backendToken: "backend-token" },
  } as never);
}

function loadedWorkspace() {
  vi.mocked(getCurrentAccount).mockResolvedValue(account);
  vi.mocked(listFinancialAccounts).mockResolvedValue({
    ok: true,
    value: { accounts: [activeAccount, archivedAccount] },
  });
  vi.mocked(listCategories).mockResolvedValue({
    ok: true,
    value: { categories: [systemCategory, groceries, travel] },
  });
  vi.mocked(listMerchantTags).mockResolvedValue({
    ok: true,
    value: { merchant_tags: [woolworths] },
  });
  vi.mocked(listCategoryGroups).mockResolvedValue({
    ok: true,
    value: groupSnapshot,
  });
}

async function openTab(user: UserEvent, name: string) {
  await user.click(screen.getByRole("tab", { name }));
}

function activePanel(): HTMLElement {
  return screen.getByRole("tabpanel");
}

describe("settings page", () => {
  beforeEach(() => {
    clearCategoryMutationNotice();
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(listFinancialAccounts).mockReset();
    vi.mocked(listCategories).mockReset();
    vi.mocked(listCategoryGroups).mockReset();
    vi.mocked(listMerchantAliases).mockReset();
    vi.mocked(listMerchantTags).mockReset();
    vi.mocked(listSuggestionExclusions).mockReset();
    vi.mocked(createCategoryGroupAction).mockReset();
    vi.mocked(deleteCategoryGroupAction).mockReset();
    vi.mocked(applySuggestedCategoryGroupAction).mockReset();
    vi.mocked(reloadCategoryGroupsAction).mockReset();
    vi.mocked(setCategoryGroupMembershipAction).mockReset();
    vi.mocked(archiveCategoryAction).mockReset();
    vi.mocked(createAccountAction).mockReset();
    vi.mocked(createMerchantTagAction).mockReset();
    vi.mocked(getCategoryBudgetImpactAction).mockReset();
    vi.mocked(updateCategoryAction).mockReset();
    vi.mocked(deleteAliasAction).mockReset();
    vi.mocked(createSuggestionExclusionAction).mockReset();
    vi.mocked(updateSuggestionExclusionAction).mockReset();
    vi.mocked(deleteSuggestionExclusionAction).mockReset();
    vi.mocked(redirect).mockReset();
    vi.mocked(listMerchantAliases).mockResolvedValue({
      ok: true,
      value: { merchant_aliases: [] },
    });
    vi.mocked(listSuggestionExclusions).mockResolvedValue({
      ok: true,
      value: { suggestion_exclusions: [], built_in_keywords: [] },
    });
    vi.mocked(listCategoryGroups).mockResolvedValue({
      ok: true,
      value: { revision: "0", groups: [], categories: [], suggested_groups: [] },
    });
    window.history.replaceState(null, "", "/settings");
  });

  it("renders one tab per section and opens Accounts first", async () => {
    signedIn();
    loadedWorkspace();

    render(await SettingsPage());

    expect(screen.getByRole("heading", { level: 1, name: "Settings" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Zargus" })).toHaveAttribute("href", "/home");
    expect(screen.queryByText(/\bZAR\s+workspace\b/i)).not.toBeInTheDocument();
    const tablist = screen.getByRole("tablist", { name: "Settings sections" });
    expect(
      within(tablist)
        .getAllByRole("tab")
        .map((tab) => tab.textContent),
    ).toEqual([
      "Accounts",
      "Categories",
      "Expense groups",
      "Tags",
      "Aliases",
      "Ignored keywords",
      "Profile",
    ]);
    expect(screen.getByRole("tab", { name: "Accounts" })).toHaveAttribute("aria-selected", "true");

    const accountsPanel = activePanel();
    expect(
      within(accountsPanel).getByRole("heading", { level: 2, name: "Accounts" }),
    ).toBeInTheDocument();
    expect(
      within(accountsPanel).getByText(/Every account uses South African rand \(ZAR\)/),
    ).toBeInTheDocument();
    expect(within(accountsPanel).getByText("Cheque")).toBeInTheDocument();
    expect(within(accountsPanel).getByText("Old card")).toBeInTheDocument();
    expect(within(accountsPanel).getAllByText("ZAR").length).toBeGreaterThanOrEqual(2);
    expect(within(accountsPanel).getByRole("table")).toBeInTheDocument();

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Settings" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(redirect).not.toHaveBeenCalled();
  });

  it("shows status first with an accessible icon in each management table", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());

    const accountsTable = within(activePanel()).getByRole("table", { name: "Financial accounts" });
    expect(within(accountsTable).getAllByRole("columnheader")[0]).toHaveTextContent("Status");
    expect(within(accountsTable).getAllByRole("img", { name: "Active" }).length).toBeGreaterThan(0);
    expect(within(accountsTable).getAllByRole("img", { name: "Inactive" }).length).toBeGreaterThan(
      0,
    );

    await openTab(user, "Categories");
    const categoriesTable = within(activePanel()).getByRole("table", { name: "Categories" });
    expect(within(categoriesTable).getAllByRole("columnheader")[0]).toHaveTextContent("Status");
    expect(within(categoriesTable).getAllByRole("img", { name: "Active" }).length).toBeGreaterThan(
      0,
    );
    expect(
      within(categoriesTable).getAllByRole("img", { name: "Inactive" }).length,
    ).toBeGreaterThan(0);

    await openTab(user, "Tags");
    const tagsTable = within(activePanel()).getByRole("table", { name: "Merchant tags" });
    expect(within(tagsTable).getAllByRole("columnheader")[0]).toHaveTextContent("Status");
    expect(within(tagsTable).getAllByRole("img", { name: "Active" }).length).toBeGreaterThan(0);
  });

  it("switches panels from the tab list", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());

    await openTab(user, "Categories");
    expect(screen.getByRole("tab", { name: "Categories" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    const categoriesPanel = activePanel();
    expect(
      within(categoriesPanel).getByRole("heading", { level: 2, name: "Categories" }),
    ).toBeInTheDocument();
    expect(within(categoriesPanel).getAllByText("Groceries").length).toBeGreaterThan(0);
    expect(within(categoriesPanel).getAllByText("Travel").length).toBeGreaterThan(0);
    expect(
      within(categoriesPanel).getByText(/System bucket — cannot be deleted/),
    ).toBeInTheDocument();

    await openTab(user, "Expense groups");
    const groupsPanel = activePanel();
    expect(
      within(groupsPanel).getByRole("heading", { level: 2, name: "Expense groups" }),
    ).toBeInTheDocument();
    expect(within(groupsPanel).getAllByText("Transport").length).toBeGreaterThan(0);

    await openTab(user, "Tags");
    const tagsPanel = activePanel();
    expect(within(tagsPanel).getByRole("heading", { level: 2, name: "Tags" })).toBeInTheDocument();
    expect(within(tagsPanel).getByText("Woolworths")).toBeInTheDocument();

    await openTab(user, "Aliases");
    expect(within(activePanel()).getByText("No aliases yet. Add one above.")).toBeInTheDocument();

    await openTab(user, "Ignored keywords");
    expect(
      within(activePanel()).getByText("No ignored keywords yet. Add one above."),
    ).toBeInTheDocument();

    await openTab(user, "Profile");
    const profilePanel = activePanel();
    expect(
      within(profilePanel).getByRole("heading", { level: 2, name: "Profile" }),
    ).toBeInTheDocument();
    expect(within(profilePanel).getByText("customer@example.test")).toBeInTheDocument();
    expect(within(profilePanel).getByRole("link", { name: "Admin" })).toBeInTheDocument();
    expect(within(profilePanel).getByRole("button", { name: "Log out" })).toBeInTheDocument();
    expect(within(profilePanel).getByText(/Theme preference/)).toBeInTheDocument();
  });

  it("renders merchant aliases with their tag and category", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(listMerchantAliases).mockResolvedValue({
      ok: true,
      value: {
        merchant_aliases: [
          {
            id: "alias-id",
            display_alias: "apteek",
            merchant_tag_id: "tag-id",
            tag_display_name: "Serene Pharmacy",
            category_id: "category-id",
            category_display_name: "Health",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
        ],
      },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Aliases");

    const panel = activePanel();
    expect(within(panel).getByText("apteek")).toBeInTheDocument();
    expect(within(panel).getByText("Serene Pharmacy")).toBeInTheDocument();
    expect(within(panel).getByText("Health")).toBeInTheDocument();
  });

  it("shows a failed alias delete without opening the editor", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(listMerchantAliases).mockResolvedValue({
      ok: true,
      value: { merchant_aliases: [pharmacyAlias] },
    });
    vi.mocked(deleteAliasAction).mockResolvedValue({
      ok: false,
      message: "That alias no longer exists. Refresh the page and try again.",
      errorKind: "not_found",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Aliases");

    const panel = activePanel();
    expect(within(panel).getByRole("button", { name: "Edit alias apteek" })).toHaveAttribute(
      "aria-expanded",
      "false",
    );
    await user.click(within(panel).getByRole("button", { name: "Delete alias apteek" }));
    await user.click(within(panel).getByRole("button", { name: "Confirm delete alias apteek" }));

    await waitFor(() =>
      expect(within(panel).getByRole("status")).toHaveTextContent(
        "That alias no longer exists. Refresh the page and try again.",
      ),
    );
    expect(within(panel).getByRole("button", { name: "Edit alias apteek" })).toHaveAttribute(
      "aria-expanded",
      "false",
    );
  });

  it("renders ignored suggestion keywords and saves or deletes them", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(listSuggestionExclusions).mockResolvedValue({
      ok: true,
      value: {
        suggestion_exclusions: [
          {
            id: "exclusion-id",
            keyword: "magtape",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
        ],
        built_in_keywords: ["card", "payment", "pos", "purchase"],
      },
    });
    vi.mocked(createSuggestionExclusionAction).mockResolvedValue({
      ok: true,
      message: "Ignored keyword added.",
    });
    vi.mocked(updateSuggestionExclusionAction).mockResolvedValue({
      ok: true,
      message: "Ignored keyword updated.",
    });
    vi.mocked(deleteSuggestionExclusionAction).mockResolvedValue({
      ok: false,
      message: "That ignored keyword no longer exists. Refresh the page and try again.",
      errorKind: "not_found",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Ignored keywords");

    const panel = activePanel();
    expect(within(panel).getByText("magtape")).toBeInTheDocument();
    await user.click(within(panel).getByText("Words ignored automatically (4)"));
    expect(within(panel).getByRole("list", { name: "Built-in ignored words" })).toHaveTextContent(
      "pos",
    );
    await user.type(within(panel).getByLabelText("Keyword to ignore"), "debicheck");
    await user.click(within(panel).getByRole("button", { name: "Add keyword" }));
    await waitFor(() => {
      expect(createSuggestionExclusionAction).toHaveBeenCalledTimes(1);
      expect(within(panel).getByText("Ignored keyword added.")).toBeInTheDocument();
    });
    const createFormData = vi.mocked(createSuggestionExclusionAction).mock.calls[0][0];
    expect(createFormData.get("keyword")).toBe("debicheck");

    await user.click(within(panel).getByRole("button", { name: "Edit ignored keyword magtape" }));
    await user.clear(within(panel).getByLabelText("Keyword"));
    await user.type(within(panel).getByLabelText("Keyword"), "magtape ref");
    await user.click(within(panel).getByRole("button", { name: "Save keyword" }));
    await waitFor(() => {
      expect(updateSuggestionExclusionAction).toHaveBeenCalledTimes(1);
      expect(within(panel).getByText("Ignored keyword updated.")).toBeInTheDocument();
    });
    const updateFormData = vi.mocked(updateSuggestionExclusionAction).mock.calls[0][0];
    expect(updateFormData.get("id")).toBe("exclusion-id");
    expect(updateFormData.get("keyword")).toBe("magtape ref");

    await user.click(within(panel).getByRole("button", { name: "Delete ignored keyword magtape" }));
    await user.click(
      within(panel).getByRole("button", { name: "Confirm delete ignored keyword magtape" }),
    );
    await waitFor(() =>
      expect(
        within(panel).getByText(
          "That ignored keyword no longer exists. Refresh the page and try again.",
        ),
      ).toBeInTheDocument(),
    );
    const deleteFormData = vi.mocked(deleteSuggestionExclusionAction).mock.calls[0][0];
    expect(deleteFormData.get("id")).toBe("exclusion-id");
  });

  it("shows unavailable state when ignored keywords cannot be loaded", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(listSuggestionExclusions).mockResolvedValue({ ok: false, kind: "unavailable" });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Ignored keywords");

    expect(
      within(activePanel()).getByText(
        "This section could not be loaded. Refresh the page to try again.",
      ),
    ).toBeInTheDocument();
  });

  it("keeps the active tab in sync with same-route navigation", async () => {
    signedIn();
    loadedWorkspace();

    const view = render(
      await SettingsPage({ searchParams: Promise.resolve({ tab: "categories" }) }),
    );
    expect(screen.getByRole("tab", { name: "Categories" })).toHaveAttribute(
      "aria-selected",
      "true",
    );

    view.rerender(await SettingsPage({ searchParams: Promise.resolve({ tab: "profile" }) }));
    expect(screen.getByRole("tab", { name: "Profile" })).toHaveAttribute("aria-selected", "true");
  });

  it("sorts the category table by name", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [activeAccount] },
    });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [systemCategory, travel, groceries] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [] },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");

    const table = within(activePanel()).getByRole("table");
    const rows = within(table).getAllByRole("row").slice(1);
    expect(rows.map((row) => within(row).getAllByRole("cell")[1].textContent)).toEqual([
      "Groceries",
      "Travel",
    ]);
  });

  it("moves between tabs with the arrow, Home, and End keys", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());

    screen.getByRole("tab", { name: "Accounts" }).focus();
    await user.keyboard("{ArrowRight}");

    expect(screen.getByRole("tab", { name: "Categories" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    expect(screen.getByRole("tab", { name: "Categories" })).toHaveFocus();

    await user.keyboard("{End}");
    expect(screen.getByRole("tab", { name: "Profile" })).toHaveAttribute("aria-selected", "true");

    await user.keyboard("{Home}");
    expect(screen.getByRole("tab", { name: "Accounts" })).toHaveAttribute("aria-selected", "true");
  });

  it("opens the section named by the tab query parameter", async () => {
    signedIn();
    loadedWorkspace();

    render(await SettingsPage({ searchParams: Promise.resolve({ tab: "merchant-tags" }) }));

    expect(screen.getByRole("tab", { name: "Tags" })).toHaveAttribute("aria-selected", "true");
    expect(
      within(activePanel()).getByRole("heading", { level: 2, name: "Tags" }),
    ).toBeInTheDocument();
  });

  it("shows honest empty states when nothing exists yet", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [] },
    });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [] },
    });
    const user = userEvent.setup();

    render(await SettingsPage());

    expect(
      within(activePanel()).getByText(
        "No financial accounts yet. Add your first ZAR account above.",
      ),
    ).toBeInTheDocument();

    await openTab(user, "Categories");
    expect(within(activePanel()).getByText("No categories yet.")).toBeInTheDocument();

    await openTab(user, "Tags");
    expect(
      within(activePanel()).getByText("No tags yet. Add your first tag above."),
    ).toBeInTheDocument();
  });

  it("shows the load notice when a finance list fails", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({ ok: false, kind: "unavailable" });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [] },
    });

    render(await SettingsPage());

    expect(
      screen.getByText("We could not load your finance workspace. Please refresh the page."),
    ).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Accounts" })).not.toBeInTheDocument();
    expect(
      within(activePanel()).getByText(
        "This section could not be loaded. Refresh the page to try again.",
      ),
    ).toBeInTheDocument();
  });

  it("redirects to login when no backend session exists", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    render(await SettingsPage());

    expect(redirect).toHaveBeenCalledWith("/login");
  });

  it("clears a dead backend session", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "dead-backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockRejectedValue(new Error("backend session expired"));

    render(await SettingsPage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
  });

  it("warns before a category kind change", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");

    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));
    const kindSelect = screen.getByLabelText("Kind for Groceries");
    expect(screen.queryByText("Changing the kind affects your totals")).not.toBeInTheDocument();

    await user.selectOptions(kindSelect, "Income");

    expect(screen.getByText("Changing the kind affects your totals")).toBeInTheDocument();
    expect(screen.getByLabelText("I understand and want to change the kind.")).toBeInTheDocument();
  });

  it("previews the plan amount and announces the removed amount", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(getCategoryBudgetImpactAction).mockResolvedValue({
      ok: true,
      message: "Plan amount loaded.",
      value: {
        category: groceries,
        planned_amount: "5000.00",
        confirmation: "category-groceries:1",
      },
    });
    vi.mocked(updateCategoryAction).mockResolvedValue({
      ok: true,
      message: "Category updated. R 5 000.00 planned amount removed.",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));
    await user.selectOptions(screen.getByLabelText("Kind for Groceries"), "Income");

    expect(await screen.findByText(/current planned amount is/)).toBeInTheDocument();
    expect(screen.getByText(/R 5 000\.00/)).toBeInTheDocument();

    await user.tab();
    expect(screen.getByLabelText("I understand and want to change the kind.")).toHaveFocus();
    await user.keyboard(" ");
    await user.tab();
    await user.tab();
    expect(screen.getByRole("button", { name: "Save category" })).toHaveFocus();
    await user.keyboard("{Enter}");

    await waitFor(() =>
      expect(
        screen.getByText("Groceries: Category updated. R 5 000.00 planned amount removed."),
      ).toBeInTheDocument(),
    );
  });

  it("locks a category kind change after an uncertain outcome until settings are reloaded", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(getCategoryBudgetImpactAction).mockResolvedValue({
      ok: true,
      message: "Plan amount loaded.",
      value: {
        category: groceries,
        planned_amount: "5000.00",
        confirmation: "category-groceries:1",
      },
    });
    vi.mocked(updateCategoryAction).mockResolvedValue({
      ok: false,
      message:
        "We could not confirm whether that change was saved. Reload the current values before trying again.",
      errorKind: "unknown_outcome",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));
    await user.selectOptions(screen.getByLabelText("Kind for Groceries"), "Income");
    await user.click(screen.getByLabelText("I understand and want to change the kind."));
    const save = screen.getByRole("button", { name: "Save category" });
    await user.click(save);

    expect(
      await screen.findByText(/could not confirm whether the last category change/),
    ).toBeInTheDocument();
    expect(save).toBeDisabled();
    await user.click(save);
    expect(updateCategoryAction).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("link", { name: "Reload settings" })).toHaveAttribute(
      "href",
      "/settings?tab=categories",
    );
  });

  it("locks the category row when the action reply itself is lost", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(getCategoryBudgetImpactAction).mockResolvedValue({
      ok: true,
      message: "Plan amount loaded.",
      value: {
        category: groceries,
        planned_amount: "5000.00",
        confirmation: "category-groceries:1",
      },
    });
    vi.mocked(archiveCategoryAction).mockRejectedValue(new Error("lost reply"));
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));
    await user.click(screen.getByRole("button", { name: "Archive Groceries" }));

    expect(
      await screen.findByText(/could not confirm whether the last category change/),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Archive Groceries" })).toBeDisabled();
    expect(screen.getByRole("link", { name: "Reload settings" })).toHaveAttribute(
      "href",
      "/settings?tab=categories",
    );
  });

  it("locks destructive category deletion after an uncertain outcome", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(getCategoryBudgetImpactAction).mockResolvedValue({
      ok: true,
      message: "Plan amount loaded.",
      value: {
        category: groceries,
        planned_amount: "5000.00",
        confirmation: "category-groceries:1",
      },
    });
    vi.mocked(deleteCategoryAction).mockResolvedValue({
      ok: false,
      message:
        "We could not confirm whether that change was saved. Reload the current values before trying again.",
      errorKind: "unknown_outcome",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));
    const editor = document.getElementById("category-editor-category-groceries")!;
    await user.click(within(editor).getAllByText("Delete category", { exact: true })[0]);
    expect(await within(editor).findByText(/current planned amount is/)).toBeInTheDocument();
    const confirm = within(editor).getByRole("button", { name: "Confirm delete category" });
    await user.click(confirm);

    expect(
      await within(editor).findByText(/could not confirm whether the last category change/),
    ).toBeInTheDocument();
    expect(confirm).toBeDisabled();
    await user.click(confirm);
    expect(deleteCategoryAction).toHaveBeenCalledTimes(1);
  });

  it("keeps a category write locked when its row is filtered out before the reply", async () => {
    signedIn();
    loadedWorkspace();
    let resolveArchive!: (value: {
      ok: boolean;
      message: string;
      errorKind?: "unknown_outcome";
    }) => void;
    vi.mocked(archiveCategoryAction).mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveArchive = resolve;
        }),
    );
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    const panel = activePanel();
    await user.click(within(panel).getByRole("button", { name: "Archive Groceries" }));

    // Hide the pending row before its reply arrives; the row remounts from the
    // same Settings data when the filter is cleared.
    await user.type(within(panel).getByLabelText("Search categories"), "Travel");
    expect(within(panel).queryByText("Groceries")).not.toBeInTheDocument();

    resolveArchive({
      ok: false,
      errorKind: "unknown_outcome",
      message:
        "We could not confirm whether that change was saved. Reload the current values before trying again.",
    });
    await waitFor(() =>
      expect(
        screen.getByText(/could not confirm whether that change was saved/),
      ).toBeInTheDocument(),
    );

    await user.clear(within(panel).getByLabelText("Search categories"));
    const archiveAgain = within(panel).getByRole("button", { name: "Archive Groceries" });
    expect(archiveAgain).toBeDisabled();
    await user.click(archiveAgain);
    expect(archiveCategoryAction).toHaveBeenCalledTimes(1);
    expect(
      within(panel).getByText(/could not confirm whether the last category change/),
    ).toBeInTheDocument();
  });

  it("states the exact reassignment count in the category delete confirmation", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    await user.click(screen.getByRole("button", { name: "Edit Groceries" }));

    expect(
      screen.getByText(
        "Deleting this category moves 2 transactions to Uncategorised. No transactions are deleted.",
      ),
    ).toBeInTheDocument();
  });

  it("shows duplicate-name feedback when a tag create is rejected", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(createMerchantTagAction).mockResolvedValue({
      ok: false,
      message: "A category or tag with that name already exists.",
      errorKind: "duplicate_name",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Tags");

    await user.type(screen.getByLabelText("Tag name"), "woolworths");
    await user.click(screen.getByRole("button", { name: "Add tag" }));

    await waitFor(() =>
      expect(
        screen.getByText("A category or tag with that name already exists."),
      ).toBeInTheDocument(),
    );
  });

  it("adds suggested retailer tags individually with suggestion styling", async () => {
    signedIn();
    loadedWorkspace();
    const checkers = {
      id: "tag-checkers",
      display_name: "Checkers",
      is_archived: false,
      transaction_count: 0,
      created_at: "2026-01-01T00:00:00.0000000Z",
      updated_at: "2026-01-01T00:00:00.0000000Z",
    };
    vi.mocked(createMerchantTagAction).mockResolvedValue({
      ok: true,
      message: "Tag created.",
      value: checkers,
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Tags");
    const panel = activePanel();

    expect(within(panel).getByRole("heading", { name: "Suggested tags" })).toBeInTheDocument();
    expect(within(panel).getByText("Checkers").closest("li")).toHaveClass(
      "w-full",
      "border-dashed",
      "border-suggestion-line",
      "bg-suggestion-soft",
      "text-suggestion-ink",
      "sm:w-fit",
    );
    expect(within(panel).getByRole("button", { name: "Add suggested tag Checkers" })).toBeVisible();
    expect(
      within(panel).queryByRole("button", { name: "Add suggested tag Woolworths" }),
    ).toBeNull();

    await user.click(within(panel).getByRole("button", { name: "Add suggested tag Checkers" }));

    await waitFor(() => expect(within(panel).getByText("Tag created.")).toBeInTheDocument());
    const form = vi.mocked(createMerchantTagAction).mock.calls[0][0];
    expect(form.get("display_name")).toBe("Checkers");
    expect(within(panel).queryByRole("button", { name: "Add suggested tag Checkers" })).toBeNull();
    expect(within(panel).getByRole("table", { name: "Merchant tags" })).toHaveTextContent(
      "Checkers",
    );
  });

  it("shows success feedback after creating an account", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(createAccountAction).mockResolvedValue({
      ok: true,
      message: "Financial account created.",
    });
    const user = userEvent.setup();

    render(await SettingsPage());

    await user.type(screen.getByLabelText("Account name"), "Savings");
    await user.click(screen.getByRole("button", { name: "Add ZAR account" }));

    await waitFor(() => expect(screen.getByText("Financial account created.")).toBeInTheDocument());
  });

  it("renders the owned expense groups and explains that regrouping affects past periods", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");

    const panel = activePanel();
    expect(
      within(panel).getByRole("heading", { level: 2, name: "Expense groups" }),
    ).toBeInTheDocument();
    expect(within(panel).getAllByText("Transport").length).toBeGreaterThan(0);
    expect(within(panel).getByText(/regroups past reporting periods/)).toBeInTheDocument();
    expect(within(panel).getByLabelText("Categories in Transport").textContent).toContain(
      "Groceries",
    );
    expect(within(panel).getByLabelText("Group for Groceries")).toHaveValue(transportGroup.id);
    expect(within(panel).getByLabelText("Group for Travel")).toHaveValue("");
  });

  it("adds one suggested expense group at the revision last presented", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(applySuggestedCategoryGroupAction).mockResolvedValue({
      ok: true,
      message:
        "Suggested expense group added. Existing groups and customized categories were left alone.",
      value: {
        ...groupSnapshot,
        revision: "3",
        groups: [
          ...groupSnapshot.groups,
          { id: "22222222-2222-4222-8222-222222222222", display_name: "Health" },
        ],
        suggested_groups: suggestedGroups.map((group) =>
          group.display_name === "Health" ? { ...group, already_exists: true } : group,
        ),
      },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    expect(within(panel).getByRole("heading", { name: "Suggested groups" })).toBeInTheDocument();
    expect(within(panel).getByText(/Medical aid/)).toBeInTheDocument();
    expect(within(panel).getByText("Health", { selector: "p" }).closest("li")).toHaveClass(
      "border-dashed",
      "border-suggestion-line",
      "bg-suggestion-soft",
      "text-suggestion-ink",
    );
    expect(within(panel).queryByRole("button", { name: "Add suggested groups" })).toBeNull();
    expect(
      within(panel).getByRole("button", { name: "Add suggested group Insurance" }),
    ).toBeVisible();

    await user.click(within(panel).getByRole("button", { name: "Add suggested group Health" }));

    await waitFor(() =>
      expect(within(panel).getByText(/Suggested expense group added/)).toBeInTheDocument(),
    );
    const form = vi.mocked(applySuggestedCategoryGroupAction).mock.calls[0][0];
    expect(form.get("display_name")).toBe("Health");
    expect(form.get("expected_revision")).toBe("2");
    expect(within(panel).getAllByText("Health").length).toBeGreaterThan(0);
    expect(within(panel).queryByRole("button", { name: "Add suggested group Health" })).toBeNull();
  });

  it("filters and pages the category membership table", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(listCategoryGroups).mockResolvedValue({
      ok: true,
      value: manyCategorySnapshot(),
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    const table = within(panel).getByRole("table", { name: "Expense category membership" });
    const membershipPager = within(panel).getByRole("navigation", { name: "categories pages" });

    expect(within(table).getAllByRole("row")).toHaveLength(11);
    expect(within(panel).getByText("Showing 1–10 of 13 categories")).toBeInTheDocument();
    expect(within(table).getByText("Category 01")).toBeInTheDocument();
    expect(within(table).queryByText("Category 11")).not.toBeInTheDocument();

    await user.click(within(membershipPager).getByRole("button", { name: "Next" }));
    expect(within(table).getByText("Category 11")).toBeInTheDocument();
    expect(within(table).getByText("Category 12")).toBeInTheDocument();
    expect(within(table).getByText("Category 13")).toBeInTheDocument();
    expect(within(table).queryByText("Category 01")).not.toBeInTheDocument();
    expect(within(panel).getByText("Showing 11–13 of 13 categories")).toBeInTheDocument();

    await user.click(within(membershipPager).getByRole("button", { name: "Previous" }));
    await user.type(within(panel).getByLabelText("Search categories"), "12");
    expect(within(table).getByText("Category 12")).toBeInTheDocument();
    expect(within(table).queryByText("Category 01")).not.toBeInTheDocument();
    expect(within(panel).getByText("Showing 1–1 of 1 categories")).toBeInTheDocument();

    await user.clear(within(panel).getByLabelText("Search categories"));
    await user.selectOptions(within(panel).getByLabelText("Filter by group"), "ungrouped");
    expect(within(panel).getByText("Showing 1–10 of 12 categories")).toBeInTheDocument();
    expect(within(table).queryByText("Category 01")).not.toBeInTheDocument();

    await user.selectOptions(within(panel).getByLabelText("Filter by status"), "archived");
    expect(within(table).getByText("Category 13")).toBeInTheDocument();
    expect(within(panel).getByText("Showing 1–1 of 1 categories")).toBeInTheDocument();
    await user.selectOptions(within(panel).getByLabelText("Rows per page for categories"), "25");
    expect(within(table).getAllByRole("row")).toHaveLength(2);
  });

  it("paginates, filters and offers a page size on every settings table", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: manyAccounts() },
    });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: manyCategories() },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: manyTags() },
    });
    vi.mocked(listMerchantAliases).mockResolvedValue({
      ok: true,
      value: { merchant_aliases: manyAliases() },
    });
    vi.mocked(listCategoryGroups).mockResolvedValue({
      ok: true,
      value: manyGroupsSnapshot(),
    });
    const user = userEvent.setup();

    render(await SettingsPage());

    const accountsPanel = activePanel();
    const accountsTable = within(accountsPanel).getByRole("table", {
      name: "Financial accounts",
    });
    expect(within(accountsTable).getAllByRole("row")).toHaveLength(11);
    await user.selectOptions(
      within(accountsPanel).getByLabelText("Rows per page for accounts"),
      "25",
    );
    expect(within(accountsTable).getAllByRole("row")).toHaveLength(13);
    await user.type(within(accountsPanel).getByLabelText("Search accounts"), "Account 12");
    expect(within(accountsTable).getAllByRole("row")).toHaveLength(2);
    expect(within(accountsTable).getByText("Account 12")).toBeInTheDocument();

    await openTab(user, "Categories");
    const categoriesPanel = activePanel();
    const categoriesTable = within(categoriesPanel).getByRole("table", { name: "Categories" });
    expect(within(categoriesTable).getAllByRole("row")).toHaveLength(11);
    expect(within(categoriesPanel).getByLabelText("Rows per page for categories")).toBeVisible();
    await user.selectOptions(within(categoriesPanel).getByLabelText("Filter by kind"), "Income");
    expect(within(categoriesTable).getAllByRole("row")).toHaveLength(2);
    expect(within(categoriesTable).getByText("Managed 12")).toBeInTheDocument();

    await openTab(user, "Tags");
    const tagsPanel = activePanel();
    const tagsTable = within(tagsPanel).getByRole("table", { name: "Merchant tags" });
    expect(within(tagsTable).getAllByRole("row")).toHaveLength(11);
    expect(within(tagsPanel).getByLabelText("Rows per page for tags")).toBeVisible();
    await user.selectOptions(within(tagsPanel).getByLabelText("Filter by status"), "archived");
    expect(within(tagsTable).getByText("Shop 12")).toBeInTheDocument();
    expect(within(tagsTable).queryByText("Shop 01")).not.toBeInTheDocument();

    await openTab(user, "Aliases");
    const aliasesPanel = activePanel();
    const aliasesTable = within(aliasesPanel).getByRole("table", { name: "Merchant aliases" });
    expect(within(aliasesTable).getAllByRole("row")).toHaveLength(11);
    expect(within(aliasesPanel).getByLabelText("Rows per page for aliases")).toBeVisible();
    await user.type(within(aliasesPanel).getByLabelText("Search aliases"), "alias 05");
    expect(within(aliasesTable).getAllByRole("row")).toHaveLength(2);

    await openTab(user, "Expense groups");
    const groupsPanel = activePanel();
    const groupsTable = within(groupsPanel).getByRole("table", { name: "Expense groups" });
    expect(within(groupsTable).getAllByRole("row")).toHaveLength(11);
    await user.selectOptions(within(groupsPanel).getByLabelText("Rows per page for groups"), "25");
    expect(within(groupsTable).getAllByRole("row")).toHaveLength(13);
    await user.type(within(groupsPanel).getByLabelText("Search groups"), "Group 12");
    expect(within(groupsTable).getAllByRole("row")).toHaveLength(2);
    expect(within(groupsTable).getByText("Group 12")).toBeInTheDocument();
  }, 15_000);

  it("removes a category from its group without deleting it", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(setCategoryGroupMembershipAction).mockResolvedValue({
      ok: true,
      message: "Category removed from its group.",
      value: {
        ...groupSnapshot,
        revision: "3",
        categories: groupSnapshot.categories.map((category) => ({
          ...category,
          group_id: null,
        })),
      },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();

    await user.click(within(panel).getByRole("button", { name: "Remove Groceries from group" }));

    await waitFor(() =>
      expect(within(panel).getByText("Category removed from its group.")).toBeInTheDocument(),
    );
    const membershipForm = vi.mocked(setCategoryGroupMembershipAction).mock.calls[0][0];
    expect(membershipForm.get("category_id")).toBe(groceries.id);
    expect(membershipForm.get("group_id")).toBe("");
    expect(membershipForm.get("expected_revision")).toBe("2");
    expect(within(panel).getByText("Groceries")).toBeInTheDocument();
  });

  it("creates a group and saves a category membership with the revision last presented", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(createCategoryGroupAction).mockResolvedValue({
      ok: true,
      message: "Expense group created.",
      value: duplicateGroupSnapshot,
    });
    vi.mocked(setCategoryGroupMembershipAction).mockResolvedValue({
      ok: true,
      message: "Category moved to the group.",
      value: { ...duplicateGroupSnapshot, revision: "4" },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();

    await user.type(within(panel).getByLabelText("New group name"), "Essentials");
    await user.click(within(panel).getByRole("button", { name: "Create group" }));

    await waitFor(() =>
      expect(within(panel).getByText("Expense group created.")).toBeInTheDocument(),
    );
    const createForm = vi.mocked(createCategoryGroupAction).mock.calls[0][0];
    expect(createForm.get("display_name")).toBe("Essentials");
    expect(createForm.get("expected_revision")).toBe("2");

    await user.selectOptions(
      within(panel).getByLabelText("Group for Groceries"),
      "22222222-2222-4222-8222-222222222222",
    );
    await user.click(within(panel).getByRole("button", { name: "Save group for Groceries" }));

    await waitFor(() =>
      expect(within(panel).getByText("Category moved to the group.")).toBeInTheDocument(),
    );
    const membershipForm = vi.mocked(setCategoryGroupMembershipAction).mock.calls[0][0];
    expect(membershipForm.get("category_id")).toBe(groceries.id);
    expect(membershipForm.get("group_id")).toBe("22222222-2222-4222-8222-222222222222");
    expect(membershipForm.get("expected_revision")).toBe("3");
  });

  it("keeps group writes locked after an unconfirmed removal until a fresh owned read succeeds", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(deleteCategoryGroupAction).mockResolvedValue({
      ok: false,
      errorKind: "unknown_outcome",
      message:
        "We could not confirm whether that change was saved. Reload the current configuration before trying again.",
    });
    vi.mocked(reloadCategoryGroupsAction).mockResolvedValue({
      ok: false,
      errorKind: "unavailable",
      message: "Something went wrong. Please try again later.",
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();

    await user.click(within(panel).getByRole("button", { name: "Remove Transport" }));
    await user.click(within(panel).getByRole("button", { name: "Confirm remove Transport" }));

    expect(
      await within(panel).findByText(/could not confirm whether that change was saved/),
    ).toBeInTheDocument();
    expect(within(panel).getByRole("button", { name: "Create group" })).toBeDisabled();
    expect(within(panel).getAllByText("Transport").length).toBeGreaterThan(0);
    expect(deleteCategoryGroupAction).toHaveBeenCalledTimes(1);

    vi.mocked(reloadCategoryGroupsAction).mockResolvedValue({
      ok: true,
      message: "Groups loaded.",
      value: duplicateGroupSnapshot,
    });
    await user.click(within(panel).getByRole("button", { name: "Reload groups" }));

    await waitFor(() =>
      expect(within(panel).getByRole("button", { name: "Create group" })).toBeEnabled(),
    );
    expect(within(panel).getAllByText("Essentials").length).toBeGreaterThan(0);
  });

  it("renders a server-accepted Unicode group name and can remove it", async () => {
    signedIn();
    loadedWorkspace();
    const unicodeSnapshot = {
      revision: "1",
      groups: [{ id: transportGroup.id, display_name: "\uFEFF" }],
      categories: [
        {
          id: groceries.id,
          display_name: groceries.display_name,
          is_archived: false,
          group_id: transportGroup.id,
        },
      ],
      suggested_groups: [],
    };
    vi.mocked(listCategoryGroups).mockResolvedValue({ ok: true, value: unicodeSnapshot });
    vi.mocked(deleteCategoryGroupAction).mockResolvedValue({
      ok: true,
      message: "Expense group removed. Its categories are now ungrouped.",
      value: { revision: "2", groups: [], categories: [], suggested_groups: [] },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    expect(panel.textContent).toContain("\uFEFF");

    const remove = panel.querySelector('button[aria-label="Remove \uFEFF"]');
    expect(remove).not.toBeNull();
    await user.click(remove!);
    const confirm = within(panel)
      .getAllByRole("button")
      .find((button) => button.textContent?.includes("Confirm remove"));
    expect(confirm).toBeDefined();
    await user.click(confirm!);

    await waitFor(() => expect(deleteCategoryGroupAction).toHaveBeenCalledTimes(1));
    expect(vi.mocked(deleteCategoryGroupAction).mock.calls[0][0].get("id")).toBe(transportGroup.id);
  });

  it("locks every group write before the recovery read settles", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(deleteCategoryGroupAction).mockResolvedValue({
      ok: false,
      errorKind: "unknown_outcome",
      message:
        "We could not confirm whether that change was saved. Reload the current configuration before trying again.",
    });
    let resolveReload!: (value: {
      ok: boolean;
      message: string;
      value?: typeof duplicateGroupSnapshot;
    }) => void;
    vi.mocked(reloadCategoryGroupsAction).mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveReload = resolve;
        }),
    );
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();

    await user.click(within(panel).getByRole("button", { name: "Remove Transport" }));
    await user.click(within(panel).getByRole("button", { name: "Confirm remove Transport" }));

    await waitFor(() => expect(deleteCategoryGroupAction).toHaveBeenCalledTimes(1));
    await waitFor(() =>
      expect(within(panel).getByRole("button", { name: "Create group" })).toBeDisabled(),
    );
    await user.click(within(panel).getByRole("button", { name: "Create group" }));
    expect(createCategoryGroupAction).not.toHaveBeenCalled();
    expect(within(panel).getAllByText("Transport").length).toBeGreaterThan(0);

    resolveReload({
      ok: true,
      message: "Groups loaded.",
      value: duplicateGroupSnapshot,
    });
    await waitFor(() =>
      expect(within(panel).getByRole("button", { name: "Create group" })).toBeEnabled(),
    );
  });

  it("adopts a refreshed owned snapshot while the editor stays mounted", async () => {
    signedIn();
    loadedWorkspace();
    const user = userEvent.setup();

    const view = render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    expect(within(panel).queryByLabelText("Group for Pet care")).not.toBeInTheDocument();

    vi.mocked(listCategoryGroups).mockResolvedValue({
      ok: true,
      value: {
        revision: "3",
        groups: [
          transportGroup,
          { id: "33333333-3333-4333-8333-333333333333", display_name: "Care" },
        ],
        categories: [
          ...groupSnapshot.categories,
          {
            id: "44444444-4444-4444-8444-444444444444",
            display_name: "Pet care",
            is_archived: false,
            group_id: null,
          },
        ],
        suggested_groups: suggestedGroups,
      },
    });
    view.rerender(await SettingsPage());

    await waitFor(() =>
      expect(within(panel).getByLabelText("Group for Pet care")).toBeInTheDocument(),
    );
    expect(within(panel).getAllByText("Care").length).toBeGreaterThan(0);
  });

  it("cancels an open group removal when a newer revision is adopted", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(deleteCategoryGroupAction).mockResolvedValue({
      ok: true,
      message: "Expense group removed. Its categories are now ungrouped.",
      value: {
        revision: "4",
        groups: [],
        categories: groupSnapshot.categories.map((category) => ({
          ...category,
          group_id: null,
        })),
        suggested_groups: suggestedGroups,
      },
    });
    const user = userEvent.setup();

    const view = render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    await user.click(within(panel).getByRole("button", { name: "Remove Transport" }));
    expect(
      within(panel).getByRole("button", { name: "Confirm remove Transport" }),
    ).toBeInTheDocument();

    // Another session adds a member; adopting that snapshot must cancel the
    // old destructive confirmation rather than rebind it to revision 3.
    vi.mocked(listCategoryGroups).mockResolvedValue({
      ok: true,
      value: {
        revision: "3",
        groups: [transportGroup],
        categories: [
          ...groupSnapshot.categories,
          {
            id: travel.id,
            display_name: travel.display_name,
            is_archived: true,
            group_id: transportGroup.id,
          },
        ],
        suggested_groups: suggestedGroups,
      },
    });
    view.rerender(await SettingsPage());

    await waitFor(() =>
      expect(
        within(panel).queryByRole("button", { name: "Confirm remove Transport" }),
      ).not.toBeInTheDocument(),
    );

    await user.click(within(panel).getByRole("button", { name: "Remove Transport" }));
    await user.click(within(panel).getByRole("button", { name: "Confirm remove Transport" }));
    await waitFor(() => expect(deleteCategoryGroupAction).toHaveBeenCalledTimes(1));
    expect(vi.mocked(deleteCategoryGroupAction).mock.calls[0][0].get("expected_revision")).toBe(
      "3",
    );
  });

  it("resets a group filter that points at a removed group", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(deleteCategoryGroupAction).mockResolvedValue({
      ok: true,
      message: "Expense group removed. Its categories are now ungrouped.",
      value: {
        revision: "3",
        groups: [],
        categories: groupSnapshot.categories.map((category) => ({
          ...category,
          group_id: null,
        })),
        suggested_groups: suggestedGroups,
      },
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();
    const table = within(panel).getByRole("table", { name: "Expense category membership" });
    await user.selectOptions(within(panel).getByLabelText("Filter by group"), transportGroup.id);
    expect(within(table).getByText("Groceries")).toBeInTheDocument();
    expect(within(table).queryByText("Travel")).not.toBeInTheDocument();

    await user.click(within(panel).getByRole("button", { name: "Remove Transport" }));
    await user.click(within(panel).getByRole("button", { name: "Confirm remove Transport" }));

    await waitFor(() => expect(within(panel).getByLabelText("Filter by group")).toHaveValue("all"));
    expect(within(table).getByText("Groceries")).toBeInTheDocument();
    expect(within(table).getByText("Travel")).toBeInTheDocument();
  });

  it("reloads the owned snapshot after a stale group edit and requires a new action", async () => {
    signedIn();
    loadedWorkspace();
    vi.mocked(setCategoryGroupMembershipAction).mockResolvedValue({
      ok: false,
      errorKind: "category_group_version_conflict",
      message:
        "The expense groups changed in another tab. Reload the current configuration before trying again.",
    });
    vi.mocked(reloadCategoryGroupsAction).mockResolvedValue({
      ok: true,
      message: "Groups loaded.",
      value: duplicateGroupSnapshot,
    });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Expense groups");
    const panel = activePanel();

    await user.selectOptions(within(panel).getByLabelText("Group for Groceries"), "");
    await user.click(within(panel).getByRole("button", { name: "Save group for Groceries" }));

    expect(
      await within(panel).findByText(/current groups are now loaded; review them/),
    ).toBeInTheDocument();
    expect(setCategoryGroupMembershipAction).toHaveBeenCalledTimes(1);
    expect(reloadCategoryGroupsAction).toHaveBeenCalledTimes(1);
    expect(within(panel).getByRole("button", { name: "Create group" })).toBeEnabled();
  });

  it("keeps the ordinary category controls usable when the group read fails", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [activeAccount] },
    });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [systemCategory, groceries, travel] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [] },
    });
    vi.mocked(listCategoryGroups).mockResolvedValue({ ok: false, kind: "unavailable" });
    const user = userEvent.setup();

    render(await SettingsPage());
    await openTab(user, "Categories");
    const categoriesPanel = activePanel();
    expect(within(categoriesPanel).getByRole("button", { name: "Add category" })).toBeEnabled();
    expect(within(categoriesPanel).getByText("Groceries")).toBeInTheDocument();

    await openTab(user, "Expense groups");
    const groupsPanel = activePanel();
    expect(within(groupsPanel).getByText(/Expense groups could not be loaded/)).toBeInTheDocument();
    expect(
      screen.queryByText("We could not load your finance workspace. Please refresh the page."),
    ).not.toBeInTheDocument();
  });
});
