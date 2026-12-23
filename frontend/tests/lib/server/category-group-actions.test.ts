import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("next/cache", () => ({
  revalidatePath: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  applySuggestedCategoryGroup: vi.fn(),
  createCategoryGroup: vi.fn(),
  deleteCategoryGroup: vi.fn(),
  listCategoryGroups: vi.fn(),
  renameCategoryGroup: vi.fn(),
  setCategoryGroupMembership: vi.fn(),
}));

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import {
  applySuggestedCategoryGroupAction,
  createCategoryGroupAction,
  deleteCategoryGroupAction,
  reloadCategoryGroupsAction,
  renameCategoryGroupAction,
  setCategoryGroupMembershipAction,
} from "@/lib/server/category-group-actions";
import {
  applySuggestedCategoryGroup,
  createCategoryGroup,
  deleteCategoryGroup,
  listCategoryGroups,
  renameCategoryGroup,
  setCategoryGroupMembership,
} from "@/lib/server/backend-client";

const snapshot = {
  revision: "4",
  groups: [{ id: "00000000-0000-0000-0000-0000000000e1", display_name: "Transport" }],
  categories: [
    {
      id: "00000000-0000-0000-0000-0000000000e3",
      display_name: "Fuel",
      is_archived: false,
      group_id: "00000000-0000-0000-0000-0000000000e1",
    },
  ],
  suggested_groups: [],
};

function form(entries: Record<string, string>): FormData {
  const data = new FormData();
  for (const [name, value] of Object.entries(entries)) {
    data.set(name, value);
  }
  return data;
}

function signedIn() {
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00.000Z",
    authenticated: true,
    user: { backendToken: "backend-token" },
  } as never);
}

describe("category group server actions", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(revalidatePath).mockReset();
    vi.mocked(applySuggestedCategoryGroup).mockReset();
    vi.mocked(createCategoryGroup).mockReset();
    vi.mocked(deleteCategoryGroup).mockReset();
    vi.mocked(listCategoryGroups).mockReset();
    vi.mocked(renameCategoryGroup).mockReset();
    vi.mocked(setCategoryGroupMembership).mockReset();
  });

  it("updates only after a validated snapshot and revalidates the workspace", async () => {
    signedIn();
    vi.mocked(createCategoryGroup).mockResolvedValue({ ok: true, value: snapshot });

    const result = await createCategoryGroupAction(
      form({ display_name: "Transport", expected_revision: "3" }),
    );

    expect(createCategoryGroup).toHaveBeenCalledWith("backend-token", {
      display_name: "Transport",
      expected_revision: "3",
    });
    expect(result).toEqual({
      ok: true,
      message: "Expense group created.",
      value: snapshot,
    });
    expect(revalidatePath).toHaveBeenCalledWith("/settings");
    expect(revalidatePath).toHaveBeenCalledWith("/home");
  });

  it("adds one suggested group with the presented revision", async () => {
    signedIn();
    vi.mocked(applySuggestedCategoryGroup).mockResolvedValue({ ok: true, value: snapshot });

    const result = await applySuggestedCategoryGroupAction(
      form({ display_name: "Health", expected_revision: "4" }),
    );

    expect(applySuggestedCategoryGroup).toHaveBeenCalledWith("backend-token", {
      display_name: "Health",
      expected_revision: "4",
    });
    expect(result).toEqual({
      ok: true,
      message:
        "Suggested expense group added. Existing groups and customized categories were left alone.",
      value: snapshot,
    });
    expect(revalidatePath).toHaveBeenCalledWith("/settings");
    await expect(
      applySuggestedCategoryGroupAction(form({ display_name: "Health", expected_revision: "04" })),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
    await expect(
      applySuggestedCategoryGroupAction(form({ expected_revision: "4" })),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
  });

  it("sends one explicit group id or null for membership", async () => {
    signedIn();
    vi.mocked(setCategoryGroupMembership).mockResolvedValue({ ok: true, value: snapshot });

    await setCategoryGroupMembershipAction(
      form({
        category_id: snapshot.categories[0].id,
        group_id: snapshot.groups[0].id,
        expected_revision: "4",
      }),
    );
    expect(setCategoryGroupMembership).toHaveBeenLastCalledWith(
      "backend-token",
      snapshot.categories[0].id,
      { group_id: snapshot.groups[0].id, expected_revision: "4" },
    );

    await setCategoryGroupMembershipAction(
      form({
        category_id: snapshot.categories[0].id,
        group_id: "",
        expected_revision: "4",
      }),
    );
    expect(setCategoryGroupMembership).toHaveBeenLastCalledWith(
      "backend-token",
      snapshot.categories[0].id,
      { group_id: null, expected_revision: "4" },
    );
  });

  it("renames and removes with the presented revision", async () => {
    signedIn();
    vi.mocked(renameCategoryGroup).mockResolvedValue({ ok: true, value: snapshot });
    vi.mocked(deleteCategoryGroup).mockResolvedValue({ ok: true, value: snapshot });

    await renameCategoryGroupAction(
      form({ id: snapshot.groups[0].id, display_name: "Travel", expected_revision: "4" }),
    );
    expect(renameCategoryGroup).toHaveBeenCalledWith("backend-token", snapshot.groups[0].id, {
      display_name: "Travel",
      expected_revision: "4",
    });

    await deleteCategoryGroupAction(form({ id: snapshot.groups[0].id, expected_revision: "4" }));
    expect(deleteCategoryGroup).toHaveBeenCalledWith("backend-token", snapshot.groups[0].id, "4");
  });

  it("rejects malformed revisions and ids before any backend write", async () => {
    signedIn();

    await expect(
      createCategoryGroupAction(form({ display_name: "Transport", expected_revision: "04" })),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
    await expect(
      renameCategoryGroupAction(
        form({ id: "not-a-uuid", display_name: "Travel", expected_revision: "4" }),
      ),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
    await expect(
      deleteCategoryGroupAction(form({ id: snapshot.groups[0].id, expected_revision: "-1" })),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
    await expect(
      deleteCategoryGroupAction(
        form({ id: snapshot.groups[0].id, expected_revision: "9223372036854775808" }),
      ),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });
    await expect(
      setCategoryGroupMembershipAction(
        form({ category_id: snapshot.categories[0].id, group_id: "bad", expected_revision: "4" }),
      ),
    ).resolves.toMatchObject({ ok: false, errorKind: "invalid_request" });

    expect(createCategoryGroup).not.toHaveBeenCalled();
    expect(renameCategoryGroup).not.toHaveBeenCalled();
    expect(deleteCategoryGroup).not.toHaveBeenCalled();
  });

  it("reports a stale revision without replaying and still loads the owned state", async () => {
    signedIn();
    vi.mocked(deleteCategoryGroup).mockResolvedValue({
      ok: false,
      kind: "category_group_version_conflict",
    });

    const result = await deleteCategoryGroupAction(
      form({ id: snapshot.groups[0].id, expected_revision: "3" }),
    );

    expect(result).toEqual({
      ok: false,
      errorKind: "category_group_version_conflict",
      message:
        "The expense groups changed in another tab. Reload the current configuration before trying again.",
    });
    expect(revalidatePath).not.toHaveBeenCalled();

    vi.mocked(listCategoryGroups).mockResolvedValue({ ok: true, value: snapshot });
    await expect(reloadCategoryGroupsAction()).resolves.toEqual({
      ok: true,
      message: "Groups loaded.",
      value: snapshot,
    });
    expect(listCategoryGroups).toHaveBeenCalledWith("backend-token");
  });

  it("treats a lost reply as an unknown outcome and keeps known success on cache failure", async () => {
    signedIn();
    vi.mocked(createCategoryGroup).mockRejectedValue(new Error("lost reply"));

    await expect(
      createCategoryGroupAction(form({ display_name: "Transport", expected_revision: "3" })),
    ).resolves.toEqual({
      ok: false,
      errorKind: "unknown_outcome",
      message:
        "We could not confirm whether that change was saved. Reload the current configuration before trying again.",
    });
    expect(revalidatePath).not.toHaveBeenCalled();

    vi.mocked(createCategoryGroup).mockResolvedValue({ ok: true, value: snapshot });
    vi.mocked(revalidatePath).mockImplementation(() => {
      throw new Error("cache unavailable");
    });
    await expect(
      createCategoryGroupAction(form({ display_name: "Transport", expected_revision: "3" })),
    ).resolves.toEqual({
      ok: true,
      message: "Expense group created.",
      value: snapshot,
    });
  });

  it("fails closed when the session token is missing", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    await expect(
      createCategoryGroupAction(form({ display_name: "Transport", expected_revision: "0" })),
    ).resolves.toEqual({
      ok: false,
      errorKind: "unauthorized",
      message: "Your session has expired. Please sign in again.",
    });
    expect(createCategoryGroup).not.toHaveBeenCalled();
  });
});
