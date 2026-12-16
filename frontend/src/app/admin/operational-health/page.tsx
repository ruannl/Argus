import { redirect } from "next/navigation";
import { auth } from "@/auth";
import { getCurrentAccount } from "@/lib/server/backend-client";
import OperationalHealthView from "./operational-health-view";

export const dynamic = "force-dynamic";

const SECTIONS = ["failures", "sources", "operations", "imports"] as const;
type Section = (typeof SECTIONS)[number];

function parseSection(value: string | string[] | undefined): Section {
  const candidate = Array.isArray(value) ? value[0] : value;
  return SECTIONS.find((section) => section === candidate) ?? "failures";
}

export default async function OperationalHealthPage({
  searchParams,
}: {
  searchParams?: Promise<{ tab?: string | string[] }>;
} = {}) {
  const initialTab = parseSection((await searchParams)?.tab);
  const token = (await auth())?.user?.backendToken;
  if (!token) redirect("/login");
  const account = await getCurrentAccount(token).catch(() => null);
  if (!account) return <main className="admin-page">Administrator access unavailable.</main>;
  if (!account.admin) redirect("/home");
  return (
    <main className="admin-page">
      <div className="admin-card operational-health-card [overflow-wrap:anywhere]">
        <a className="admin-secondary-action" href="/admin">
          Back to Admin
        </a>
        <h1 className="mt-5">Operational health</h1>
        <OperationalHealthView initialTab={initialTab} />
      </div>
    </main>
  );
}
