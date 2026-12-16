import { cookies } from "next/headers";
import { observeOperation } from "@/lib/server/operational-health/observations";
import Link from "next/link";

import {
  ACCOUNT_DELIVERY_QUERY,
  accountTokenCookieName,
  matchingAccountDeliveryId,
  type AccountTokenPageProps,
} from "@/lib/account-token";
import { PRODUCT_NAME } from "@/lib/brand";

import ConfirmControl from "./confirm-control";

export const dynamic = "force-dynamic";

export default async function VerifyPage({ searchParams }: AccountTokenPageProps) {
  return observeOperation("page.verify.data", async () => {
    const deliveryId = matchingAccountDeliveryId(
      (await searchParams)[ACCOUNT_DELIVERY_QUERY],
      (await cookies()).get(accountTokenCookieName("verify"))?.value,
    );
    const hasValidToken = deliveryId !== null;

    return (
      <main className="account-page min-h-screen">
        <div className="account-page-inner mx-auto flex min-h-screen w-full max-w-3xl flex-col px-5 py-6 sm:px-8 sm:py-8 lg:px-12">
          <Link
            className="back-link account-back-link inline-flex w-fit items-center gap-2 rounded-full px-2 py-1 text-sm font-semibold text-muted transition hover:text-ink"
            href="/"
          >
            <span aria-hidden="true" className="text-lg leading-none">
              ←
            </span>
            Back to {PRODUCT_NAME}
          </Link>

          <section
            aria-labelledby="verify-title"
            className="account-card my-auto rounded-[2rem] border border-line bg-surface p-6 card-shadow sm:p-10"
          >
            <p className="account-eyebrow text-sm font-semibold tracking-[0.14em] text-accent-text uppercase">
              Email verification
            </p>
            <h1
              className="mt-4 text-4xl leading-tight font-semibold tracking-[-0.05em] text-ink sm:text-5xl"
              id="verify-title"
            >
              Verify your email
            </h1>

            <div className="mt-8">
              {hasValidToken ? (
                <p className="account-description text-base leading-7 text-muted sm:text-lg sm:leading-8">
                  Choose a password to verify your email and activate your account.
                </p>
              ) : null}
              <ConfirmControl deliveryId={deliveryId} hasValidToken={hasValidToken} />
            </div>
          </section>
        </div>
      </main>
    );
  });
}
