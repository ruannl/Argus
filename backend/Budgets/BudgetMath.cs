namespace argus.Server.Budgets;

/// <summary>
/// Exact signed flow and remainder arithmetic for the budget comparison. Money
/// out and money in are non-negative magnitudes; net spending and difference are
/// signed. No value passes through floating point.
/// </summary>
public static class BudgetMath
{
    public static BudgetFlowResponse Flow(long count, decimal moneyOut, decimal moneyIn) =>
        new(
            BudgetCounts.Format(count),
            BudgetMoney.Format(moneyOut),
            BudgetMoney.Format(moneyIn),
            BudgetMoney.Format(moneyOut - moneyIn));

    public static string Difference(decimal planned, decimal actualNet) =>
        BudgetMoney.Format(planned - actualNet);
}
