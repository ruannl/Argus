import { describe, expect, it } from "vitest";
import { isSnapshot, operations } from "@/app/admin/operational-health/contract";
import { sample } from "./sample";

describe("operational health contract", () => {
  it("accepts the transaction health call label", () => {
    expect(operations).toContain("transactions.health");
    const snapshot = {
      ...sample,
      metrics: [{ ...sample.metrics[0], operation: "transactions.health" }],
    };
    expect(isSnapshot(snapshot)).toBe(true);
  });
});
