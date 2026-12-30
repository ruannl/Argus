using System.Text;
using argus.Server.Budgets;
using argus.Server.Reporting;

namespace argus.Server.Tests;

public sealed class BudgetPeriodTests
{
    private static readonly DateOnly _today = new(2026, 11, 20);

    private static readonly SalaryCycleStartRef _october = new(Guid.NewGuid(), new DateOnly(2026, 10, 1));

    private static readonly SalaryCycleStartRef _november = new(Guid.NewGuid(), new DateOnly(2026, 11, 1));

    [Fact]
    public void SalaryRequestWithoutBoundariesReportsTheBudgetFallbackPrecondition()
    {
        PeriodResolution resolution = ReportingPeriods.Resolve(null, _today, []);

        Assert.Null(resolution.Period);
        Assert.Equal("no_salary_boundaries", resolution.SetupReason);
        Assert.False(resolution.NotFound);
    }

    [Fact]
    public void LatestConfirmedStartIsOpenAndAnEarlierStartIsClosed()
    {
        PeriodResolution open = ReportingPeriods.Resolve(null, _today, [_october, _november]);
        Assert.NotNull(open.Period);
        Assert.Equal(new DateOnly(2026, 11, 1), open.Period!.Start);
        Assert.Equal(_today, open.Period.End);
        Assert.True(open.Period.IsOpenSalaryCycle);
        Assert.True(open.Period.IsPartial);

        PeriodResolution closed = ReportingPeriods.Resolve(
            new ReportPeriodRequest("salary_cycle", null, null, null, null, _october.Id),
            _today,
            [_october, _november]);
        Assert.NotNull(closed.Period);
        Assert.Equal(new DateOnly(2026, 10, 1), closed.Period!.Start);
        Assert.Equal(new DateOnly(2026, 10, 31), closed.Period.End);
        Assert.False(closed.Period.IsOpenSalaryCycle);
        Assert.False(closed.Period.IsPartial);
    }

    [Fact]
    public void CalendarModesResolveTheExistingWindows()
    {
        PeriodResolution monthToDate = ReportingPeriods.Resolve(
            new ReportPeriodRequest("calendar", "month_to_date", null, null, null, null),
            _today,
            []);
        Assert.Equal(new DateOnly(2026, 11, 1), monthToDate.Period!.Start);
        Assert.Equal(_today, monthToDate.Period.End);
        Assert.True(monthToDate.Period.IsPartial);

        PeriodResolution previous = ReportingPeriods.Resolve(
            new ReportPeriodRequest("calendar", "previous_month", null, null, null, null),
            _today,
            []);
        Assert.Equal(new DateOnly(2026, 10, 1), previous.Period!.Start);
        Assert.Equal(new DateOnly(2026, 10, 31), previous.Period.End);
        Assert.False(previous.Period.IsPartial);

        PeriodResolution named = ReportingPeriods.Resolve(
            new ReportPeriodRequest("calendar", "month", "2026-10", null, null, null),
            _today,
            []);
        Assert.Equal(new DateOnly(2026, 10, 1), named.Period!.Start);
        Assert.Equal(new DateOnly(2026, 10, 31), named.Period.End);

        PeriodResolution multi = ReportingPeriods.Resolve(
            new ReportPeriodRequest("calendar", "last_three_months", null, null, null, null),
            _today,
            []);
        Assert.Equal(new DateOnly(2026, 9, 1), multi.Period!.Start);
        Assert.Equal(_today, multi.Period.End);
        Assert.Equal("last_three_months", multi.Period.Preset);

        PeriodResolution multiTwelve = ReportingPeriods.Resolve(
            new ReportPeriodRequest("calendar", "last_twelve_months", null, null, null, null),
            _today,
            []);
        Assert.Equal(new DateOnly(2025, 12, 1), multiTwelve.Period!.Start);
        Assert.Equal(_today, multiTwelve.Period.End);
        Assert.Equal("last_twelve_months", multiTwelve.Period.Preset);
    }

    [Fact]
    public void CustomDatesResolveExactlyAsSelected()
    {
        PeriodResolution custom = ReportingPeriods.Resolve(
            new ReportPeriodRequest("custom", null, null, "2026-11-01", "2026-11-20", null),
            _today,
            []);

        Assert.NotNull(custom.Period);
        Assert.Equal("custom", custom.Period!.Mode);
        Assert.Equal(new DateOnly(2026, 11, 1), custom.Period.Start);
        Assert.Equal(_today, custom.Period.End);
    }

    [Fact]
    public void QueryParserAcceptsOnlyTheBudgetPeriodAndPageMembers()
    {
        Assert.True(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("{}"), out BudgetQueryRequest? empty, out _));
        Assert.Null(empty!.Period);
        Assert.Equal(1, empty.CoveragePage);

        Assert.True(BudgetJson.TryParseQuery(
            Encoding.UTF8.GetBytes("""{"period":{"mode":"salary_cycle"}}"""),
            out BudgetQueryRequest? salary,
            out _));
        Assert.Equal("salary_cycle", salary!.Period!.Mode);

        Assert.True(BudgetJson.TryParseQuery(
            Encoding.UTF8.GetBytes("""{"period":{"mode":"calendar","preset":"month","month":"2026-10"},"coverage_page":2}"""),
            out BudgetQueryRequest? calendar,
            out _));
        Assert.True(BudgetJson.TryParseQuery(
            Encoding.UTF8.GetBytes("""{"period":{"mode":"calendar","preset":"last_twelve_months"}}"""),
            out BudgetQueryRequest? twelve,
            out _));
        Assert.Equal("last_twelve_months", twelve!.Period!.Preset);
        Assert.Equal("2026-10", calendar!.Period!.Month);
        Assert.Equal(2, calendar.CoveragePage);

        Assert.True(BudgetJson.TryParseQuery(
            Encoding.UTF8.GetBytes("""{"period":{"mode":"custom","start_date":"2026-11-01","end_date":"2026-11-20"}}"""),
            out BudgetQueryRequest? custom,
            out _));
        Assert.Equal("2026-11-01", custom!.Period!.StartDate);
        Assert.Equal("2026-11-20", custom.Period.EndDate);
    }

    [Fact]
    public void QueryParserRejectsUnknownDuplicateAndInvalidMembers()
    {
        Assert.False(BudgetJson.TryParseQuery([], out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"filters":{}}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":null}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":{"mode":"salary_cycle","cycle_start_id":null}}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":null,"period":null}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"coverage_page":0}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"coverage_page":100001}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":{"mode":"custom","start_date":"2026-11-20","end_date":"2026-11-01"}}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":{"mode":"calendar","preset":"month_to_date","month":"2026-10"}}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":{"mode":"calendar","preset":"month"}}"""), out _, out _));
        Assert.False(BudgetJson.TryParseQuery(Encoding.UTF8.GetBytes("""{"period":{"mode":"salary_cycle","cycle_start_id":"not-a-uuid"}}"""), out _, out _));
    }
}
