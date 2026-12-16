namespace argus.Server.OperationalHealth;

/// <summary>
/// Raised when the configured deployment cannot establish the telemetry
/// binding, version, clock or bounded capacity. Callers fail closed without
/// exposing internal state or changing customer behaviour.
/// </summary>
public sealed class OperationalHealthUnavailableException : Exception
{
    public OperationalHealthUnavailableException(string reason)
        : base(reason)
    {
    }
}
