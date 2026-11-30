namespace argus.Server.Goals;

/// <summary>
/// A test-only seam for deterministic pre-commit goal failures. Production
/// uses <see cref="NoopGoalFaultInjector"/>; the seam never persists state and
/// is not reachable from an HTTP client.
/// </summary>
public interface IGoalFaultInjector
{
    void BeforeCommit(string operation, Guid customerId, Guid goalId);
}

public sealed class NoopGoalFaultInjector : IGoalFaultInjector
{
    public static readonly NoopGoalFaultInjector Instance = new();

    private NoopGoalFaultInjector()
    {
    }

    public void BeforeCommit(string operation, Guid customerId, Guid goalId)
    {
    }
}

public sealed class GoalInjectedFaultException(string operation) : Exception($"injected goal fault before commit: {operation}");
