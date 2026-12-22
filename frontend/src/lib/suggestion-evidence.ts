export type SuggestionEvidenceKind = "alias" | "history" | "tag_name" | "tag_name_partial";

export type SuggestionEvidence = {
  kind: SuggestionEvidenceKind;
  used_count: number | null;
  total_count: number | null;
};

export function suggestionEvidenceLabel(
  evidence: SuggestionEvidence | null | undefined,
): string | null {
  if (!evidence) {
    return null;
  }

  switch (evidence.kind) {
    case "alias":
      return "Alias match";
    case "history":
      if (evidence.used_count !== null && evidence.total_count !== null) {
        const used = evidence.used_count;
        const total = evidence.total_count;
        if (total <= 1) {
          return used === 1
            ? "Used for 1 similar transaction"
            : `Used for ${used} similar transactions`;
        }
        return `Used for ${used} of ${total} similar transactions`;
      }
      return "Used for similar transactions before";
    case "tag_name":
      return "Matched tag name in description";
    case "tag_name_partial":
      return "Partial tag name match in description";
    default:
      return null;
  }
}
