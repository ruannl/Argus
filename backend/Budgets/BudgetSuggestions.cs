namespace argus.Server.Budgets;

/// <summary>
/// The optional plan suggestion: a 12-month average of recorded spending for
/// one category. The window is the twelve complete calendar months before the
/// month of the reporting "today", matching the named months the Overview
/// supports. Only complete months fully covered by the combined non-hidden
/// statement coverage enter the calculation; covered months with no recorded
/// spending count as zero and uncovered months affect neither the numerator
/// nor the divisor. The amount follows the comparison's recorded-spending rule
/// (confirmed rows only, money out minus money in) and is offered only when at
/// least three months are covered and the average is positive.
/// </summary>
public static class BudgetSuggestions
{
    public const int MonthCount = 12;

    public const int MinimumCoveredMonths = 3;

    public static (DateOnly Start, DateOnly End) Window(DateOnly today)
    {
        DateOnly currentMonthStart = new(today.Year, today.Month, 1);
        DateOnly start = currentMonthStart.AddMonths(-MonthCount);
        DateOnly end = currentMonthStart.AddDays(-1);

        return (start, end);
    }

    /// <summary>
    /// Returns the first day of each complete calendar month in the window that
    /// is fully covered by the union of the supplied inclusive statement date
    /// ranges. Ranges may overlap, be adjacent or extend outside the window.
    /// </summary>
    public static IReadOnlyList<DateOnly> CoveredMonths(DateOnly windowStart,
                                                        DateOnly windowEnd,
                                                        IReadOnlyList<(DateOnly Start, DateOnly End)> ranges)
    {
        List<(DateOnly Start, DateOnly End)> merged = MergeRanges(ranges, windowStart, windowEnd);
        var covered = new List<DateOnly>(MonthCount);
        for (DateOnly monthStart = new(windowStart.Year, windowStart.Month, 1);
             monthStart <= windowEnd;
             monthStart = monthStart.AddMonths(1))
        {
            DateOnly monthEnd = monthStart.AddMonths(1).AddDays(-1);
            if (monthEnd > windowEnd)
            {
                monthEnd = windowEnd;
            }
            if (Covers(merged, monthStart, monthEnd))
            {
                covered.Add(monthStart);
            }
        }

        return covered;
    }

    public static string? Average(decimal moneyOut, decimal moneyIn, int coveredMonths)
    {
        if (coveredMonths < MinimumCoveredMonths)
        {
            return null;
        }

        decimal net = moneyOut - moneyIn;
        if (net <= 0m)
        {
            return null;
        }

        decimal average = Math.Round(net / coveredMonths, 2, MidpointRounding.AwayFromZero);

        return average <= 0m ? null : BudgetMoney.Format(average);
    }

    private static List<(DateOnly Start, DateOnly End)> MergeRanges(IReadOnlyList<(DateOnly Start, DateOnly End)> ranges,
                                                                    DateOnly windowStart,
                                                                    DateOnly windowEnd)
    {
        var merged = new List<(DateOnly Start, DateOnly End)>();
        var clipped = ranges
            .Select(range => (Start: range.Start < windowStart ? windowStart : range.Start,
                              End: range.End > windowEnd ? windowEnd : range.End))
            .Where(range => range.Start <= range.End)
            .OrderBy(range => range.Start)
            .ThenBy(range => range.End);
        foreach ((DateOnly start, DateOnly end) in clipped)
        {
            if (merged.Count == 0)
            {
                merged.Add((start, end));
                continue;
            }

            (DateOnly lastStart, DateOnly lastEnd) = merged[^1];
            if (start <= lastEnd.AddDays(1))
            {
                if (end > lastEnd)
                {
                    merged[^1] = (lastStart, end);
                }

                continue;
            }

            merged.Add((start, end));
        }

        return merged;
    }

    private static bool Covers(IReadOnlyList<(DateOnly Start, DateOnly End)> merged, DateOnly monthStart, DateOnly monthEnd)
    {
        foreach ((DateOnly start, DateOnly end) in merged)
        {
            if (start > monthStart)
            {
                return false;
            }
            if (start <= monthStart && end >= monthEnd)
            {
                return true;
            }
        }

        return false;
    }
}
