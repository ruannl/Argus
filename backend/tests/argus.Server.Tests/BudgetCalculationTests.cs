using argus.Server.Budgets;

namespace argus.Server.Tests;

public sealed class BudgetCalculationTests
{
    [Fact]
    public void RequirementExamplesUseExactSignedArithmetic()
    {
        BudgetFlowResponse groceries = BudgetMath.Flow(1, 3600.00m, 400.00m);
        Assert.Equal("3600.00", groceries.MoneyOut);
        Assert.Equal("400.00", groceries.MoneyIn);
        Assert.Equal("3200.00", groceries.NetSpending);
        Assert.Equal("1800.00", BudgetMath.Difference(5000.00m, 3200.00m));

        Assert.Equal("-500.00", BudgetMath.Difference(2000.00m, 2500.00m));

        BudgetFlowResponse refund = BudgetMath.Flow(1, 200.00m, 500.00m);
        Assert.Equal("-300.00", refund.NetSpending);
        Assert.Equal("5300.00", BudgetMath.Difference(5000.00m, -300.00m));

        Assert.Equal("0.00", BudgetMath.Difference(5000.00m, 5000.00m));
        Assert.Equal("0.00", BudgetMath.Flow(0, 0m, 0m).NetSpending);
    }

    [Fact]
    public void DerivedTotalsRemainExactBeyondInputBoundaries()
    {
        BudgetFlowResponse total = BudgetMath.Flow(2, 9999999999999999.99m, 0.00m);
        Assert.Equal("9999999999999999.99", total.MoneyOut);
        Assert.Equal("9999999999999999.99", BudgetMath.Difference(9999999999999999.99m, 0.00m));
    }
}
