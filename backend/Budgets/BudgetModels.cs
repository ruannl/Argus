using System.Globalization;
using argus.Server.Data;

namespace argus.Server.Budgets;

public static class BudgetLimits
{
    public const int BodyBytes = 16 * 1024;

    public const int MaxChanges = 100;

    public const decimal MaxAmount = 9999999999999999.99m;
}

public static class BudgetErrorCodes
{
    public const string InvalidRequest = "invalid_request";

    public const string NotFound = "not_found";

    public const string RequestTooLarge = "request_too_large";

    public const string VersionConflict = "budget_version_conflict";

    public const string CategoryIneligible = "budget_category_ineligible";

    public const string ImpactConfirmationRequired = "budget_impact_confirmation_required";

    public const string ImpactChanged = "budget_impact_changed";

    public const string Busy = "budget_busy";

    public static int StatusFor(string code) => code switch
    {
        InvalidRequest => 400,
        NotFound => 404,
        VersionConflict or CategoryIneligible or ImpactConfirmationRequired or ImpactChanged or Busy => 409,
        RequestTooLarge => 413,
        _ => 500,
    };
}

public sealed record BudgetChange(Guid CategoryId, decimal? PlannedAmount);

public sealed record BudgetPatchRequest(long ExpectedRevision, IReadOnlyList<BudgetChange> Changes);

public sealed record BudgetCategoryPlan(Guid CategoryId,
                                        string DisplayName,
                                        bool IsArchived,
                                        string? PlannedAmount,
                                        string? SuggestedAmount);

public sealed record BudgetSnapshot(string Currency,
                                    string Revision,
                                    string SuggestionCoveredMonths,
                                    IReadOnlyList<BudgetCategoryPlan> Categories);

public sealed record BudgetPatchResult(BudgetSnapshot Snapshot, int ChangedCount, int ClearedCount);

public sealed record BudgetImpactConfirmation(Guid CategoryId, long? Revision);

public sealed record BudgetImpactRequest(bool Present, BudgetImpactConfirmation? Confirmation)
{
    public static BudgetImpactRequest Absent { get; } = new(false, null);
}

public abstract record BudgetImpactOutcome
{
    public sealed record Success(CategoryRecord Category, decimal? PlannedAmount, string Confirmation) : BudgetImpactOutcome;

    public sealed record NotFound : BudgetImpactOutcome;

    public sealed record SystemCategoryImmutable : BudgetImpactOutcome;
}

public sealed class BudgetStoreException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class BudgetMoney
{
    public static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// Strict input: 1-16 ASCII whole digits, optionally a dot and one or two
    /// fractional digits. No sign, grouping, whitespace, exponent, currency
    /// symbol or numeric JSON value. Zero is not a plan.
    /// </summary>
    public static bool TryParse(string? text, out decimal amount)
    {
        amount = 0m;
        if (string.IsNullOrEmpty(text) || text.Length > 19)
        {
            return false;
        }

        int dot = text.IndexOf('.');
        string whole = dot < 0 ? text : text[..dot];
        string fraction = dot < 0 ? string.Empty : text[(dot + 1)..];
        if (whole.Length is < 1 or > 16 ||
            (dot >= 0 && fraction.Length is < 1 or > 2) ||
            !whole.All(char.IsAsciiDigit) ||
            !fraction.All(char.IsAsciiDigit))
        {
            return false;
        }

        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount))
        {
            return false;
        }

        return amount > 0m && amount <= BudgetLimits.MaxAmount;
    }
}

public static class BudgetCounts
{
    /// <summary>
    /// Newly defined count fields cross the wire as canonical decimal strings,
    /// like revisions, so a JSON number can never stand in for a count.
    /// </summary>
    public static string Format(long count) => count.ToString(CultureInfo.InvariantCulture);
}

public static class BudgetRevisions
{
    public static string Format(long revision) => revision.ToString(CultureInfo.InvariantCulture);

    public static bool TryParseExpected(string? text, out long revision) =>
        TryParseCanonical(text, out revision) && revision >= 0;

    public static bool TryParsePositive(string? text, out long revision) =>
        TryParseCanonical(text, out revision) && revision > 0;

    private static bool TryParseCanonical(string? text, out long revision)
    {
        revision = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 19)
        {
            return false;
        }

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out revision))
        {
            return false;
        }

        return string.Equals(text, Format(revision), StringComparison.Ordinal);
    }
}
