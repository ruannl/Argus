using argus.Server.Data;

namespace argus.Server.Budgets;

/// <summary>
/// Test-only seam for deterministic pre-commit plan failures and for observing
/// the customer scope a budget path actually opened. Production uses
/// <see cref="NoopBudgetFaultInjector"/>; the seam is never reachable from an
/// HTTP client and persists nothing.
/// </summary>
public interface IBudgetFaultInjector
{
    void BeforeCommit(string operation, Guid customerId);

    /// <summary>
    /// Called once immediately after a budget path opens its customer scope,
    /// still inside the transaction, so a test can assert the effective
    /// isolation level and workspace timeouts without changing the store.
    /// </summary>
    void ScopeOpened(string operation, ArgusDbContext context);
}

public sealed class NoopBudgetFaultInjector : IBudgetFaultInjector
{
    public static readonly NoopBudgetFaultInjector Instance = new();

    private NoopBudgetFaultInjector()
    {
    }

    public void BeforeCommit(string operation, Guid customerId)
    {
    }

    public void ScopeOpened(string operation, ArgusDbContext context)
    {
    }
}

public sealed class BudgetInjectedFaultException(string operation) : Exception($"injected budget fault before commit: {operation}");
