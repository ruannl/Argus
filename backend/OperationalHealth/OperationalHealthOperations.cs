namespace argus.Server.OperationalHealth;

/// <summary>
/// The closed frontend observation vocabulary. Phase 2 supplies the full
/// checked-in operation mapping; this Phase 1 set keeps the private collector
/// from accepting arbitrary free text in the meantime.
/// </summary>
public static class OperationalHealthOperations
{
    public const int WireVersion = 1;

    public static readonly IReadOnlySet<string> Frontend = new HashSet<string>(StringComparer.Ordinal)
    {
        "frontend.operation",
        "frontend.backend_call",
        "frontend.upload",
        "frontend.auth",
        "frontend.render",
    };

    public static readonly IReadOnlySet<string> FailureCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        "transport",
        "runtime",
        "invalid_response",
        "parser_internal",
        "provider_internal",
    };
}
