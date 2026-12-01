using argus.Server.Budgets;

namespace argus.Server.Tests;

public sealed class BudgetSuggestionTests
{
    [Fact]
    public void WindowCoversTheThreeCompleteMonthsBeforeTheCurrentMonth()
    {
        (DateOnly start, DateOnly end) = BudgetSuggestions.Window(new DateOnly(2026, 12, 1));

        Assert.Equal(new DateOnly(2026, 9, 1), start);
        Assert.Equal(new DateOnly(2026, 11, 30), end);
    }

    [Fact]
    public void WindowCrossesYearEndsAndIncludesLeapDay()
    {
        (DateOnly start, DateOnly end) = BudgetSuggestions.Window(new DateOnly(2026, 1, 15));
        Assert.Equal(new DateOnly(2025, 10, 1), start);
        Assert.Equal(new DateOnly(2025, 12, 31), end);

        (start, end) = BudgetSuggestions.Window(new DateOnly(2024, 3, 31));
        Assert.Equal(new DateOnly(2023, 12, 1), start);
        Assert.Equal(new DateOnly(2024, 2, 29), end);
    }

    [Fact]
    public void AverageDividesByThreeAndRoundsHalfAwayFromZero()
    {
        Assert.Equal("500.00", BudgetSuggestions.Average(1500.00m, 0m, 3));
        Assert.Equal("266.67", BudgetSuggestions.Average(800.00m, 0m, 2));
        Assert.Equal("0.02", BudgetSuggestions.Average(0.05m, 0m, 1));
        Assert.Equal("100.00", BudgetSuggestions.Average(500.00m, 200.00m, 4));
    }

    [Fact]
    public void AverageRefusesEmptySilentAndRefundOnlyWindows()
    {
        Assert.Null(BudgetSuggestions.Average(0m, 0m, 0));
        Assert.Null(BudgetSuggestions.Average(0m, 300.00m, 1));
        Assert.Null(BudgetSuggestions.Average(300.00m, 300.00m, 1));
        Assert.Null(BudgetSuggestions.Average(0.01m, 0m, 1));
    }
}
