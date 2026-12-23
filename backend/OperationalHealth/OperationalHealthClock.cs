using System.Diagnostics;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Per-process clock guard identity. The database uses the guard id to
/// distinguish a cold restart from a continuing monotonic reference.
/// </summary>
public interface IOperationalHealthClock
{
    string GuardId { get; }
    DateTimeOffset UtcNow { get; }
    long MonotonicMs { get; }
}

public sealed class OperationalHealthProcessClock : IOperationalHealthClock
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    public string GuardId { get; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public long MonotonicMs => _stopwatch.ElapsedMilliseconds;
}
