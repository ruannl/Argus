using System.Globalization;
using System.Text.RegularExpressions;

namespace argus.Server.Imports;

public sealed record ReconciliationEdge(Guid Id, int Version, string Reason);
public sealed record CorrectionSource(Guid Id, int Version);
public sealed record ReconciliationSlotRange(int First, int Count);
public sealed record ReconciliationState(int Slot,
                                         ReconciliationEdge[] Edges,
                                         string? Action = null,
                                         Guid? Target = null,
                                         string? Pending = null,
                                         bool ExactDefault = false,
                                         string? Previous = null,
                                         CorrectionSource? Correction = null,
                                         int Version = 1,
                                         Guid? PreviousTarget = null,
                                          Guid? PreviousSupport = null,
                                          ReconciliationSlotRange? SlotRange = null,
                                          int? PreviousCount = null,
                                          bool? PreviousRequiresCorrection = null,
                                          bool? AcknowledgedExact = null);

public sealed record ReconciliationCounts(int Candidates,
                                          int Singles,
                                          int Pairs,
                                          int Ambiguous,
                                          int Pending,
                                          int Exact,
                                          int Confirmed);

internal static partial class StatementReconciliationPolicy
{
    internal static bool Opposite(string left, string right) =>
        (Csv(left) && Pdf(right)) || (Pdf(left) && Csv(right));

    private static bool Csv(string value) => value is "generic_csv" or "fnb_csv" or "fnb_zip";
    private static bool Pdf(string value) => value is "standard_bank_pdf" or "fnb_credit_card_pdf" or "fnb_cheque_pdf";

    internal static IEnumerable<DateOnly> Neighbours(DateOnly date)
    {
        yield return date;
        if (date != DateOnly.MinValue) yield return date.AddDays(-1);
        if (date != DateOnly.MaxValue) yield return date.AddDays(1);
    }

    // Count invalid and competing numeric dates before testing the narrow
    // standalone d/M or d/M/yyyy grammar. Never normalize the stored text.
    [GeneratedRegex(@"\d+[/.-]\d+(?:[/.-]\d+)?", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DateLike();

    internal static string? Reason(DateOnly incomingDate,
                                   string incoming,
                                   DateOnly existingDate,
                                   string existing,
                                   bool missing)
    {
        if (incomingDate == existingDate) return "same_day";
        if (missing || incoming.Length == 0 || existing.Length == 0 || Math.Abs(existingDate.DayNumber - incomingDate.DayNumber) != 1) return null;
        if (incoming == existing) return "adjacent_text";

        MatchCollection left = DateLike().Matches(incoming);
        MatchCollection right = DateLike().Matches(existing);
        if (left.Count + right.Count != 1) return null;

        bool fromIncoming = left.Count == 1;
        Match match = fromIncoming ? left[0] : right[0];
        string text = fromIncoming ? incoming : existing;
        DateOnly other = fromIncoming ? existingDate : incomingDate;
        int end = match.Index + match.Length;
        if ((match.Index != 0 && !char.IsWhiteSpace(text[match.Index - 1])) || (end != text.Length && !char.IsWhiteSpace(text[end]))) return null;

        string[] parts = match.Value.Split('/');
        if (parts.Length is not (2 or 3) || parts[0].Length > 2 || parts[1].Length > 2 ||
            (parts.Length == 3 && parts[2] != other.Year.ToString("D4", CultureInfo.InvariantCulture)) ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int month) ||
            day != other.Day || month != other.Month || (day <= 12 && month != day)) return null;

        string remainder = StatementText.NormalizeDescription(text.Remove(match.Index, match.Length)).Normalized;
        if (remainder.Length == 0 || remainder != (fromIncoming ? existing : incoming)) return null;

        return fromIncoming ? "incoming_date_clue" : "existing_date_clue";
    }
}
