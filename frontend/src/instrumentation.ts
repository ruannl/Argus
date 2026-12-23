import type { Instrumentation } from "next";

export async function register() {
  if (
    process.env.NEXT_RUNTIME === "nodejs" &&
    process.env.NEXT_PHASE !== "phase-production-build"
  ) {
    try {
      const { startProducer } = await import("@/lib/server/operational-health/producer");
      startProducer();
    } catch {
      // Optional telemetry does not own application startup.
    }
  }
}

export const onRequestError: Instrumentation.onRequestError = async (error, _request, context) => {
  if (process.env.NEXT_RUNTIME !== "nodejs" || context.routerKind !== "App Router") return;
  try {
    const { observeFrameworkError } = await import("@/lib/server/operational-health/framework");
    observeFrameworkError(error, context.routePath, context.routeType);
  } catch {
    // An observation cannot replace framework error handling.
  }
};
