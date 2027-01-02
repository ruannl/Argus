using argus.Server.Budgets;

namespace argus.Server.Tests;

public sealed class BudgetSuggestionTests
{
    [Fact]
    public void WindowCoversTwelveCompleteMonthsBeforeTheCurrentMonth()
    {
        (DateOnly start, DateOnly end) = BudgetSuggestions.Window(new DateOnly(2026, 12, 1));

        Assert.Equal(new DateOnly(2025, 12, 1), start);
        Assert.Equal(new DateOnly(2026, 11, 30), end);
    }

    [Fact]
    public void WindowCrossesYearEndsAndIncludesLeapDay()
    {
        (DateOnly start, DateOnly end) = BudgetSuggestions.Window(new DateOnly(2026, 1, 15));
        Assert.Equal(new DateOnly(2025, 1, 1), start);
        Assert.Equal(new DateOnly(2025, 12, 31), end);

        (start, end) = BudgetSuggestions.Window(new DateOnly(2024, 3, 31));
        Assert.Equal(new DateOnly(2023, 3, 1), start);
        Assert.Equal(new DateOnly(2024, 2, 29), end);
    }

    [Fact]
    public void AverageUsesTheCoveredMonthCountAndRoundsHalfAwayFromZero()
    {
        Assert.Equal("125.00", BudgetSuggestions.Average(1500.00m, 0m, 12));
        Assert.Equal("500.00", BudgetSuggestions.Average(1500.00m, 0m, 3));
        Assert.Equal("266.67", BudgetSuggestions.Average(800.00m, 0m, 3));
        Assert.Equal("191.67", BudgetSuggestions.Average(2300.00m, 0m, 12));
        Assert.Equal("75.00", BudgetSuggestions.Average(500.00m, 200.00m, 4));
        Assert.Equal("0.02", BudgetSuggestions.Average(0.05m, 0m, 3));
    }

    [Fact]
    public void AverageRefusesTooFewCoveredMonthsSilentAndRefundOnlyWindows()
    {
        Assert.Null(BudgetSuggestions.Average(500.00m, 0m, 2));
        Assert.Null(BudgetSuggestions.Average(500.00m, 0m, 0));
        Assert.Null(BudgetSuggestions.Average(0m, 0m, 12));
        Assert.Null(BudgetSuggestions.Average(0m, 300.00m, 12));
        Assert.Null(BudgetSuggestions.Average(300.00m, 300.00m, 12));
        Assert.Null(BudgetSuggestions.Average(0.01m, 0m, 3));
    }

    [Fact]
    public void CoveredMonthsRequiresEveryDayOfACompleteMonth()
    {
        DateOnly start = new(2026, 1, 1);
        DateOnly end = new(2026, 12, 31);

        IReadOnlyList<DateOnly> full = BudgetSuggestions.CoveredMonths(start, end, [(start, end)]);
        Assert.Equal(12, full.Count);
        Assert.Equal(start, full[0]);
        Assert.Equal(new DateOnly(2026, 12, 1), full[^1]);

        IReadOnlyList<DateOnly> partialJanuary = BudgetSuggestions.CoveredMonths(
            start,
            end,
            [(new DateOnly(2026, 1, 2), end)]);
        Assert.Equal(11, partialJanuary.Count);
        Assert.DoesNotContain(start, partialJanuary);

        IReadOnlyList<DateOnly> adjacent = BudgetSuggestions.CoveredMonths(
            start,
            end,
            [(start, new DateOnly(2026, 1, 15)), (new DateOnly(2026, 1, 16), end)]);
        Assert.Equal(12, adjacent.Count);
    }

    [Fact]
    public void CoveredMonthsIgnoresGapsEmptyRangesAndDatesOutsideTheWindow()
    {
        DateOnly start = new(2026, 1, 1);
        DateOnly end = new(2026, 12, 31);

        Assert.Empty(BudgetSuggestions.CoveredMonths(start, end, []));

        IReadOnlyList<DateOnly> gap = BudgetSuggestions.CoveredMonths(
            start,
            end,
            [
                (new DateOnly(2025, 6, 1), new DateOnly(2026, 6, 30)),
                (new DateOnly(2026, 7, 2), new DateOnly(2027, 6, 30)),
            ]);
        Assert.Equal(11, gap.Count);
        Assert.DoesNotContain(new DateOnly(2026, 7, 1), gap);

        IReadOnlyList<DateOnly> outside = BudgetSuggestions.CoveredMonths(
            new DateOnly(2023, 3, 1),
            new DateOnly(2024, 2, 29),
            [(new DateOnly(2023, 2, 1), new DateOnly(2024, 3, 10))]);
        Assert.Equal(12, outside.Count);
        Assert.Contains(new DateOnly(2024, 2, 1), outside);

        IReadOnlyList<DateOnly> shortLeapMonth = BudgetSuggestions.CoveredMonths(
            new DateOnly(2023, 3, 1),
            new DateOnly(2024, 2, 29),
            [(new DateOnly(2023, 3, 1), new DateOnly(2024, 2, 28))]);
        Assert.Equal(11, shortLeapMonth.Count);
        Assert.DoesNotContain(new DateOnly(2024, 2, 1), shortLeapMonth);
    }
}
