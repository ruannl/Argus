import { cookies } from "next/headers";
import { observeOperation } from "@/lib/server/operational-health/observations";

import {
  ACCOUNT_DELIVERY_QUERY,
  accountTokenCookieName,
  matchingAccountDeliveryId,
  type AccountTokenPageProps,
} from "@/lib/account-token";

import ResetPasswordForm from "./reset-password-form";

export const dynamic = "force-dynamic";

export default async function ResetPage({ searchParams }: AccountTokenPageProps) {
  return observeOperation("page.reset.data", async () => {
    const deliveryId = matchingAccountDeliveryId(
      (await searchParams)[ACCOUNT_DELIVERY_QUERY],
      (await cookies()).get(accountTokenCookieName("reset"))?.value,
    );
    const hasValidToken = deliveryId !== null;

    return (
      <main className="account-page min-h-screen">
        <div className="account-page-inner mx-auto flex min-h-screen w-full max-w-3xl flex-col px-5 py-6 sm:px-8 sm:py-8 lg:px-12">
          <section
            aria-labelledby="reset-password-title"
            className="account-card my-auto rounded-[2rem] border border-line bg-surface p-6 card-shadow sm:p-10"
          >
            <p className="account-eyebrow text-sm font-semibold tracking-[0.14em] text-accent-text uppercase">
              Account recovery
            </p>
            <h1
              className="mt-4 text-4xl leading-tight font-semibold tracking-[-0.05em] text-ink sm:text-5xl"
              id="reset-password-title"
            >
              Reset your password
            </h1>

            <div className="mt-8">
              {hasValidToken ? (
                <p className="account-description text-base leading-7 text-muted sm:text-lg sm:leading-8">
                  Choose a new password for your account.
                </p>
              ) : null}
              <ResetPasswordForm deliveryId={deliveryId} hasValidToken={hasValidToken} />
            </div>
          </section>
        </div>
      </main>
    );
  });
}
