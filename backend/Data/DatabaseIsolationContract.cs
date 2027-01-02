namespace argus.Server.Data;

/// <summary>
/// One authoritative inventory of the customer-isolation objects, roles and
/// grants. Provisioning, migrations, startup validation and tests read this
/// contract so a changed name or relation cannot silently drift.
/// </summary>
public static class DatabaseIsolationContract
{
    public const string OwnerRole = Brand.ProductSlug + "_owner";
    public const string MigratorRole = Brand.ProductSlug + "_migrator";
    public const string RuntimeRole = Brand.ProductSlug + "_runtime";

    public const string AuthorityFunction = "argus_current_customer_id";
    public const string ImportCleanupFunction = "argus_cleanup_import_reviews";
    public const string TransactionCleanupFunction = "argus_cleanup_transaction_operations";
    public const string MerchantKeyFunction = "argus_merchant_key";

    public const string CustomerSetting = "argus.customer_id";
    public const string SessionHashSetting = "argus.session_hash";
    public const string TransactionSetting = "argus.transaction_id";

    public const string RuntimePolicy = "argus_runtime_customer";
    public const string OwnerPolicy = "argus_owner_maintenance";

    public static readonly IReadOnlyList<string> SalaryCycleTables =
    [
        "salary_cycle_state",
        "salary_cycle_starts",
    ];

    public static readonly IReadOnlyList<string> SavingsGoalTables =
    [
        "savings_goals",
    ];

    public static readonly IReadOnlyList<string> SavingsGoalLedgerTables =
    [
        "savings_goal_entries",
    ];

    public static readonly IReadOnlyList<string> BudgetPlanTables =
    [
        "budget_plan_state",
        "category_budget_plans",
    ];

    public static readonly IReadOnlyList<string> CategoryGroupTables =
    [
        "category_groups",
        "category_group_memberships",
        "category_group_state",
    ];

    internal static IReadOnlyList<string> InitialProtectedTables { get; } =
    [
        "financial_accounts",
        "categories",
        "merchant_tags",
        "merchant_aliases",
        "statement_imports",
        "transactions",
        "transaction_merchant_tags",
        "import_quota_locks",
        "import_reviews",
        "import_review_rows",
        "import_commit_receipts",
        "transaction_operations",
        "transaction_operation_items",
        .. SalaryCycleTables,
        .. SavingsGoalTables,
        .. SavingsGoalLedgerTables,
        .. BudgetPlanTables,
        .. CategoryGroupTables,
    ];

    public static readonly IReadOnlyList<string> ProtectedTables = [.. InitialProtectedTables, "statement_reconciliations"];

    public static readonly IReadOnlyList<string> ControlPlaneTables =
    [
        "customers",
        "sessions",
        "email_verification_tokens",
        "password_reset_tokens",
    ];

    public static readonly IReadOnlyList<string> LedgerTables = ["__EFMigrationsHistory"];

    internal static IEnumerable<(string Table, string? Column, string Privilege)> RuntimeGrants(bool initial = false)
    {
        foreach (string table in ControlPlaneTables.Concat(LedgerTables).Concat(initial ? InitialProtectedTables : ProtectedTables))
        {
            yield return (table, null, "SELECT");
            if (table != "customers" && !LedgerTables.Contains(table, StringComparer.Ordinal))
            {
                yield return (table, null, "INSERT");
            }
            if ((initial ? _initialDeleteTables : RuntimeDeleteTables).Contains(table, StringComparer.Ordinal))
            {
                yield return (table, null, "DELETE");
            }

            if (table == "customers")
            {
                foreach (string column in CustomerInsertColumns)
                {
                    yield return (table, column, "INSERT");
                }
            }

            IEnumerable<string> updates = table switch
            {
                "customers" => CustomerUpdateColumns,
                "sessions" => ["last_seen_at", "revoked_at"],
                "email_verification_tokens" or "password_reset_tokens" => ["consumed_at"],
                _ => (initial ? _initialUpdateColumns : RuntimeUpdateColumns).GetValueOrDefault(table, []),
            };
            foreach (string column in updates)
            {
                yield return (table, column, "UPDATE");
            }
        }
    }

    /// <summary>
    /// Columns runtime may update. customer_id, primary keys, creation
    /// timestamps and financial identity columns are deliberately absent.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> _initialUpdateColumns =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["financial_accounts"] = ["display_name", "institution", "is_archived", "archived_at", "import_version", "updated_at"],
            ["categories"] = ["display_name", "normalized_name", "kind", "is_default", "is_archived", "archived_at", "sort_order", "updated_at"],
            ["merchant_tags"] = ["display_name", "normalized_name", "is_archived", "archived_at", "updated_at"],
            ["merchant_aliases"] = ["display_alias", "normalized_alias", "merchant_tag_id", "category_id", "updated_at"],
            ["statement_imports"] = ["is_hidden", "hidden_at", "version", "updated_at"],
            ["transactions"] =
            [
                "category_id", "category_confirmed", "is_hidden_by_user", "version", "updated_at",
                "description", "normalized_description", "identity_key", "occurrence_index",
                "description_unavailable", "description_provenance",
            ],
            ["import_quota_locks"] = ["locked_at"],
            ["import_reviews"] =
            [
                "parser_config", "start_date", "end_date", "statement_fingerprint", "summary_hash",
                "total_rows", "imported_count", "suppressed_count", "skipped_count",
                "possible_duplicate_count", "exact_override_count", "statement_override",
                "statement_override_count", "payload_bytes", "status", "version",
                "account_import_version", "updated_at",
            ],
            ["import_review_rows"] =
            [
                "raw_values", "transaction_date", "description", "normalized_description", "amount_cents",
                "duplicate_state", "duplicate_reasons", "matching_transaction_ids", "matching_import_ids",
                "near_candidates", "near_candidate_total", "within_file_group", "within_file_state",
                "skip", "override", "replace_transaction_id", "keep_without_description", "suggested_tag_ids", "selected_tag_ids", "suggested_category_id",
                "suggested_tag_evidence", "suggested_category_evidence",
                "selected_category_id", "category_decided", "validation_codes", "warnings", "updated_at",
            ],
            ["import_commit_receipts"] = ["state", "result", "deletion_digest", "deletion_expected_count", "updated_at"],
            ["transaction_operations"] = ["status", "applied_at", "terminal_at", "action", "target_stamps", "updated_at"],
            ["salary_cycle_state"] = ["revision", "updated_at"],
            ["savings_goals"] =
            [
                "name", "target_amount", "target_date", "is_archived", "archived_at", "version", "updated_at",
            ],
            ["budget_plan_state"] = ["revision"],
            ["category_budget_plans"] = ["planned_amount", "changed_revision"],
            ["category_groups"] = ["display_name", "normalized_name", "updated_at"],
            ["category_group_memberships"] = ["group_id", "updated_at"],
            ["category_group_state"] = ["revision", "updated_at"],
        };

    public static readonly IReadOnlyDictionary<string, string[]> RuntimeUpdateColumns =
        new Dictionary<string, string[]>(_initialUpdateColumns, StringComparer.Ordinal)
        {
            ["import_review_rows"] = [.. _initialUpdateColumns["import_review_rows"], "reconciliation_state"],
        };

    /// <summary>
    /// Tables runtime may delete from. Retained receipts and audit ledgers are
    /// intentionally absent.
    /// </summary>
    private static readonly IReadOnlyList<string> _initialDeleteTables =
    [
        "financial_accounts",
        "categories",
        "merchant_tags",
        "merchant_aliases",
        "statement_imports",
        "transactions",
        "transaction_merchant_tags",
        "import_quota_locks",
        "import_reviews",
        "import_review_rows",
        "transaction_operation_items",
        "salary_cycle_starts",
        "category_budget_plans",
        "category_groups",
        "category_group_memberships",
    ];

    public static readonly IReadOnlyList<string> RuntimeDeleteTables = [.. _initialDeleteTables, "statement_reconciliations"];

    public static readonly IReadOnlyList<string> RuntimeInsertTables =
    [
        "statement_reconciliations",
        "financial_accounts",
        "categories",
        "merchant_tags",
        "merchant_aliases",
        "statement_imports",
        "transactions",
        "transaction_merchant_tags",
        "import_quota_locks",
        "import_reviews",
        "import_review_rows",
        "import_commit_receipts",
        "transaction_operations",
        "transaction_operation_items",
        "salary_cycle_state",
        "salary_cycle_starts",
        "savings_goals",
        "savings_goal_entries",
        "budget_plan_state",
        "category_budget_plans",
        "category_groups",
        "category_group_memberships",
        "category_group_state",
    ];

    public static readonly string[] CustomerInsertColumns =
    [
        "id", "canonical_email", "password_hash", "created_at", "updated_at",
    ];

    public static readonly string[] CustomerUpdateColumns =
    [
        "password_hash", "email_verified_at", "subscriber_activated_at", "next_billing_at",
        "failed_login_count", "locked_until", "updated_at", "categories_seeded_at", "suggestion_exclusions",
    ];
}
