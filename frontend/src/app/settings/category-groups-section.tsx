"use client";

import { useCallback, useEffect, useRef, useState } from "react";

import type { CategoryGroupCategory, CategoryGroupSnapshot } from "@/lib/server/backend-client";
import {
  applySuggestedCategoryGroupAction,
  createCategoryGroupAction,
  deleteCategoryGroupAction,
  reloadCategoryGroupsAction,
  renameCategoryGroupAction,
  setCategoryGroupMembershipAction,
} from "@/lib/server/category-group-actions";
import type { CategoryGroupActionResult } from "@/lib/server/category-group-actions";

import {
  BUTTON_CLASS,
  COMPACT_BUTTON_CLASS,
  COMPACT_FIELD_CLASS,
  COMPACT_ROW_CLASS,
  COMPACT_TABLE_CLASS,
  COMPACT_TD_CLASS,
  COMPACT_TH_CLASS,
  EMPTY_STATE_CLASS,
  FIELD_CLASS,
  FILTER_LABEL_CLASS,
  LABEL_CLASS,
  PRIMARY_BUTTON_CLASS,
  TABLE_WRAPPER_CLASS,
} from "./settings-ui";
import { SettingsTablePager, useTablePage } from "./settings-table";

type Notice = {
  ok: boolean;
  message: string;
};

const RELOAD_KINDS = new Set([
  "category_group_version_conflict",
  "unknown_outcome",
  "not_found",
  "category_group_category_ineligible",
]);

function GroupEditorUnavailable() {
  return (
    <section aria-labelledby="settings-category-groups-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-category-groups-title"
      >
        Expense groups
      </h2>
      <p
        className="mt-3 rounded-2xl bg-warning-soft px-5 py-4 text-sm leading-6 font-semibold text-warning-ink"
        role="status"
      >
        Expense groups could not be loaded. The category controls are still available on the
        Categories tab. Reload settings to try the group editor again.
      </p>
    </section>
  );
}

export default function CategoryGroupsSection({
  snapshot: initialSnapshot,
}: {
  snapshot: CategoryGroupSnapshot | null;
}) {
  const [snapshot, setSnapshot] = useState<CategoryGroupSnapshot | null>(initialSnapshot);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [writeLocked, setWriteLocked] = useState(false);
  // A removal confirmation is bound to the group and the revision it was
  // opened against. A refreshed snapshot cancels it instead of silently
  // rebinding the destructive intent to newer membership.
  const [removing, setRemoving] = useState<{ id: string; revision: string } | null>(null);
  const [membershipQuery, setMembershipQuery] = useState("");
  const [membershipGroup, setMembershipGroup] = useState("all");
  const [membershipStatus, setMembershipStatus] = useState("all");
  const [groupQuery, setGroupQuery] = useState("");
  const writeLockedRef = useRef(false);
  const inFlightRef = useRef(false);

  const adoptSnapshot = useCallback((next: CategoryGroupSnapshot) => {
    setSnapshot(next);
    setRemoving((current) =>
      current !== null && current.revision !== next.revision ? null : current,
    );
    setMembershipGroup((current) =>
      current === "all" ||
      current === "ungrouped" ||
      next.groups.some((group) => group.id === current)
        ? current
        : "all",
    );
  }, []);

  useEffect(() => {
    if (initialSnapshot === null || writeLockedRef.current || inFlightRef.current) {
      return;
    }
    adoptSnapshot(initialSnapshot);
  }, [adoptSnapshot, initialSnapshot]);

  function lockWrites() {
    writeLockedRef.current = true;
    setWriteLocked(true);
  }

  function unlockWrites() {
    writeLockedRef.current = false;
    setWriteLocked(false);
  }

  async function reloadGroups(reason: string | null) {
    try {
      const reloaded = await reloadCategoryGroupsAction();
      if (reloaded.ok && reloaded.value) {
        adoptSnapshot(reloaded.value);
        unlockWrites();
        setNotice({
          ok: false,
          message: reason
            ? `${reason} The current groups are now loaded; review them before another change.`
            : reloaded.message,
        });
        return;
      }

      lockWrites();
      setNotice({
        ok: false,
        message: reason
          ? `${reason} The current groups could not be loaded. Reload settings before another change.`
          : reloaded.message,
      });
    } catch {
      lockWrites();
      setNotice({
        ok: false,
        message: "The current groups could not be loaded. Reload settings before another change.",
      });
    }
  }

  async function handleResult(result: CategoryGroupActionResult) {
    if (result.ok && result.value) {
      adoptSnapshot(result.value);
      unlockWrites();
      setNotice({ ok: true, message: result.message });
      setRemoving(null);
      return;
    }

    setNotice({ ok: false, message: result.message });
    if (result.errorKind && RELOAD_KINDS.has(result.errorKind)) {
      // Lock before awaiting the recovery read so no other write can start
      // against either the old revision or an unconfirmed commit.
      lockWrites();
      await reloadGroups(result.message);
    }
  }

  async function submit(
    action: (formData: FormData) => Promise<CategoryGroupActionResult>,
    formData: FormData,
  ) {
    if (inFlightRef.current || writeLockedRef.current) {
      return;
    }

    inFlightRef.current = true;
    try {
      let result: CategoryGroupActionResult;
      try {
        result = await action(formData);
      } catch {
        result = {
          ok: false,
          errorKind: "unknown_outcome",
          message:
            "We could not confirm whether that change was saved. Reload the current configuration before trying again.",
        };
      }
      await handleResult(result);
    } finally {
      inFlightRef.current = false;
    }
  }

  const groupsById = new Map((snapshot?.groups ?? []).map((group) => [group.id, group]));
  const membersByGroup = new Map<string, CategoryGroupCategory[]>();
  for (const category of snapshot?.categories ?? []) {
    if (category.group_id) {
      const members = membersByGroup.get(category.group_id) ?? [];
      members.push(category);
      membersByGroup.set(category.group_id, members);
    }
  }

  const filteredCategories = (snapshot?.categories ?? []).filter((category) => {
    const query = membershipQuery.trim().toLowerCase();
    if (query && !category.display_name.toLowerCase().includes(query)) {
      return false;
    }
    if (membershipGroup === "ungrouped" && category.group_id !== null) {
      return false;
    }
    if (
      membershipGroup !== "all" &&
      membershipGroup !== "ungrouped" &&
      category.group_id !== membershipGroup
    ) {
      return false;
    }
    if (membershipStatus === "active" && category.is_archived) {
      return false;
    }
    if (membershipStatus === "archived" && !category.is_archived) {
      return false;
    }
    return true;
  });

  const filteredGroups = (snapshot?.groups ?? []).filter((group) => {
    const search = groupQuery.trim().toLowerCase();
    return !search || group.display_name.toLowerCase().includes(search);
  });
  const groupTable = useTablePage(filteredGroups);
  const membershipTable = useTablePage(filteredCategories);

  if (snapshot === null) {
    return <GroupEditorUnavailable />;
  }

  const availableSuggestions = snapshot.suggested_groups.filter((group) => !group.already_exists);

  return (
    <section aria-labelledby="settings-category-groups-title">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h2
          className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
          id="settings-category-groups-title"
        >
          Expense groups
        </h2>
        <button className={BUTTON_CLASS} onClick={() => void reloadGroups(null)} type="button">
          Reload groups
        </button>
      </div>
      <p className="mt-3 max-w-2xl text-sm leading-7 text-muted">
        Groups combine Expense categories in Overview → Summary. Moving or removing a category also
        regroups past reporting periods; transactions keep their own category, amount and date.
        Removing a group leaves its categories ungrouped and does not delete categories or
        transactions.
      </p>

      {notice ? (
        <p
          className={`mt-4 rounded-2xl px-4 py-3 text-sm leading-6 font-semibold ${
            notice.ok ? "bg-success-soft text-success-ink" : "bg-warning-soft text-warning-ink"
          }`}
          role={notice.ok ? "status" : "alert"}
        >
          {notice.message}
        </p>
      ) : null}

      {writeLocked ? (
        <p className="mt-3 text-sm leading-6 text-warning-ink" role="alert">
          Group changes are locked until the current configuration is read again.
        </p>
      ) : null}

      <section
        aria-labelledby="suggested-groups-title"
        className="mt-5 rounded-xl border border-line bg-surface p-4"
      >
        <h3 className="text-lg font-semibold text-ink" id="suggested-groups-title">
          Suggested groups
        </h3>
        {availableSuggestions.length === 0 ? (
          <p className="mt-2 text-sm leading-6 text-muted">
            All suggested expense groups are already present.
          </p>
        ) : (
          <>
            <p className="mt-2 max-w-2xl text-sm leading-7 text-muted">
              Add any suggested group you want. Only active default Expense categories with matching
              names that are not already in a group are assigned; existing groups and customized
              categories are left alone.
            </p>
            <ul className="mt-3 flex flex-wrap items-start gap-2">
              {availableSuggestions.map((group) => (
                <li
                  className="w-full max-w-full rounded-lg border border-dashed border-suggestion-line bg-suggestion-soft p-2.5 text-suggestion-ink sm:w-fit"
                  key={group.display_name}
                >
                  <div className="flex items-start gap-2">
                    <div className="min-w-0">
                      <p className="text-sm font-semibold text-suggestion-ink">
                        {group.display_name}
                      </p>
                      <p className="mt-1 text-xs leading-5 text-suggestion-ink">
                        {group.categories.join(" · ")}
                      </p>
                    </div>
                    <form
                      action={async (formData) => {
                        await submit(applySuggestedCategoryGroupAction, formData);
                      }}
                      className="ml-auto shrink-0"
                    >
                      <input name="display_name" type="hidden" value={group.display_name} />
                      <input name="expected_revision" type="hidden" value={snapshot.revision} />
                      <button
                        aria-label={`Add suggested group ${group.display_name}`}
                        className="rounded-full border border-suggestion-line bg-surface px-2.5 py-1 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                        disabled={writeLocked}
                        type="submit"
                      >
                        Add
                      </button>
                    </form>
                  </div>
                </li>
              ))}
            </ul>
          </>
        )}
      </section>

      <form
        action={async (formData) => {
          await submit(createCategoryGroupAction, formData);
        }}
        className="finance-unboxed mt-5 flex flex-wrap items-end gap-3"
      >
        <input name="expected_revision" type="hidden" value={snapshot.revision} />
        <div className="min-w-[12rem] flex-1">
          <label className={LABEL_CLASS} htmlFor="new-category-group-name">
            New group name
          </label>
          <input
            className={FIELD_CLASS}
            disabled={writeLocked}
            id="new-category-group-name"
            name="display_name"
            placeholder="e.g. Transport"
            required
          />
        </div>
        <button className={PRIMARY_BUTTON_CLASS} disabled={writeLocked} type="submit">
          Create group
        </button>
      </form>

      {snapshot.groups.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No expense groups yet.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[12rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="groups-search">
                Search groups
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="groups-search"
                onChange={(event) => {
                  setGroupQuery(event.target.value);
                  groupTable.resetPage();
                }}
                placeholder="Filter by group name"
                type="search"
                value={groupQuery}
              />
            </div>
          </div>
          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Expense groups"
              className={`${COMPACT_TABLE_CLASS} min-w-[46rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Group
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Categories in group
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {groupTable.visible.map((group) => (
                  <tr className={COMPACT_ROW_CLASS} key={group.id}>
                    <td className={COMPACT_TD_CLASS}>
                      <p className="text-xs font-semibold text-ink">{group.display_name}</p>
                    </td>
                    <td className={COMPACT_TD_CLASS}>
                      {(membersByGroup.get(group.id) ?? []).length === 0 ? (
                        <span className="text-xs text-muted">No categories</span>
                      ) : (
                        <ul
                          className="flex flex-wrap gap-1"
                          aria-label={`Categories in ${group.display_name}`}
                        >
                          {(membersByGroup.get(group.id) ?? []).map((category) => (
                            <li
                              className="rounded-full bg-elevated px-2 py-0.5 text-[10px] font-semibold text-ink"
                              key={category.id}
                            >
                              {category.display_name}
                              {category.is_archived ? " (archived)" : ""}
                            </li>
                          ))}
                        </ul>
                      )}
                    </td>
                    <td className={COMPACT_TD_CLASS}>
                      <div className="flex flex-wrap items-start justify-end gap-1.5">
                        <form
                          action={async (formData) => {
                            await submit(renameCategoryGroupAction, formData);
                          }}
                          className="flex flex-wrap items-center gap-1.5"
                        >
                          <input name="id" type="hidden" value={group.id} />
                          <input name="expected_revision" type="hidden" value={snapshot.revision} />
                          <div>
                            <label
                              className="sr-only"
                              htmlFor={`rename-group-${group.id}`}
                            >{`New name for ${group.display_name}`}</label>
                            <input
                              className={`${COMPACT_FIELD_CLASS} min-w-[10rem]`}
                              defaultValue={group.display_name}
                              disabled={writeLocked}
                              id={`rename-group-${group.id}`}
                              key={`${group.id}-${group.display_name}-${snapshot.revision}`}
                              name="display_name"
                              required
                            />
                          </div>
                          <button
                            className={COMPACT_BUTTON_CLASS}
                            disabled={writeLocked}
                            type="submit"
                          >
                            Rename
                          </button>
                        </form>
                        {removing?.id === group.id && removing.revision === snapshot.revision ? (
                          <form
                            action={async (formData) => {
                              await submit(deleteCategoryGroupAction, formData);
                            }}
                            className="flex flex-wrap items-center gap-1.5"
                          >
                            <input name="id" type="hidden" value={group.id} />
                            <input
                              name="expected_revision"
                              type="hidden"
                              value={removing.revision}
                            />
                            <span className="text-[10px] leading-5 text-warning-ink">
                              Ungroup these categories?
                            </span>
                            <button
                              className={COMPACT_BUTTON_CLASS}
                              disabled={writeLocked}
                              type="submit"
                            >
                              Confirm remove {group.display_name}
                            </button>
                            <button
                              className={COMPACT_BUTTON_CLASS}
                              onClick={() => setRemoving(null)}
                              type="button"
                            >
                              Cancel remove {group.display_name}
                            </button>
                          </form>
                        ) : (
                          <button
                            aria-label={`Remove ${group.display_name}`}
                            className={COMPACT_BUTTON_CLASS}
                            disabled={writeLocked}
                            onClick={() =>
                              setRemoving({ id: group.id, revision: snapshot.revision })
                            }
                            type="button"
                          >
                            Remove
                          </button>
                        )}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
            {groupTable.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">No groups match these filters.</p>
            ) : null}
          </div>
          <SettingsTablePager
            end={groupTable.end}
            label="groups"
            onPage={groupTable.setPage}
            onPageSize={groupTable.setPageSize}
            page={groupTable.page}
            pageCount={groupTable.pageCount}
            pageSize={groupTable.pageSize}
            start={groupTable.start}
            total={filteredGroups.length}
          />
        </>
      )}

      <h4 className="mt-8 text-lg font-semibold text-ink">Category membership</h4>
      <p className="mt-2 max-w-2xl text-sm leading-7 text-muted">
        Each Expense category can belong to one group or stay ungrouped. Choose a different group
        and save to move it, or use <strong>Remove</strong> to make it ungrouped. This never deletes
        the category or its transactions. Archived Expense categories remain available for
        historical reporting; the system Uncategorised bucket is never part of a group.
      </p>

      {snapshot.categories.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No Expense categories exist yet.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[12rem] flex-1">
              <label className="text-xs font-semibold text-muted" htmlFor="membership-search">
                Search categories
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="membership-search"
                onChange={(event) => {
                  setMembershipQuery(event.target.value);
                  membershipTable.resetPage();
                }}
                placeholder="Filter by category name"
                type="search"
                value={membershipQuery}
              />
            </div>
            <div>
              <label className="text-xs font-semibold text-muted" htmlFor="membership-group-filter">
                Filter by group
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="membership-group-filter"
                onChange={(event) => {
                  setMembershipGroup(event.target.value);
                  membershipTable.resetPage();
                }}
                value={membershipGroup}
              >
                <option value="all">All groups</option>
                <option value="ungrouped">Ungrouped</option>
                {snapshot.groups.map((group) => (
                  <option key={group.id} value={group.id}>
                    {group.display_name}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label
                className="text-xs font-semibold text-muted"
                htmlFor="membership-status-filter"
              >
                Filter by status
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="membership-status-filter"
                onChange={(event) => {
                  setMembershipStatus(event.target.value);
                  membershipTable.resetPage();
                }}
                value={membershipStatus}
              >
                <option value="all">All statuses</option>
                <option value="active">Active</option>
                <option value="archived">Archived</option>
              </select>
            </div>
          </div>

          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Expense category membership"
              className={`${COMPACT_TABLE_CLASS} min-w-[34rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Expense category
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Group and actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {membershipTable.visible.map((category) => (
                  <tr className="border-b border-line last:border-0" key={category.id}>
                    <td className="px-2 py-1.5 align-middle">
                      <p className="text-xs font-semibold text-ink">
                        {category.display_name}
                        {category.is_archived ? (
                          <span className="ml-1 text-[10px] font-semibold text-warning-text">
                            Archived
                          </span>
                        ) : null}
                      </p>
                    </td>
                    <td className="px-2 py-1.5 align-middle">
                      <div className="flex flex-wrap items-center justify-end gap-1.5">
                        <form
                          action={async (formData) => {
                            await submit(setCategoryGroupMembershipAction, formData);
                          }}
                          className="flex items-center gap-1.5"
                        >
                          <input name="category_id" type="hidden" value={category.id} />
                          <input name="expected_revision" type="hidden" value={snapshot.revision} />
                          <div>
                            <label
                              className="sr-only"
                              htmlFor={`category-group-${category.id}`}
                            >{`Group for ${category.display_name}`}</label>
                            <select
                              className="rounded-lg border border-line bg-page px-2 py-1 text-xs text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                              defaultValue={category.group_id ?? ""}
                              disabled={writeLocked}
                              id={`category-group-${category.id}`}
                              key={`${category.id}-${category.group_id ?? "none"}-${snapshot.revision}`}
                              name="group_id"
                            >
                              <option value="">Ungrouped</option>
                              {snapshot.groups.map((group) => (
                                <option key={group.id} value={group.id}>
                                  {groupsById.get(group.id)?.display_name ?? group.display_name}
                                </option>
                              ))}
                            </select>
                          </div>
                          <button
                            aria-label={`Save group for ${category.display_name}`}
                            className="inline-flex items-center justify-center rounded-md border border-line px-2 py-1 text-xs font-semibold text-ink transition hover:border-ink disabled:opacity-60"
                            disabled={writeLocked}
                            type="submit"
                          >
                            Save
                          </button>
                        </form>
                        {category.group_id ? (
                          <form
                            action={async (formData) => {
                              await submit(setCategoryGroupMembershipAction, formData);
                            }}
                          >
                            <input name="category_id" type="hidden" value={category.id} />
                            <input name="group_id" type="hidden" value="" />
                            <input
                              name="expected_revision"
                              type="hidden"
                              value={snapshot.revision}
                            />
                            <button
                              aria-label={`Remove ${category.display_name} from group`}
                              className="inline-flex items-center justify-center rounded-md border border-line px-2 py-1 text-xs font-semibold text-ink transition hover:border-ink disabled:opacity-60"
                              disabled={writeLocked}
                              type="submit"
                            >
                              Remove
                            </button>
                          </form>
                        ) : null}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
            {membershipTable.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">
                No Expense categories match these filters.
              </p>
            ) : null}
          </div>

          <SettingsTablePager
            end={membershipTable.end}
            label="categories"
            onPage={membershipTable.setPage}
            onPageSize={membershipTable.setPageSize}
            page={membershipTable.page}
            pageCount={membershipTable.pageCount}
            pageSize={membershipTable.pageSize}
            start={membershipTable.start}
            total={filteredCategories.length}
          />
        </>
      )}
    </section>
  );
}
