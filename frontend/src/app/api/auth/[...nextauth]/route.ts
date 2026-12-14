import type { NextRequest } from "next/server";

import { handlers } from "@/auth";
import { isForeignHost } from "@/lib/server/auth-host";
import { observeOperation } from "@/lib/server/operational-health/observations";

function foreignHost(request: NextRequest): Response | null {
  const blocked = isForeignHost(request.headers, {
    frontendUrl: process.env.ARGUS_FRONTEND_URL,
    trustHost: process.env.ARGUS_AUTH_TRUST_HOST,
  });

  // Reject before Auth.js runs. Auth.js rewrites a request origin to the pinned
  // AUTH_URL, so without this check a request for a foreign host would be
  // normalised and served rather than refused. The bodyless status keeps the
  // accepted-host policy out of the response.
  return blocked ? new Response(null, { status: 400 }) : null;
}

export async function GET(request: NextRequest): Promise<Response> {
  return observeOperation(
    "route.auth.get",
    async () => foreignHost(request) ?? handlers.GET(request),
  );
}

export async function POST(request: NextRequest): Promise<Response> {
  return observeOperation(
    "route.auth.post",
    async () => foreignHost(request) ?? handlers.POST(request),
  );
}
