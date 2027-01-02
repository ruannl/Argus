using argus.Server.Budgets;
using argus.Server.Data.Entities;
using argus.Server.Reporting;
using argus.Server.Transactions;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>
/// The standing Expense-category plan. Reads join the current eligible category
/// roster to the saved amounts and, when available, a three-month recorded
/// spending average; saves lock the submitted owned categories, compare the
/// workspace revision and then apply every change or none.
/// </summary>
public sealed class BudgetStore(IDbContextFactory<ArgusDbContext> contextFactory,
                                IBudgetFaultInjector faultInjector,
                                TimeProvider timeProvider)
{
    private readonly IDbContextFactory<ArgusDbContext> _contextFactory = contextFactory;
    private readonly IBudgetFaultInjector _faultInjector = faultInjector;
    private readonly TimeProvider _timeProvider = timeProvider;

    public async Task<BudgetSnapshot> GetSnapshotAsync(FinanceAuthority authority,
                                                       CancellationToken cancellationToken = default)
    {
        DateOnly today = ReportingClock.Today(_timeProvider);
        await using var scope = await CustomerDbScope.OpenSnapshotAsync(_contextFactory, authority, cancellationToken);
        _faultInjector.ScopeOpened("plan_read", scope.Context);
        BudgetSnapshot snapshot = await ReadSnapshotAsync(scope.Context, authority.CustomerId, today, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return snapshot;
    }

    public async Task<BudgetImpactOutcome> GetCategoryImpactAsync(FinanceAuthority authority,
                                                                  Guid categoryId,
                                                                  CancellationToken cancellationToken = default)
    {
        await using var scope = await CustomerDbScope.OpenSnapshotAsync(_contextFactory, authority, cancellationToken);
        _faultInjector.ScopeOpened("impact_read", scope.Context);
        CategoryRecord? category = await FinanceStore.CategoryRecords(scope.Context, authority.CustomerId, categoryId)
            .SingleOrDefaultAsync(cancellationToken);
        if (category is null)
        {
            return new BudgetImpactOutcome.NotFound();
        }
        if (category.IsSystem)
        {
            return new BudgetImpactOutcome.SystemCategoryImmutable();
        }

        var plan = await scope.Context.CategoryBudgetPlans
            .AsNoTracking()
            .Where(item => item.CustomerId == authority.CustomerId && item.CategoryId == categoryId)
            .Select(item => new { item.PlannedAmount, item.ChangedRevision })
            .SingleOrDefaultAsync(cancellationToken);

        string confirmation = BudgetJson.Confirmation(categoryId, plan?.ChangedRevision);
        await scope.CommitAsync(cancellationToken);

        return new BudgetImpactOutcome.Success(category, plan?.PlannedAmount, confirmation);
    }

    public async Task<BudgetPatchResult> SaveAsync(FinanceAuthority authority,
                                                   BudgetPatchRequest request,
                                                   CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        Guid[] categoryIds = request.Changes
            .Select(change => change.CategoryId)
            .OrderBy(id => id)
            .ToArray();

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(_contextFactory, authority, cancellationToken);
        _faultInjector.ScopeOpened("plan_save", scope.Context);
        var context = scope.Context;

        foreach (Guid categoryId in categoryIds)
        {
            _ = await context.Database.SqlQuery<Guid>($"""
                SELECT id FROM categories
                WHERE customer_id = {customerId} AND id = {categoryId}
                FOR UPDATE
                """).ToListAsync(cancellationToken);
        }

        var owned = await context.Categories
            .AsNoTracking()
            .Where(category => category.CustomerId == customerId && categoryIds.Contains(category.Id))
            .Select(category => new { category.Id, category.Kind, category.IsSystem })
            .ToListAsync(cancellationToken);
        if (owned.Count != categoryIds.Length)
        {
            throw new BudgetStoreException(BudgetErrorCodes.NotFound);
        }

        long currentRevision = await context.BudgetPlanStates
            .Where(state => state.CustomerId == customerId)
            .Select(state => (long?)state.Revision)
            .SingleOrDefaultAsync(cancellationToken) ?? 0L;
        if (currentRevision != request.ExpectedRevision)
        {
            throw new BudgetStoreException(BudgetErrorCodes.VersionConflict);
        }

        if (owned.Any(category => category.IsSystem ||
                                  !string.Equals(category.Kind, "Expense", StringComparison.Ordinal)))
        {
            throw new BudgetStoreException(BudgetErrorCodes.CategoryIneligible);
        }

        Dictionary<Guid, CategoryBudgetPlan> currentPlans = await context.CategoryBudgetPlans
            .Where(plan => plan.CustomerId == customerId && categoryIds.Contains(plan.CategoryId))
            .ToDictionaryAsync(plan => plan.CategoryId, cancellationToken);

        var effective = new List<BudgetChange>();
        int changed = 0;
        int cleared = 0;
        foreach (BudgetChange change in request.Changes)
        {
            if (change.PlannedAmount is null)
            {
                if (currentPlans.ContainsKey(change.CategoryId))
                {
                    effective.Add(change);
                    cleared++;
                }
            }
            else if (!currentPlans.TryGetValue(change.CategoryId, out CategoryBudgetPlan? plan) ||
                     plan.PlannedAmount != change.PlannedAmount.Value)
            {
                effective.Add(change);
                changed++;
            }
        }

        if (effective.Count > 0)
        {
            if (currentRevision == long.MaxValue)
            {
                throw new BudgetStoreException(BudgetErrorCodes.VersionConflict);
            }

            long revision = await BudgetPlanRevision.NextAsync(context, customerId, cancellationToken);
            foreach (BudgetChange change in effective)
            {
                if (change.PlannedAmount is null)
                {
                    context.CategoryBudgetPlans.Remove(currentPlans[change.CategoryId]);
                }
                else if (currentPlans.TryGetValue(change.CategoryId, out CategoryBudgetPlan? plan))
                {
                    plan.PlannedAmount = change.PlannedAmount.Value;
                    plan.ChangedRevision = revision;
                }
                else
                {
                    context.CategoryBudgetPlans.Add(new CategoryBudgetPlan
                    {
                        CustomerId = customerId,
                        CategoryId = change.CategoryId,
                        CategoryKind = "Expense",
                        PlannedAmount = change.PlannedAmount.Value,
                        ChangedRevision = revision,
                    });
                }
            }

            await context.SaveChangesAsync(cancellationToken);
            _faultInjector.BeforeCommit("save", customerId);
        }

        DateOnly today = ReportingClock.Today(_timeProvider);
        BudgetSnapshot snapshot = await ReadSnapshotAsync(context, customerId, today, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new BudgetPatchResult(snapshot, changed, cleared);
    }

    internal static async Task<BudgetSnapshot> ReadSnapshotAsync(ArgusDbContext context,
                                                                 Guid customerId,
                                                                 DateOnly today,
                                                                 CancellationToken cancellationToken)
    {
        long revision = await context.BudgetPlanStates
            .AsNoTracking()
            .Where(state => state.CustomerId == customerId)
            .Select(state => (long?)state.Revision)
            .SingleOrDefaultAsync(cancellationToken) ?? 0L;

        var categories = await context.Categories
            .AsNoTracking()
            .Where(category => category.CustomerId == customerId &&
                               !category.IsSystem &&
                               category.Kind == "Expense")
            .OrderBy(category => category.IsArchived)
            .ThenBy(category => category.DisplayName)
            .ThenBy(category => category.Id)
            .Select(category => new { category.Id, category.DisplayName, category.IsArchived })
            .ToListAsync(cancellationToken);

        Dictionary<Guid, decimal> plans = await context.CategoryBudgetPlans
            .AsNoTracking()
            .Where(plan => plan.CustomerId == customerId)
            .ToDictionaryAsync(plan => plan.CategoryId, plan => plan.PlannedAmount, cancellationToken);

        (DateOnly suggestionStart, DateOnly suggestionEnd) = BudgetSuggestions.Window(today);
        List<(DateOnly Start, DateOnly End)> coverageRanges = (await context.StatementImports
            .AsNoTracking()
            .Where(statement => statement.CustomerId == customerId &&
                               !statement.IsHidden &&
                               statement.StartDate <= suggestionEnd &&
                               statement.EndDate >= suggestionStart)
            .Select(statement => new { statement.StartDate, statement.EndDate })
            .ToListAsync(cancellationToken))
            .Select(statement => (statement.StartDate, statement.EndDate))
            .ToList();
        IReadOnlyList<DateOnly> coveredMonths = BudgetSuggestions.CoveredMonths(suggestionStart, suggestionEnd, coverageRanges);
        HashSet<(int Year, int Month)> coveredMonthKeys = coveredMonths
            .Select(month => (month.Year, month.Month))
            .ToHashSet();
        Dictionary<Guid, BudgetSuggestionAggregate> suggestions = [];
        if (coveredMonths.Count >= BudgetSuggestions.MinimumCoveredMonths)
        {
            var suggestionFilter = new TransactionFilter(null,
                                                         suggestionStart,
                                                         suggestionEnd,
                                                         null,
                                                         null,
                                                         null,
                                                         null,
                                                         false,
                                                         true,
                                                         null,
                                                         null,
                                                         TransactionVisibility.Visible,
                                                         "included");
            List<BudgetSuggestionMonthAggregate> monthly = await TransactionQuery
                .Apply(context, customerId, suggestionFilter, includeVisibility: true)
                .GroupBy(transaction => new
                {
                    transaction.CategoryId,
                    transaction.TransactionDate.Year,
                    transaction.TransactionDate.Month,
                })
                .Select(grouped => new BudgetSuggestionMonthAggregate(
                    grouped.Key.CategoryId,
                    grouped.Key.Year,
                    grouped.Key.Month,
                    grouped.Sum(item => item.Amount < 0m ? -item.Amount : 0m),
                    grouped.Sum(item => item.Amount > 0m ? item.Amount : 0m)))
                .ToListAsync(cancellationToken);
            suggestions = monthly
                .Where(row => coveredMonthKeys.Contains((row.Year, row.Month)))
                .GroupBy(row => row.CategoryId)
                .ToDictionary(group => group.Key, group => new BudgetSuggestionAggregate(
                    group.Sum(row => row.MoneyOut),
                    group.Sum(row => row.MoneyIn)));
        }

        BudgetCategoryPlan[] rows = categories
            .Select(category =>
            {
                string? suggested = suggestions.TryGetValue(category.Id, out BudgetSuggestionAggregate? aggregate)
                    ? BudgetSuggestions.Average(aggregate.MoneyOut, aggregate.MoneyIn, coveredMonths.Count)
                    : null;

                return new BudgetCategoryPlan(
                    category.Id,
                    category.DisplayName,
                    category.IsArchived,
                    plans.TryGetValue(category.Id, out decimal amount) ? BudgetMoney.Format(amount) : null,
                    suggested);
            })
            .ToArray();

        return new BudgetSnapshot("ZAR",
                                  BudgetRevisions.Format(revision),
                                  BudgetCounts.Format(coveredMonths.Count),
                                  rows);
    }

    private sealed record BudgetSuggestionMonthAggregate(Guid CategoryId,
                                                         int Year,
                                                         int Month,
                                                         decimal MoneyOut,
                                                         decimal MoneyIn);

    private sealed record BudgetSuggestionAggregate(decimal MoneyOut,
                                                    decimal MoneyIn);
}
