import { redirect } from "next/navigation";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";

import { auth } from "@/auth";
import { getCurrentAccount } from "@/lib/server/backend-client";
import type { CurrentAccount } from "@/lib/server/backend-client";

import AccountDetails from "@/components/account-details";
import ClearSession from "@/components/clear-session";

export const dynamic = "force-dynamic";

function ExpiredSession() {
  return (
    <main className="admin-page min-h-screen">
      <div className="admin-card">
        <div className="admin-restricted-band">
          <RestrictedMark />
          <span>Restricted area</span>
        </div>
        <h1 className="mt-5">Admin</h1>
        <ClearSession />
      </div>
    </main>
  );
}

function RestrictedMark() {
  return (
    <svg
      aria-hidden="true"
      fill="none"
      focusable="false"
      stroke="currentColor"
      strokeLinecap="round"
      strokeLinejoin="round"
      strokeWidth="1.8"
      viewBox="0 0 24 24"
    >
      <path d="M7 10V7a5 5 0 0 1 10 0v3M5 10h14v11H5z" />
    </svg>
  );
}

export default async function AdminPage() {
  return observeOperation("page.admin.data", async () => {
    const backendToken = (await auth())?.user?.backendToken;
    if (!backendToken) {
      markOperationFailure("unauthorized");
      redirect("/login");
    }

    let account: CurrentAccount | null = null;
    try {
      account = await getCurrentAccount(backendToken);
    } catch (error) {
      markAccountReadFailure(error);
      // Invalid, expired, revoked, and unavailable backend sessions all fail closed.
    }

    if (!account) {
      return <ExpiredSession />;
    }

    // The backend is the authority for admin capability; this page only renders
    // when `/v1/me` reports admin: true. Non-admins are sent to the customer home.
    if (!account.admin) {
      markOperationFailure("unauthorized");
      redirect("/home");
    }

    return (
      <main className="admin-page min-h-screen">
        <div className="admin-card">
          <div className="admin-restricted-band">
            <RestrictedMark />
            <span>Restricted area</span>
          </div>
          <header className="admin-heading">
            <h1>Admin</h1>
            <a className="admin-secondary-action" href="/home">
              Customer home
            </a>
          </header>

          <AccountDetails account={account} />
          <a className="admin-secondary-action mt-5" href="/admin/operational-health">
            Operational health
          </a>
        </div>
      </main>
    );
  });
}
