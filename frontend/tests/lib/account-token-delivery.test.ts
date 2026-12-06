import { describe, expect, it } from "vitest";

import { deliveryIdForToken } from "@/lib/account-token-delivery";

describe("account token delivery identifier", () => {
  it("derives one stable identifier per token", () => {
    const first = deliveryIdForToken("a".repeat(64));

    expect(first).toBe(deliveryIdForToken("a".repeat(64)));
    expect(first).toMatch(/^[0-9a-f]{32}$/);
    expect(deliveryIdForToken("b".repeat(64))).not.toBe(first);
  });
});
