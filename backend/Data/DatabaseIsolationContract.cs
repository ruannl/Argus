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

    /// <summary>
    /// The frozen prefix-11 protected inventory. Migration 0011 and prefix-11
    /// validation keep this exact set so a later table cannot make replay of
    /// the historical migration reference a table it did not create.
    /// </summary>
    public static readonly IReadOnlyList<string> ProtectedTablesPrefix11 =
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
    ];

    /// <summary>The prefix-12 inventory: prefix 11 plus salary cycles.</summary>
    public static readonly IReadOnlyList<string> ProtectedTablesPrefix12 =
    [
        .. ProtectedTablesPrefix11,
        .. SalaryCycleTables,
    ];

    /// <summary>The prefix-13 inventory: goals only, before the ledger table.</summary>
    public static readonly IReadOnlyList<string> ProtectedTablesPrefix13 =
    [
        .. ProtectedTablesPrefix12,
        .. SavingsGoalTables,
    ];

    /// <summary>The frozen prefix-14 inventory: prefix 13 plus the goal ledger.</summary>
    public static readonly IReadOnlyList<string> ProtectedTablesPrefix14 =
    [
        .. ProtectedTablesPrefix13,
        .. SavingsGoalLedgerTables,
    ];

    /// <summary>The frozen prefix-15 inventory: prefix 14 plus standing category plans.</summary>
    public static readonly IReadOnlyList<string> ProtectedTablesPrefix15 =
    [
        .. ProtectedTablesPrefix14,
        .. BudgetPlanTables,
    ];

    /// <summary>The latest protected inventory: prefix 15 plus expense category groups.</summary>
    public static readonly IReadOnlyList<string> ProtectedTables =
    [
        .. ProtectedTablesPrefix15,
        .. CategoryGroupTables,
    ];

    public static IReadOnlyList<string> ProtectedTablesFor(int prefix) => prefix switch
    {
        >= 16 => ProtectedTables,
        15 => ProtectedTablesPrefix15,
        14 => ProtectedTablesPrefix14,
        13 => ProtectedTablesPrefix13,
        12 => ProtectedTablesPrefix12,
        _ => ProtectedTablesPrefix11,
    };

    public static readonly IReadOnlyList<string> ControlPlaneTables =
    [
        "customers",
        "sessions",
        "email_verification_tokens",
        "password_reset_tokens",
    ];

    public static readonly IReadOnlyList<string> LedgerTables =
    [
        "schema_migrations",
        "data_migrations",
        "__EFMigrationsHistory",
    ];

    /// <summary>Prefix-13 goal update columns, before the ledger migration.</summary>
    public static readonly string[] SavingsGoalPrefix13UpdateColumns =
    [
        "name", "target_amount", "target_date", "set_aside_amount", "paid_amount",
        "amounts_confirmed_at", "is_archived", "archived_at", "version", "updated_at",
    ];

    /// <summary>
    /// Columns runtime may update. customer_id, primary keys, creation
    /// timestamps and financial identity columns are deliberately absent.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> RuntimeUpdateColumns =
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

    public static string[] RuntimeUpdateColumnsFor(string table, int prefix)
    {
        if (table == "savings_goals" && prefix <= 13)
        {
            return SavingsGoalPrefix13UpdateColumns;
        }
        if (table == "transactions" && prefix <= 23)
        {
            return ["category_id", "category_confirmed", "is_hidden_by_user", "version", "updated_at"];
        }
        if (table == "transactions" && prefix < 26)
        {
            return RuntimeUpdateColumns["transactions"]
                .Where(column => column != "description_provenance")
                .ToArray();
        }
        if (table == "import_review_rows")
        {
            IEnumerable<string> reviewColumns = RuntimeUpdateColumns["import_review_rows"];
            if (prefix <= 18)
            {
                reviewColumns = reviewColumns.Where(column => column is not ("suggested_tag_evidence" or "suggested_category_evidence"));
            }
            if (prefix <= 20)
            {
                reviewColumns = reviewColumns.Where(column => column is not "keep_without_description");
            }
            if (prefix <= 23)
            {
                reviewColumns = reviewColumns.Where(column => column is not "replace_transaction_id");
            }

            return reviewColumns.ToArray();
        }

        return RuntimeUpdateColumns.TryGetValue(table, out string[]? columns) ? columns : [];
    }

    /// <summary>
    /// Tables runtime may delete from. Retained receipts and audit ledgers are
    /// intentionally absent.
    /// </summary>
    public static readonly IReadOnlyList<string> RuntimeDeleteTables =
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

    public static readonly IReadOnlyList<string> RuntimeInsertTables =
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

    public static string[] CustomerUpdateColumnsFor(int prefix) =>
        prefix >= 22
            ? CustomerUpdateColumns
            : CustomerUpdateColumns.Where(column => column != "suggestion_exclusions").ToArray();
}
