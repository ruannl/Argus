"use client";

import { useState } from "react";

import { createCategoryAction, createMerchantTagAction } from "@/lib/server/finance-actions";
import type { Category, MerchantTag, UserCategoryKind } from "@/lib/server/backend-client";

type CreationFormProps = {
  disabled: boolean;
  labelContext: string;
  onBusyChange: (busy: boolean) => void;
  onError: (message: string) => void;
};

type CreateTagFormProps = CreationFormProps & {
  onCreated: (tag: MerchantTag) => void;
};

export function CreateTagForm({
  disabled,
  labelContext,
  onBusyChange,
  onCreated,
  onError,
}: CreateTagFormProps) {
  const [pending, setPending] = useState(false);
  const unavailable = disabled || pending;

  return (
    <form
      action={async (formData) => {
        if (unavailable) {
          return;
        }
        setPending(true);
        onBusyChange(true);
        try {
          const result = await createMerchantTagAction(formData);
          if (!result.ok || !result.value) {
            onError(result.message);
            return;
          }
          onCreated(result.value);
        } catch {
          onError("The tag could not be created. Check your connection and try again.");
        } finally {
          setPending(false);
          onBusyChange(false);
        }
      }}
      className="mt-3 flex flex-wrap items-end gap-2"
    >
      <label className="grid min-w-[10rem] flex-1 gap-1 text-xs font-semibold text-ink">
        New tag
        <input
          aria-label={`New tag name for ${labelContext}`}
          className="rounded-lg border border-line bg-page px-2 py-1.5 text-sm font-normal text-ink"
          disabled={unavailable}
          name="display_name"
          placeholder="e.g. Landlord"
          required
        />
      </label>
      <button
        aria-label={`Create and add a tag for ${labelContext}`}
        className="w-fit rounded-full border border-line bg-page px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
        disabled={unavailable}
        type="submit"
      >
        {pending ? "Creating…" : "Create and add"}
      </button>
    </form>
  );
}

type CreateCategoryFormProps = CreationFormProps & {
  defaultKind: UserCategoryKind;
  onCreated: (category: Category) => void;
};

export function CreateCategoryForm({
  defaultKind,
  disabled,
  labelContext,
  onBusyChange,
  onCreated,
  onError,
}: CreateCategoryFormProps) {
  const [pending, setPending] = useState(false);
  const unavailable = disabled || pending;

  return (
    <form
      action={async (formData) => {
        if (unavailable) {
          return;
        }
        setPending(true);
        onBusyChange(true);
        try {
          const result = await createCategoryAction(formData);
          if (!result.ok || !result.value) {
            onError(result.message);
            return;
          }
          onCreated(result.value);
        } catch {
          onError("The category could not be created. Check your connection and try again.");
        } finally {
          setPending(false);
          onBusyChange(false);
        }
      }}
      className="mt-3 flex flex-wrap items-end gap-2"
    >
      <label className="grid min-w-[9rem] flex-1 gap-1 text-xs font-semibold text-ink">
        New category
        <input
          aria-label={`New category name for ${labelContext}`}
          className="rounded-lg border border-line bg-page px-2 py-1.5 text-sm font-normal text-ink"
          disabled={unavailable}
          name="display_name"
          placeholder="e.g. Pet care"
          required
        />
      </label>
      <label className="grid w-24 gap-1 text-xs font-semibold text-ink">
        Kind
        <select
          aria-label={`New category kind for ${labelContext}`}
          className="rounded-lg border border-line bg-page px-2 py-1.5 text-sm font-normal text-ink"
          defaultValue={defaultKind}
          disabled={unavailable}
          name="kind"
        >
          <option value="Expense">Expense</option>
          <option value="Income">Income</option>
          <option value="Transfer">Transfer</option>
          <option value="Excluded">Excluded</option>
        </select>
      </label>
      <button
        aria-label={`Create and add a category for ${labelContext}`}
        className="w-fit rounded-full border border-line bg-page px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
        disabled={unavailable}
        type="submit"
      >
        {pending ? "Creating…" : "Create and add"}
      </button>
    </form>
  );
}
