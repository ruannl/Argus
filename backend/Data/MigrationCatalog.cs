namespace argus.Server.Data;

/// <summary>The supported, ordered EF history for the new database lineage.</summary>
public static class MigrationCatalog
{
    public const string InitialBaselineId = "20261230150000_0001_initial_baseline";
    public const string ReconciliationId = "20270101124150_StatementReconciliationEvidence";

    public static readonly IReadOnlyList<string> EfIds =
        Array.AsReadOnly(new[] { InitialBaselineId, ReconciliationId });
}
