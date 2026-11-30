using System.Numerics;
using argus.Server.Data.Entities;
using argus.Server.Goals;

namespace argus.Server.Tests;

public sealed class GoalLedgerDomainTests
{
    private static readonly Guid _customerId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static SavingsGoal Goal(string kind, long targetRands) => new()
    {
        Id = Guid.Parse("11111111-1111-4111-8111-111111111111"),
        CustomerId = _customerId,
        GoalKind = kind,
        Name = "Goal",
        TargetAmount = targetRands,
        TargetDate = new DateOnly(2027, 1, 31),
        Version = 1,
        CreatedAt = new DateTime(2026, 11, 30, 10, 15, 30, DateTimeKind.Utc),
        UpdatedAt = new DateTime(2026, 11, 30, 10, 15, 30, DateTimeKind.Utc),
    };

    private static SavingsGoalEntry Entry(string kind, decimal rands, string? source = null, bool? retained = null, Guid? reverses = null) => new()
    {
        Id = Guid.NewGuid(),
        CustomerId = _customerId,
        GoalId = Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Kind = kind,
        Amount = rands,
        Source = source,
        RefundRetained = retained,
        OccurredOn = new DateOnly(2026, 1, 1),
        ReversesEntryId = reverses,
        RecordedAt = new DateTime(2026, 11, 30, 10, 15, 30, DateTimeKind.Utc),
    };

    [Fact]
    public void ProjectionKeepsAccumulatedTotalsAboveOneMovementMaximumExact()
    {
        SavingsGoal goal = Goal(GoalKinds.Reserve, 10000);
        decimal maxAmount = GoalLimits.MaxAmountCents / 100m;
        SavingsGoalEntry[] entries = Enumerable.Range(0, 10)
            .Select(_ => Entry(GoalEntryKinds.Contribution, maxAmount))
            .ToArray();

        GoalTotals totals = GoalLedger.Project(goal, entries);
        Assert.Equal(new BigInteger(10) * GoalLimits.MaxAmountCents, totals.SetAsideCents);

        GoalView view = GoalView.From(goal, entries);
        Assert.Equal("99999999999999999.90", view.SetAsideAmount);
        Assert.Equal("0.00", view.RemainingAmount);
        Assert.True(view.TargetReached);
    }

    [Fact]
    public void ContributionsAndWithdrawalsDeriveReserveProgress()
    {
        SavingsGoal goal = Goal(GoalKinds.Reserve, 10000);
        SavingsGoalEntry[] entries =
        [
            Entry(GoalEntryKinds.Contribution, 2000),
            Entry(GoalEntryKinds.Contribution, 1000),
            Entry(GoalEntryKinds.Withdrawal, 500),
        ];

        GoalView view = GoalView.From(goal, entries);
        Assert.Equal("2500.00", view.SetAsideAmount);
        Assert.Equal("2500.00", view.ProgressAmount);
        Assert.Equal("7500.00", view.RemainingAmount);
        Assert.False(view.TargetReached);
    }

    [Fact]
    public void PlannedFundingCombinesSetAsideAndNetPaid()
    {
        SavingsGoal goal = Goal(GoalKinds.PlannedExpense, 10000);
        SavingsGoalEntry contribution = Entry(GoalEntryKinds.Contribution, 6000);
        SavingsGoalEntry paid = Entry(GoalEntryKinds.PaidCost, 4000, GoalEntrySources.Outside);

        GoalView view = GoalView.From(goal, [contribution, paid]);
        Assert.Equal("6000.00", view.SetAsideAmount);
        Assert.Equal("4000.00", view.PaidAmount);
        Assert.Equal("10000.00", view.ProgressAmount);
        Assert.Equal("0.00", view.RemainingAmount);
        Assert.True(view.TargetReached);
    }

    [Fact]
    public void ReserveFundedPaymentAndRefundChoicesFollowTheRequirement()
    {
        SavingsGoal goal = Goal(GoalKinds.PlannedExpense, 10000);
        var contribution = Entry(GoalEntryKinds.Contribution, 6000);
        var paid = Entry(GoalEntryKinds.PaidCost, 4000, GoalEntrySources.Outside);
        var reservePayment = Entry(GoalEntryKinds.PaidCost, 1000, GoalEntrySources.Reserve);

        GoalView afterPayment = GoalView.From(goal, [contribution, paid, reservePayment]);
        Assert.Equal("5000.00", afterPayment.SetAsideAmount);
        Assert.Equal("5000.00", afterPayment.PaidAmount);
        Assert.Equal("10000.00", afterPayment.ProgressAmount);

        var retainedRefund = Entry(GoalEntryKinds.Refund, 1000, retained: true);
        GoalView retained = GoalView.From(goal, [contribution, paid, reservePayment, retainedRefund]);
        Assert.Equal("6000.00", retained.SetAsideAmount);
        Assert.Equal("4000.00", retained.PaidAmount);
        Assert.Equal("10000.00", retained.ProgressAmount);

        var unretainedRefund = Entry(GoalEntryKinds.Refund, 1000, retained: false);
        GoalView unretained = GoalView.From(goal, [contribution, paid, reservePayment, unretainedRefund]);
        Assert.Equal("5000.00", unretained.SetAsideAmount);
        Assert.Equal("4000.00", unretained.PaidAmount);
        Assert.Equal("9000.00", unretained.ProgressAmount);
        Assert.Equal("1000.00", unretained.RemainingAmount);
    }

    [Fact]
    public void ReversalNegatesExactlyOneOriginalEntry()
    {
        SavingsGoal goal = Goal(GoalKinds.Reserve, 10000);
        var contribution = Entry(GoalEntryKinds.Contribution, 2000);
        var reversal = Entry(GoalEntryKinds.Reversal, 2000, reverses: contribution.Id);

        GoalView reversed = GoalView.From(goal, [contribution, reversal]);
        Assert.Equal("0.00", reversed.SetAsideAmount);
        Assert.Equal("10000.00", reversed.RemainingAmount);
    }

    [Fact]
    public void OverTargetAndReversibleAttainmentStayTruthful()
    {
        SavingsGoal goal = Goal(GoalKinds.Reserve, 10000);
        GoalView over = GoalView.From(goal, [Entry(GoalEntryKinds.Contribution, 12000)]);
        Assert.Equal("12000.00", over.ProgressAmount);
        Assert.Equal("0.00", over.RemainingAmount);
        Assert.True(over.TargetReached);

        GoalView below = GoalView.From(goal, [Entry(GoalEntryKinds.Contribution, 9000)]);
        Assert.Equal("1000.00", below.RemainingAmount);
        Assert.False(below.TargetReached);
    }

    [Fact]
    public void EffectValidationRejectsNegativeTotalsAndReservePaidEntries()
    {
        SavingsGoal goal = Goal(GoalKinds.Reserve, 10000);
        var current = new GoalTotals(1000, 0);
        Assert.False(GoalLedger.TryApply(goal, current, Entry(GoalEntryKinds.Withdrawal, 2000), null, out _));
        Assert.False(GoalLedger.TryApply(goal, current, Entry(GoalEntryKinds.PaidCost, 100, GoalEntrySources.Outside), null, out _));

        SavingsGoal planned = Goal(GoalKinds.PlannedExpense, 10000);
        Assert.False(GoalLedger.TryApply(planned, new GoalTotals(6000, 0), Entry(GoalEntryKinds.Refund, 1000, retained: true), null, out _));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("0.01", 1)]
    [InlineData("10.5", 1050)]
    [InlineData("0001.20", 120)]
    [InlineData("9999999999999999.99", 999999999999999999)]
    public void ValidMoneyStringsRoundTripExactly(string value, long expectedCents)
    {
        Assert.True(GoalMoney.TryParse(value, out long cents));
        Assert.Equal(expectedCents, cents);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1.00 ")]
    [InlineData("1.234")]
    [InlineData("-1.00")]
    [InlineData("1,000.00")]
    [InlineData("1e3")]
    [InlineData("10000000000000000.00")]
    public void InvalidMoneyStringsAreRejectedWithoutRounding(string? value)
    {
        Assert.False(GoalMoney.TryParse(value, out _));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("9223372036854775807", true)]
    [InlineData("0", false)]
    [InlineData("01", false)]
    [InlineData("1.0", false)]
    [InlineData("9223372036854775808", false)]
    public void RevisionsArePositiveDecimalBigintStrings(string? value, bool valid)
    {
        Assert.Equal(valid, GoalRevision.TryParse(value, out _));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2026-11-30", true)]
    [InlineData("0001-02-28", true)]
    [InlineData("2026-2-1", false)]
    [InlineData("2026-02-30", false)]
    public void TargetDatesAreStrictOptionalIsoDates(string? value, bool valid)
    {
        Assert.Equal(valid, GoalDates.TryParseOptional(value, out _));
    }

    [Fact]
    public void GoalNamesUseTheFinanceWhitespaceAndRunePolicy()
    {
        Assert.True(GoalName.TryNormalize("  Holiday   deposit  ", out string name));
        Assert.Equal("Holiday deposit", name);
        Assert.False(GoalName.TryNormalize("bad\u0007name", out _));
        Assert.False(GoalName.TryNormalize(new string('a', GoalLimits.MaxNameRunes + 1), out _));
    }

    [Fact]
    public void MaximumFieldsFitAndTheirDerivedSumDoesNotOverflow()
    {
        Assert.True(GoalMoney.TryParse("9999999999999999.99", out long maximum));
        long sum = checked(maximum + maximum);
        Assert.Equal(1999999999999999998L, sum);
        Assert.Equal("19999999999999999.98", GoalMoney.Format(sum));
    }
}
