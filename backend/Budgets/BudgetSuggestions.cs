namespace argus.Server.Budgets;

/// <summary>
/// The optional plan suggestion: the average recorded spending of one category
/// over the three complete calendar months before the month of the reporting
/// "today". The window is fixed to whole months so it matches the named months
/// the Overview already supports, and it is always divided by three, so a month
/// that recorded nothing pulls the suggestion down. The amount follows the
/// comparison's recorded-spending rule (money out minus money in) and is offered
/// only when the average is positive; a refund-only or silent category gets no
/// suggestion rather than zero.
/// </summary>
public static class BudgetSuggestions
{
    public const int MonthCount = 3;

    public static (DateOnly Start, DateOnly End) Window(DateOnly today)
    {
        DateOnly currentMonthStart = new(today.Year, today.Month, 1);
        DateOnly start = currentMonthStart.AddMonths(-MonthCount);
        DateOnly end = currentMonthStart.AddDays(-1);

        return (start, end);
    }

    public static string? Average(decimal moneyOut, decimal moneyIn, long count)
    {
        if (count <= 0)
        {
            return null;
        }

        decimal net = moneyOut - moneyIn;
        if (net <= 0m)
        {
            return null;
        }

        decimal average = Math.Round(net / MonthCount, 2, MidpointRounding.AwayFromZero);

        return average <= 0m ? null : BudgetMoney.Format(average);
    }
}
