import { OPERATIONAL_HEALTH_PROBE_HEADER } from "@/lib/brand";
import { ownProbeReply } from "@/lib/server/operational-health/producer";

export const dynamic = "force-dynamic";

export function GET(request: Request): Response {
  const proof = ownProbeReply(request);
  const headers = new Headers({ "Cache-Control": "no-store" });
  if (proof) headers.set(OPERATIONAL_HEALTH_PROBE_HEADER, proof);
  return new Response(null, {
    status: proof ? 204 : 404,
    headers,
  });
}
