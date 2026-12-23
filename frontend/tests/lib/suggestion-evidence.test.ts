import { describe, expect, it } from "vitest";
import { suggestionEvidenceLabel } from "@/lib/suggestion-evidence";

describe("suggestion evidence labels", () => {
  it("formats each evidence kind without inventing an accuracy percentage", () => {
    expect(suggestionEvidenceLabel(null)).toBeNull();
    expect(suggestionEvidenceLabel({ kind: "alias", used_count: null, total_count: null })).toBe(
      "Alias match",
    );
    expect(suggestionEvidenceLabel({ kind: "history", used_count: 6, total_count: 8 })).toBe(
      "Used for 6 of 8 similar transactions",
    );
    expect(suggestionEvidenceLabel({ kind: "history", used_count: 1, total_count: 1 })).toBe(
      "Used for 1 similar transaction",
    );
    expect(suggestionEvidenceLabel({ kind: "tag_name", used_count: null, total_count: null })).toBe(
      "Matched tag name in description",
    );
    expect(
      suggestionEvidenceLabel({ kind: "tag_name_partial", used_count: null, total_count: null }),
    ).toBe("Partial tag name match in description");
  });
});
