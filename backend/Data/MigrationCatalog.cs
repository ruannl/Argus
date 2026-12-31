namespace argus.Server.Data;

/// <summary>The supported, ordered EF history for the new database lineage.</summary>
public static class MigrationCatalog
{
    public const string InitialBaselineId = "20261230150000_0001_initial_baseline";

    public static readonly IReadOnlyList<string> EfIds =
        Array.AsReadOnly(new[] { InitialBaselineId });
}
