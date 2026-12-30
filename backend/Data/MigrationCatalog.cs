namespace argus.Server.Data;

/// <summary>
/// The supported EF migration prefix. The ten legacy wrapper identities stay
/// immutable; every later migration is an EF-only ordered suffix. The legacy
/// schema_migrations ledger continues to represent only the ten historical
/// names.
/// </summary>
public static class MigrationCatalog
{
    public const string CustomerRowSecurityEfId = "20261114000011_0011_customer_row_security";

    public const string SalaryCyclesEfId = "20261114194247_0012_salary_cycles";

    public const string SavingsGoalsEfId = "20261130051158_0013_savings_goals";

    public const string SavingsGoalLedgerEfId = "20261130070738_0014_savings_goal_ledger";

    public const string CategoryBudgetPlansEfId = "20261130133306_0015_category_budget_plans";

    public const string CategoryGroupsEfId = "20261210171154_0016_category_groups";

    public const string DefaultCategoryBackfillEfId = "20261221120000_0017_default_category_backfill";

    public const string DefaultCategoryRevisionEfId = "20261222120000_0018_default_category_revision";

    public const string ReviewSuggestionEvidenceEfId = "20261222130000_0019_review_suggestion_evidence";

    public const string DefaultCategoryAdditionsEfId = "20261222140000_0020_default_category_additions";

    public const string ReviewDescriptionDecisionEfId = "20261229075709_0021_review_description_decision";

    public const string FilteredMerchantKeyEfId = "20261229120000_0022_filtered_merchant_key";

    public const string ImportSourceFilenameEfId = "20261229140000_0023_import_source_filename";

    public const string AmbiguousDescriptionResolutionEfId = "20261230072527_0024_ambiguous_description_resolution";

    public const string ConservativeFnbAmbiguityUpgradeEfId = "20261230074926_0025_conservative_fnb_ambiguity_upgrade";

    public const string DescriptionProvenanceCompatEfId = "20261230080919_0026_description_provenance_compat";

    public static readonly IReadOnlyList<string> EfIds =
        [.. LegacyMigrations.All.Select(migration => migration.EfId), CustomerRowSecurityEfId, SalaryCyclesEfId, SavingsGoalsEfId, SavingsGoalLedgerEfId, CategoryBudgetPlansEfId, CategoryGroupsEfId, DefaultCategoryBackfillEfId, DefaultCategoryRevisionEfId, ReviewSuggestionEvidenceEfId, DefaultCategoryAdditionsEfId, ReviewDescriptionDecisionEfId, FilteredMerchantKeyEfId, ImportSourceFilenameEfId, AmbiguousDescriptionResolutionEfId, ConservativeFnbAmbiguityUpgradeEfId, DescriptionProvenanceCompatEfId];

    public static readonly IReadOnlyList<string> LegacyNames =
        LegacyMigrations.All.Select(migration => migration.LegacyName).ToArray();

    public const int LegacyCount = 10;

    public const int FirstIsolationPrefix = 11;

    public const int LatestPrefix = 26;

    public static bool IsLegacyEfId(string id) =>
        LegacyMigrations.OrderForEfId(id) is not null;

    public static bool IsKnownEfId(string id) =>
        EfIds.Contains(id, StringComparer.Ordinal);

    public static bool IsSupportedEfPrefix(IReadOnlyList<string> ids)
    {
        if (ids.Count > EfIds.Count)
        {
            return false;
        }

        for (int index = 0; index < ids.Count; index++)
        {
            if (!string.Equals(ids[index], EfIds[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSupportedLegacyPrefix(IReadOnlyList<string> names)
    {
        if (names.Count > LegacyNames.Count)
        {
            return false;
        }

        for (int index = 0; index < names.Count; index++)
        {
            if (!string.Equals(names[index], LegacyNames[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
