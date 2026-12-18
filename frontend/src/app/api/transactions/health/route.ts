import { auth } from "@/auth";
import { getTransactionHealth } from "@/lib/server/backend-client";

export const dynamic = "force-dynamic";

export async function GET(request: Request): Promise<Response> {
  const headers = { "Cache-Control": "private, no-store" };
  const deny = (status: number) => new Response(null, { status, headers });
  try {
    const origin = request.headers.get("origin");
    const site = request.headers.get("sec-fetch-site");
    if ((origin && origin !== process.env.ARGUS_FRONTEND_URL) || (site && site !== "same-origin")) {
      return deny(403);
    }
    const token = (await auth())?.user?.backendToken;
    if (!token) {
      return deny(401);
    }
    const result = await getTransactionHealth(token);
    if (!result.ok) {
      return deny(
        result.kind === "unauthorized" ? 401 : result.kind === "rate_limited" ? 429 : 503,
      );
    }
    return Response.json(result.value, { headers });
  } catch {
    return deny(503);
  }
}
