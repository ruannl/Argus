import Link from "next/link";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";
import { redirect } from "next/navigation";

import { auth } from "@/auth";
import AppShell from "@/components/app-shell";
import WorkspaceExpired from "@/components/workspace-expired";
import { parseReviewReturnPath } from "@/lib/goal-return";
import {
  getCurrentAccount,
  getImportReview,
  listCategories,
  listMerchantTags,
  listSuggestionExclusions,
} from "@/lib/server/backend-client";
import type { ImportErrorKind } from "@/lib/server/backend-client";
import CommitRecovery from "./commit-recovery";
import ReviewWorkspace from "./review-workspace";
import { DEFAULT_REVIEW_PAGE_SIZE, REVIEW_PAGE_SIZES } from "./review-page-sizes";

export const dynamic = "force-dynamic";

const REVIEW_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function parsePageSize(value: string | undefined): number {
  const parsed = Number.parseInt(value ?? "", 10);
  return REVIEW_PAGE_SIZES.includes(parsed as (typeof REVIEW_PAGE_SIZES)[number])
    ? parsed
    : DEFAULT_REVIEW_PAGE_SIZE;
}

function ReviewUnavailable({
  kind,
  reviewId,
  returnTo,
}: {
  kind: ImportErrorKind;
  reviewId: string;
  returnTo?: string | null;
}) {
  const message =
    kind === "review_expired"
      ? "This review has expired. If you started a commit, check the exact attempt saved in this tab before starting a new review."
      : kind === "not_found"
        ? "That review no longer exists. If you started a commit, this browser can only check the exact attempt saved in this tab."
        : "That review could not be loaded. If you started a commit, this browser can only check the exact attempt saved in this tab.";
  return (
    <section className="mt-8 rounded-[2rem] border border-line bg-surface p-6 card-shadow sm:p-8">
      <h2 className="text-2xl font-semibold tracking-[-0.03em] text-ink">Review unavailable</h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">{message}</p>
      <CommitRecovery reviewId={reviewId} showNoRecordNotice signInReturnTo={returnTo} />
      <Link
        className="primary-link mt-5 inline-flex items-center justify-center rounded-full px-5 py-3 text-sm font-bold"
        href="/imports"
      >
        Back to imports
      </Link>
    </section>
  );
}

export default async function ReviewPage({
  params,
  searchParams,
}: {
  params: Promise<{ id: string }>;
  searchParams: Promise<{
    page?: string;
    page_size?: string;
    sort_direction?: string;
    duplicates?: string;
    comparison?: string;
    repeats?: string;
    untagged?: string;
  }>;
}) {
  return observeOperation("page.import_review.data", async () => {
    const { id } = await params;
    const {
      page: pageParam,
      page_size: pageSizeParam,
      sort_direction: sortParam,
      duplicates: duplicatesParam,
      comparison: comparisonParam,
      repeats: repeatsParam,
      untagged: untaggedParam,
    } = await searchParams;
    const page = Math.max(1, Number.parseInt(pageParam ?? "1", 10) || 1);
    const pageSize = parsePageSize(pageSizeParam);
    const sortDirection = sortParam === "desc" ? "desc" : "asc";
    const possibleOnly = duplicatesParam === "possible";
    const excludePossible = duplicatesParam === "exclude";
    const excludeComparison = comparisonParam === "exclude";
    const repeatsInFile = repeatsParam === "file";
    const untaggedOnly = untaggedParam === "true";

    const returnQuery = new URLSearchParams({
      page: String(page),
      page_size: String(pageSize),
      sort_direction: sortDirection,
    });
    if (possibleOnly) {
      returnQuery.set("duplicates", "possible");
    } else if (excludePossible) {
      returnQuery.set("duplicates", "exclude");
    }
    if (excludeComparison) {
      returnQuery.set("comparison", "exclude");
    }
    if (repeatsInFile) {
      returnQuery.set("repeats", "file");
    }
    if (untaggedOnly) {
      returnQuery.set("untagged", "true");
    }
    const reviewId = REVIEW_ID_PATTERN.test(id) ? id.toLowerCase() : id;
    const reviewReturn = parseReviewReturnPath(
      `/imports/review/${reviewId}?${returnQuery.toString()}`,
    );

    const token = (await auth())?.user?.backendToken;
    if (!token) {
      markOperationFailure("unauthorized");
      redirect(
        reviewReturn === null ? "/login" : `/login?returnTo=${encodeURIComponent(reviewReturn)}`,
      );
    }

    let account = null;
    try {
      account = await getCurrentAccount(token);
    } catch (error) {
      markAccountReadFailure(error);
      // Fail closed below.
    }
    if (!account) {
      return <WorkspaceExpired returnTo={reviewReturn} />;
    }

    const [review, tags, categories, exclusions] = await Promise.all([
      getImportReview(
        token,
        reviewId,
        page,
        pageSize,
        sortDirection,
        possibleOnly,
        untaggedOnly,
        repeatsInFile,
        excludePossible,
        excludeComparison,
      ),
      listMerchantTags(token),
      listCategories(token),
      listSuggestionExclusions(token),
    ]);

    if (!review.ok) {
      markOperationFailure(review.authRequired ? "unauthorized" : review.kind);
      return (
        <AppShell
          account={account}
          activeNav="imports"
          description="Review a statement before committing it."
          title="Import review"
        >
          <ReviewUnavailable kind={review.kind} reviewId={reviewId} returnTo={reviewReturn} />
        </AppShell>
      );
    }
    if (!tags.ok) markOperationFailure(tags.kind);
    if (!categories.ok) markOperationFailure(categories.kind);
    if (!exclusions.ok) markOperationFailure(exclusions.kind);
    const excludedKeywords = exclusions.ok
      ? exclusions.value.suggestion_exclusions.map((item) => item.keyword)
      : [];

    return (
      <AppShell
        account={account}
        activeNav="imports"
        description="Every source row is read-only. Decide comparison matches, skip, duplicate override, category and tags before committing."
        title="Import review"
      >
        <ReviewWorkspace
          pageSize={pageSize}
          possibleOnly={possibleOnly}
          excludePossible={excludePossible}
          excludeComparison={excludeComparison}
          repeatsInFile={repeatsInFile}
          review={review.value}
          untaggedOnly={untaggedOnly}
          categories={categories.ok ? categories.value.categories : []}
          categoriesUnavailable={!categories.ok}
          excludedKeywords={excludedKeywords}
          exclusionsUnavailable={!exclusions.ok}
          sortDirection={sortDirection}
          tags={tags.ok ? tags.value.merchant_tags : []}
        />
      </AppShell>
    );
  });
}
