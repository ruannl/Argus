using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using argus.Server.Data;
using argus.Server.Data.Entities;

namespace argus.Server.Goals;

/// <summary>The two immutable goal meanings accepted by the product contract.</summary>
public static partial class GoalKinds
{
    public const string Reserve = "reserve";
    public const string PlannedExpense = "planned_expense";

    public static bool IsValid(string? kind) => kind is Reserve or PlannedExpense;
}

/// <summary>The immutable movement kinds in a goal ledger.</summary>
public static partial class GoalEntryKinds
{
    public const string Contribution = "contribution";
    public const string Withdrawal = "withdrawal";
    public const string PaidCost = "paid_cost";
    public const string Refund = "refund";
    public const string Reversal = "reversal";

    public static bool IsValid(string? kind) =>
        kind is Contribution or Withdrawal or PaidCost or Refund or Reversal;
}

public static class GoalEntrySources
{
    public const string Reserve = "reserve";
    public const string Outside = "outside";

    public static bool IsValid(string? source) => source is Reserve or Outside;
}

/// <summary>
/// Exact money handling for goal inputs and outputs. Inputs are strings so a
/// JSON number can never lose cents or exceed 2^53 silently; arithmetic uses
/// integer cents throughout.
/// </summary>
public static partial class GoalMoney
{
    [GeneratedRegex("^[0-9]{1,16}(\\.[0-9]{1,2})?$", RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();

    public static bool TryParse(string? value, out long cents)
    {
        cents = 0;
        if (value is null || !AmountPattern().IsMatch(value))
        {
            return false;
        }

        int dot = value.IndexOf('.', StringComparison.Ordinal);
        string wholeText = dot < 0 ? value : value[..dot];
        string fractionText = dot < 0 ? string.Empty : value[(dot + 1)..];
        if (!long.TryParse(wholeText, NumberStyles.None, CultureInfo.InvariantCulture, out long whole))
        {
            return false;
        }

        long fraction = 0;
        if (fractionText.Length > 0)
        {
            fraction = long.Parse(fractionText, NumberStyles.None, CultureInfo.InvariantCulture) *
                       (fractionText.Length == 1 ? 10 : 1);
        }

        cents = checked((whole * 100) + fraction);
        return cents <= GoalLimits.MaxAmountCents;
    }

    public static string Format(long cents) => Format(new BigInteger(cents));

    public static string Format(BigInteger cents)
    {
        BigInteger whole = BigInteger.Divide(cents, 100);
        BigInteger fraction = BigInteger.Remainder(cents, 100);
        return string.Create(CultureInfo.InvariantCulture, $"{whole}.{(int)fraction:00}");
    }

    public static long ToCents(decimal amount) =>
        decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.ToZero));
}

public static partial class GoalRevision
{
    [GeneratedRegex("^[1-9][0-9]{0,18}$", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionPattern();

    public static bool TryParse(string? value, out long revision)
    {
        revision = 0;

        return value is not null &&
               RevisionPattern().IsMatch(value) &&
               long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
    }
}

public static class GoalDates
{
    public const string Format = "yyyy-MM-dd";

    public static bool TryParseOptional(string? value, out DateOnly? date)
    {
        date = null;
        if (value is null)
        {
            return true;
        }

        if (!DateOnly.TryParseExact(value, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
        {
            return false;
        }

        date = parsed;
        return true;
    }
}

public static class GoalName
{
    public static bool TryNormalize(string? input, out string name) =>
        FinanceStore.TryNormalizeName(input, out name, out _, GoalLimits.MaxNameRunes);
}

/// <summary>
/// One immutable ledger row exposed by the API. Reversal relationships are
/// explicit so the timeline can show corrections without editing history.
/// </summary>
public sealed record GoalEntryView(
    Guid Id,
    string Kind,
    string Amount,
    string? Source,
    bool? RefundRetained,
    string OccurredOn,
    string? Note,
    Guid? ReversesEntryId,
    bool Reversed,
    string RecordedAt)
{
    public static GoalEntryView From(SavingsGoalEntry entry, bool reversed = false) => new(
        entry.Id,
        entry.Kind,
        GoalMoney.Format(GoalMoney.ToCents(entry.Amount)),
        entry.Source,
        entry.RefundRetained,
        entry.OccurredOn.ToString(GoalDates.Format, CultureInfo.InvariantCulture),
        entry.Note,
        entry.ReversesEntryId,
        reversed,
        GoalTimestampFormat.Format(entry.RecordedAt));
}

/// <summary>
/// The canonical goal projection. Set-aside, net paid, progress, remaining and
/// reached are derived from the ledger and never stored separately.
/// </summary>
public sealed record GoalView(
    Guid Id,
    string GoalKind,
    string Name,
    string Currency,
    string TargetAmount,
    string? TargetDate,
    string SetAsideAmount,
    string PaidAmount,
    string ProgressAmount,
    string RemainingAmount,
    bool TargetReached,
    string? LastRecordedAt,
    bool IsArchived,
    string? ArchivedAt,
    string Version,
    string CreatedAt,
    string UpdatedAt)
{
    public const string Zar = "ZAR";

    public static GoalView From(SavingsGoal goal, IReadOnlyList<SavingsGoalEntry> entries)
    {
        GoalTotals totals = GoalLedger.Project(goal, entries);
        long target = GoalMoney.ToCents(goal.TargetAmount);
        BigInteger progress = totals.SetAsideCents + totals.PaidCents;
        BigInteger remaining = BigInteger.Max(BigInteger.Zero, target - progress);
        DateTime? lastRecorded = entries.Count == 0 ? null : entries.Max(entry => entry.RecordedAt);

        return new GoalView(
            goal.Id,
            goal.GoalKind,
            goal.Name,
            Zar,
            GoalMoney.Format(target),
            goal.TargetDate?.ToString(GoalDates.Format, CultureInfo.InvariantCulture),
            GoalMoney.Format(totals.SetAsideCents),
            GoalMoney.Format(totals.PaidCents),
            GoalMoney.Format(progress),
            GoalMoney.Format(remaining),
            progress >= target,
            lastRecorded is null ? null : GoalTimestampFormat.Format(lastRecorded.Value),
            goal.IsArchived,
            goal.ArchivedAt is null ? null : GoalTimestampFormat.Format(goal.ArchivedAt.Value),
            goal.Version.ToString(CultureInfo.InvariantCulture),
            GoalTimestampFormat.Format(goal.CreatedAt),
            GoalTimestampFormat.Format(goal.UpdatedAt));
    }

}

internal static class GoalTimestampFormat
{
    public static string Format(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}

public readonly record struct GoalTotals(BigInteger SetAsideCents, BigInteger PaidCents);

/// <summary>
/// Pure ledger projection and effect validation. Reversals negate exactly the
/// original entry's effect; all totals are integer cents.
/// </summary>
public static class GoalLedger
{
    public static bool TryGetEffect(
        SavingsGoal goal,
        SavingsGoalEntry entry,
        SavingsGoalEntry? original,
        out long setAsideDelta,
        out long paidDelta)
    {
        setAsideDelta = 0;
        paidDelta = 0;
        long amount = GoalMoney.ToCents(entry.Amount);
        if (amount <= 0)
        {
            return false;
        }

        switch (entry.Kind)
        {
            case GoalEntryKinds.Contribution:
                setAsideDelta = amount;
                return true;
            case GoalEntryKinds.Withdrawal:
                setAsideDelta = -amount;
                return true;
            case GoalEntryKinds.PaidCost when string.Equals(goal.GoalKind, GoalKinds.PlannedExpense, StringComparison.Ordinal):
                if (string.Equals(entry.Source, GoalEntrySources.Reserve, StringComparison.Ordinal))
                {
                    setAsideDelta = -amount;
                }
                else if (!string.Equals(entry.Source, GoalEntrySources.Outside, StringComparison.Ordinal))
                {
                    return false;
                }
                paidDelta = amount;
                return true;
            case GoalEntryKinds.Refund when string.Equals(goal.GoalKind, GoalKinds.PlannedExpense, StringComparison.Ordinal):
                paidDelta = -amount;
                if (entry.RefundRetained == true)
                {
                    setAsideDelta = amount;
                }
                else if (entry.RefundRetained != false)
                {
                    return false;
                }
                return true;
            case GoalEntryKinds.Reversal when original is not null:
                if (original.Kind == GoalEntryKinds.Reversal ||
                    !TryGetEffect(goal, original, null, out long originalSetAside, out long originalPaid))
                {
                    return false;
                }
                setAsideDelta = -originalSetAside;
                paidDelta = -originalPaid;
                return true;
            default:
                return false;
        }
    }

    public static GoalTotals Project(SavingsGoal goal, IReadOnlyList<SavingsGoalEntry> entries)
    {
        var byId = entries.ToDictionary(entry => entry.Id);
        BigInteger setAside = BigInteger.Zero;
        BigInteger paid = BigInteger.Zero;
        foreach (SavingsGoalEntry entry in entries.Where(item => item.Kind != GoalEntryKinds.Reversal))
        {
            if (TryGetEffect(goal, entry, null, out long setAsideDelta, out long paidDelta))
            {
                setAside += setAsideDelta;
                paid += paidDelta;
            }
        }
        foreach (SavingsGoalEntry reversal in entries.Where(item => item.Kind == GoalEntryKinds.Reversal))
        {
            if (reversal.ReversesEntryId is Guid originalId &&
                byId.TryGetValue(originalId, out SavingsGoalEntry? original) &&
                TryGetEffect(goal, reversal, original, out long setAsideDelta, out long paidDelta))
            {
                setAside += setAsideDelta;
                paid += paidDelta;
            }
        }

        return new GoalTotals(BigInteger.Max(0, setAside), BigInteger.Max(0, paid));
    }

    public static bool TryApply(
        SavingsGoal goal,
        GoalTotals current,
        SavingsGoalEntry entry,
        SavingsGoalEntry? original,
        out GoalTotals next)
    {
        next = current;
        if (!TryGetEffect(goal, entry, original, out long setAsideDelta, out long paidDelta))
        {
            return false;
        }

        BigInteger setAside = current.SetAsideCents + setAsideDelta;
        BigInteger paid = current.PaidCents + paidDelta;
        if (setAside < 0 || paid < 0)
        {
            return false;
        }

        if (string.Equals(goal.GoalKind, GoalKinds.Reserve, StringComparison.Ordinal) && paid != 0)
        {
            return false;
        }

        next = new GoalTotals(setAside, paid);
        return true;
    }
}
