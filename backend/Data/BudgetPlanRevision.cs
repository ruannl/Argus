using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>
/// Advances the customer's workspace plan revision under the caller's exclusive
/// customer scope. A first effective change creates revision one; a later one
/// increments once for the whole change set.
/// </summary>
public static class BudgetPlanRevision
{
    public static async Task<long> NextAsync(ArgusDbContext context,
                                             Guid customerId,
                                             CancellationToken cancellationToken)
    {
        List<long> revisions = await context.Database.SqlQuery<long>($"""
            INSERT INTO budget_plan_state (customer_id, revision)
            VALUES ({customerId}, 1)
            ON CONFLICT (customer_id) DO UPDATE
                SET revision = budget_plan_state.revision + 1
            RETURNING revision
            """).ToListAsync(cancellationToken);

        return revisions.Single();
    }
}
