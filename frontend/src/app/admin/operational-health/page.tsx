import { redirect } from "next/navigation";
import { auth } from "@/auth";
import { getCurrentAccount } from "@/lib/server/backend-client";
import OperationalHealthView from "./operational-health-view";

export const dynamic = "force-dynamic";

export default async function OperationalHealthPage() {
  const token = (await auth())?.user?.backendToken;
  if (!token) redirect("/login");
  const account = await getCurrentAccount(token).catch(() => null);
  if (!account) return <main className="admin-page">Administrator access unavailable.</main>;
  if (!account.admin) redirect("/home");
  return (
    <main className="admin-page">
      <div className="admin-card [overflow-wrap:anywhere]">
        <a className="admin-secondary-action" href="/admin">
          Back to Admin
        </a>
        <h1 className="mt-5">Operational health</h1>
        <OperationalHealthView />
      </div>
    </main>
  );
}
