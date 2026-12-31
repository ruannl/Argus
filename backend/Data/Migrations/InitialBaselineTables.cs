namespace argus.Server.Data.Migrations;

// Frozen DDL for the application relations and constraints. The baseline
// adds the merchant function first and the isolation contract last. EF owns
// its history table; none of the old history or upgrade code is required.
internal static class InitialBaselineTables
{
    internal const string CreateSql = """
        CREATE TABLE "budget_plan_state" (
            "customer_id" "uuid" NOT NULL,
            "revision" bigint NOT NULL,
            CONSTRAINT "budget_plan_state_revision_check" CHECK (("revision" > 0))
        );

        CREATE TABLE "categories" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "display_name" "text" NOT NULL,
            "normalized_name" "text" NOT NULL,
            "kind" "text" NOT NULL,
            "is_system" boolean DEFAULT false NOT NULL,
            "is_default" boolean DEFAULT false NOT NULL,
            "is_archived" boolean DEFAULT false NOT NULL,
            "archived_at" timestamp with time zone,
            "sort_order" integer DEFAULT 100 NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "categories_kind_check" CHECK (((("is_system" = true) AND ("kind" = 'Uncategorised'::"text") AND ("is_archived" = false)) OR (("is_system" = false) AND ("kind" = ANY (ARRAY['Income'::"text", 'Expense'::"text", 'Transfer'::"text", 'Excluded'::"text"])))))
        );

        CREATE TABLE "category_budget_plans" (
            "customer_id" "uuid" NOT NULL,
            "category_id" "uuid" NOT NULL,
            "category_kind" "text" NOT NULL,
            "planned_amount" numeric(18,2) NOT NULL,
            "changed_revision" bigint NOT NULL,
            CONSTRAINT "category_budget_plans_category_kind_check" CHECK (("category_kind" = 'Expense'::"text")),
            CONSTRAINT "category_budget_plans_changed_revision_check" CHECK (("changed_revision" > 0)),
            CONSTRAINT "category_budget_plans_planned_amount_check" CHECK ((("planned_amount" > (0)::numeric) AND ("planned_amount" <= 9999999999999999.99)))
        );

        CREATE TABLE "category_group_memberships" (
            "customer_id" "uuid" NOT NULL,
            "category_id" "uuid" NOT NULL,
            "category_kind" "text" NOT NULL,
            "group_id" "uuid" NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "category_group_memberships_category_kind_check" CHECK (("category_kind" = 'Expense'::"text"))
        );

        CREATE TABLE "category_group_state" (
            "customer_id" "uuid" NOT NULL,
            "revision" bigint NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "category_group_state_revision_check" CHECK (("revision" > 0))
        );

        CREATE TABLE "category_groups" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "display_name" "text" NOT NULL,
            "normalized_name" "text" NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "customers" (
            "id" "uuid" NOT NULL,
            "canonical_email" "text" NOT NULL,
            "password_hash" "text" NOT NULL,
            "email_verified_at" timestamp with time zone,
            "subscriber_activated_at" timestamp with time zone,
            "next_billing_at" timestamp with time zone,
            "is_lifetime" boolean DEFAULT false NOT NULL,
            "is_admin" boolean DEFAULT false NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "failed_login_count" integer DEFAULT 0 NOT NULL,
            "locked_until" timestamp with time zone,
            "categories_seeded_at" timestamp with time zone,
            "suggestion_exclusions" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL
        );

        CREATE TABLE "email_verification_tokens" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "token_hash" "text" NOT NULL,
            "expires_at" timestamp with time zone NOT NULL,
            "consumed_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "financial_accounts" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "display_name" "text" NOT NULL,
            "institution" "text",
            "currency" "text" DEFAULT 'ZAR'::"text" NOT NULL,
            "is_archived" boolean DEFAULT false NOT NULL,
            "archived_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "import_version" bigint DEFAULT 0 NOT NULL,
            CONSTRAINT "financial_accounts_currency_check" CHECK (("currency" = 'ZAR'::"text"))
        );

        CREATE TABLE "import_commit_receipts" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "operation_id" "uuid" NOT NULL,
            "financial_account_id" "uuid" NOT NULL,
            "request_digest" "text" NOT NULL,
            "state" "text" NOT NULL,
            "statement_import_id" "uuid",
            "result" "jsonb" NOT NULL,
            "deletion_digest" "text",
            "deletion_expected_count" bigint,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "import_commit_receipts_state_check" CHECK (("state" = ANY (ARRAY['Committed'::"text", 'Deleted'::"text"])))
        );

        CREATE TABLE "import_quota_locks" (
            "customer_id" "uuid" NOT NULL,
            "locked_at" timestamp with time zone DEFAULT "now"() NOT NULL
        );

        CREATE TABLE "import_review_rows" (
            "row_id" "uuid" NOT NULL,
            "review_id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "source_line" integer NOT NULL,
            "source_page" integer,
            "source_row_number" integer NOT NULL,
            "raw_values" "jsonb" NOT NULL,
            "transaction_date" "date",
            "description" "text" NOT NULL,
            "normalized_description" "text" NOT NULL,
            "amount_cents" bigint,
            "source_id_namespace" "text",
            "source_id_value" "text",
            "validation_codes" "jsonb" NOT NULL,
            "warnings" "jsonb" NOT NULL,
            "duplicate_state" "text" DEFAULT 'none'::"text" NOT NULL,
            "duplicate_reasons" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "matching_transaction_ids" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "matching_import_ids" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "near_candidates" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "near_candidate_total" integer DEFAULT 0 NOT NULL,
            "within_file_group" "text",
            "within_file_state" "text" DEFAULT 'none'::"text" NOT NULL,
            "skip" boolean DEFAULT false NOT NULL,
            "override" boolean DEFAULT false NOT NULL,
            "suggested_tag_ids" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "selected_tag_ids" "jsonb" DEFAULT '[]'::"jsonb" NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "suggested_category_id" "uuid",
            "selected_category_id" "uuid",
            "category_decided" boolean DEFAULT false NOT NULL,
            "suggested_category_evidence" "jsonb",
            "suggested_tag_evidence" "jsonb" DEFAULT '{}'::"jsonb" NOT NULL,
            "keep_without_description" boolean DEFAULT false NOT NULL,
            "replace_transaction_id" "uuid",
            CONSTRAINT "import_review_rows_duplicate_state_check" CHECK (("duplicate_state" = ANY (ARRAY['none'::"text", 'suppressed'::"text", 'override'::"text", 'within_file'::"text", 'suppressed_within_file'::"text"]))),
            CONSTRAINT "import_review_rows_source_id_pair_check" CHECK ((("source_id_namespace" IS NULL) = ("source_id_value" IS NULL))),
            CONSTRAINT "import_review_rows_within_file_state_check" CHECK (("within_file_state" = ANY (ARRAY['none'::"text", 'pending'::"text", 'keep'::"text", 'skip'::"text"])))
        );

        CREATE TABLE "import_reviews" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "financial_account_id" "uuid" NOT NULL,
            "source_kind" "text" NOT NULL,
            "parser_config" "jsonb" NOT NULL,
            "currency" "text" DEFAULT 'ZAR'::"text" NOT NULL,
            "start_date" "date",
            "end_date" "date",
            "version" integer DEFAULT 1 NOT NULL,
            "status" "text" DEFAULT 'Prepared'::"text" NOT NULL,
            "expires_at" timestamp with time zone NOT NULL,
            "account_import_version" bigint NOT NULL,
            "duplicate_policy_version" integer NOT NULL,
            "statement_fingerprint" "text" NOT NULL,
            "summary_hash" "text" NOT NULL,
            "total_rows" integer NOT NULL,
            "imported_count" integer NOT NULL,
            "suppressed_count" integer NOT NULL,
            "skipped_count" integer NOT NULL,
            "possible_duplicate_count" integer NOT NULL,
            "exact_override_count" integer NOT NULL,
            "statement_override" boolean DEFAULT false NOT NULL,
            "statement_override_count" integer DEFAULT 0 NOT NULL,
            "payload_bytes" bigint NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "source_filename" "text",
            CONSTRAINT "import_reviews_counts_check" CHECK ((("total_rows" >= 0) AND ("imported_count" >= 0) AND ("suppressed_count" >= 0) AND ("skipped_count" >= 0) AND ("possible_duplicate_count" >= 0) AND ("exact_override_count" >= 0) AND ("statement_override_count" >= 0) AND ("total_rows" = (("imported_count" + "suppressed_count") + "skipped_count")))),
            CONSTRAINT "import_reviews_currency_check" CHECK (("currency" = 'ZAR'::"text")),
            CONSTRAINT "import_reviews_dates_check" CHECK (((("start_date" IS NULL) AND ("end_date" IS NULL)) OR ("start_date" <= "end_date"))),
            CONSTRAINT "import_reviews_status_check" CHECK (("status" = ANY (ARRAY['Prepared'::"text", 'Abandoned'::"text", 'Expired'::"text"]))),
            CONSTRAINT "import_reviews_version_check" CHECK (("version" > 0))
        );

        CREATE TABLE "merchant_aliases" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "display_alias" "text" NOT NULL,
            "normalized_alias" "text" NOT NULL,
            "merchant_tag_id" "uuid" NOT NULL,
            "category_id" "uuid",
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "merchant_aliases_alias_check" CHECK (("btrim"("normalized_alias") <> ''::"text"))
        );

        CREATE TABLE "merchant_tags" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "display_name" "text" NOT NULL,
            "normalized_name" "text" NOT NULL,
            "is_archived" boolean DEFAULT false NOT NULL,
            "archived_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "password_reset_tokens" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "token_hash" "text" NOT NULL,
            "expires_at" timestamp with time zone NOT NULL,
            "consumed_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "salary_cycle_starts" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "start_date" "date" NOT NULL,
            "created_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "salary_cycle_state" (
            "customer_id" "uuid" NOT NULL,
            "revision" bigint NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "salary_cycle_state_revision_check" CHECK (("revision" > 0))
        );

        CREATE TABLE "savings_goal_entries" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "goal_id" "uuid" NOT NULL,
            "kind" "text" NOT NULL,
            "amount" numeric(18,2) NOT NULL,
            "source" "text",
            "refund_retained" boolean,
            "occurred_on" "date" NOT NULL,
            "note" "text",
            "reverses_entry_id" "uuid",
            "recorded_at" timestamp with time zone NOT NULL,
            CONSTRAINT "savings_goal_entries_amount_check" CHECK (("amount" > (0)::numeric)),
            CONSTRAINT "savings_goal_entries_kind_check" CHECK (("kind" = ANY (ARRAY['contribution'::"text", 'withdrawal'::"text", 'paid_cost'::"text", 'refund'::"text", 'reversal'::"text"]))),
            CONSTRAINT "savings_goal_entries_refund_check" CHECK (((("kind" = 'refund'::"text") AND ("refund_retained" IS NOT NULL)) OR (("kind" <> 'refund'::"text") AND ("refund_retained" IS NULL)))),
            CONSTRAINT "savings_goal_entries_reversal_check" CHECK ((("kind" = 'reversal'::"text") = ("reverses_entry_id" IS NOT NULL))),
            CONSTRAINT "savings_goal_entries_source_check" CHECK (((("kind" = 'paid_cost'::"text") AND ("source" = ANY (ARRAY['reserve'::"text", 'outside'::"text"]))) OR (("kind" <> 'paid_cost'::"text") AND ("source" IS NULL))))
        );

        CREATE TABLE "savings_goals" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "goal_kind" "text" NOT NULL,
            "name" "text" NOT NULL,
            "target_amount" numeric(18,2) NOT NULL,
            "target_date" "date",
            "is_archived" boolean NOT NULL,
            "archived_at" timestamp with time zone,
            "version" bigint NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "savings_goals_archive_check" CHECK ((("is_archived" AND ("archived_at" IS NOT NULL)) OR ((NOT "is_archived") AND ("archived_at" IS NULL)))),
            CONSTRAINT "savings_goals_goal_kind_check" CHECK (("goal_kind" = ANY (ARRAY['reserve'::"text", 'planned_expense'::"text"]))),
            CONSTRAINT "savings_goals_target_amount_check" CHECK (("target_amount" > (0)::numeric)),
            CONSTRAINT "savings_goals_version_check" CHECK (("version" > 0))
        );

        CREATE TABLE "sessions" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "token_hash" "text" NOT NULL,
            "expires_at" timestamp with time zone NOT NULL,
            "revoked_at" timestamp with time zone,
            "last_seen_at" timestamp with time zone NOT NULL,
            "created_at" timestamp with time zone NOT NULL
        );

        CREATE TABLE "statement_imports" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "financial_account_id" "uuid" NOT NULL,
            "source_type" "text" NOT NULL,
            "statement_label" "text" NOT NULL,
            "statement_fingerprint" "text" NOT NULL,
            "start_date" "date" NOT NULL,
            "end_date" "date" NOT NULL,
            "total_rows" integer DEFAULT 0 NOT NULL,
            "imported_count" integer DEFAULT 0 NOT NULL,
            "suppressed_count" integer DEFAULT 0 NOT NULL,
            "skipped_count" integer DEFAULT 0 NOT NULL,
            "is_hidden" boolean DEFAULT false NOT NULL,
            "hidden_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "version" integer DEFAULT 1 NOT NULL,
            "fingerprint_occurrence" integer DEFAULT 1 NOT NULL,
            "duplicate_policy_version" integer DEFAULT 1 NOT NULL,
            "possible_duplicate_count" integer DEFAULT 0 NOT NULL,
            "exact_override_count" integer DEFAULT 0 NOT NULL,
            "statement_override_count" integer DEFAULT 0 NOT NULL,
            "override_summary" "jsonb" DEFAULT '{}'::"jsonb" NOT NULL,
            "source_filename" "text",
            CONSTRAINT "statement_imports_counts_check" CHECK ((("total_rows" >= 0) AND ("imported_count" >= 0) AND ("suppressed_count" >= 0) AND ("skipped_count" >= 0) AND ("possible_duplicate_count" >= 0) AND ("exact_override_count" >= 0) AND ("statement_override_count" >= 0) AND ("total_rows" = (("imported_count" + "suppressed_count") + "skipped_count")))),
            CONSTRAINT "statement_imports_dates_check" CHECK (("start_date" <= "end_date")),
            CONSTRAINT "statement_imports_fingerprint_occurrence_check" CHECK (("fingerprint_occurrence" > 0)),
            CONSTRAINT "statement_imports_version_check" CHECK (("version" > 0))
        );

        CREATE TABLE "transaction_merchant_tags" (
            "transaction_id" "uuid" NOT NULL,
            "merchant_tag_id" "uuid" NOT NULL,
            "assigned_at" timestamp with time zone DEFAULT "now"() NOT NULL,
            "customer_id" "uuid" NOT NULL
        );

        CREATE TABLE "transaction_operation_items" (
            "customer_id" "uuid" NOT NULL,
            "operation_id" "uuid" NOT NULL,
            "transaction_id" "uuid" NOT NULL,
            "transaction_version" integer NOT NULL,
            "financial_account_id" "uuid" NOT NULL,
            "statement_import_id" "uuid" NOT NULL,
            "ordinal" integer NOT NULL,
            CONSTRAINT "transaction_operation_items_ordinal_check" CHECK (("ordinal" >= 0)),
            CONSTRAINT "transaction_operation_items_transaction_version_check" CHECK (("transaction_version" > 0))
        );

        CREATE TABLE "transaction_operations" (
            "customer_id" "uuid" NOT NULL,
            "operation_id" "uuid" NOT NULL,
            "status" "text" NOT NULL,
            "selection_mode" "text" NOT NULL,
            "request_digest" "text" NOT NULL,
            "filter_digest" "text",
            "confirmation_hash" "text",
            "action" "jsonb" DEFAULT '{}'::"jsonb" NOT NULL,
            "target_stamps" "jsonb" DEFAULT '{}'::"jsonb" NOT NULL,
            "selected_count" integer NOT NULL,
            "changed_count" integer NOT NULL,
            "unchanged_count" integer NOT NULL,
            "captured_at" timestamp with time zone NOT NULL,
            "expires_at" timestamp with time zone NOT NULL,
            "applied_at" timestamp with time zone,
            "terminal_at" timestamp with time zone,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            CONSTRAINT "transaction_operations_applied_check" CHECK ((("status" = 'Applied'::"text") = ("applied_at" IS NOT NULL))),
            CONSTRAINT "transaction_operations_changed_count_check" CHECK (("changed_count" >= 0)),
            CONSTRAINT "transaction_operations_counts_check" CHECK (("selected_count" = ("changed_count" + "unchanged_count"))),
            CONSTRAINT "transaction_operations_expiry_check" CHECK (("expires_at" > "captured_at")),
            CONSTRAINT "transaction_operations_prepared_payload_check" CHECK ((("status" <> 'Prepared'::"text") OR (("confirmation_hash" IS NOT NULL) AND ("action" <> '{}'::"jsonb")))),
            CONSTRAINT "transaction_operations_selected_count_check" CHECK (("selected_count" >= 0)),
            CONSTRAINT "transaction_operations_selection_mode_check" CHECK (("selection_mode" = ANY (ARRAY['explicit'::"text", 'all_matching'::"text"]))),
            CONSTRAINT "transaction_operations_status_check" CHECK (("status" = ANY (ARRAY['Prepared'::"text", 'Applied'::"text", 'Abandoned'::"text", 'Expired'::"text"]))),
            CONSTRAINT "transaction_operations_unchanged_count_check" CHECK (("unchanged_count" >= 0))
        );

        CREATE TABLE "transactions" (
            "id" "uuid" NOT NULL,
            "customer_id" "uuid" NOT NULL,
            "financial_account_id" "uuid" NOT NULL,
            "statement_import_id" "uuid" NOT NULL,
            "transaction_date" "date" NOT NULL,
            "description" "text" NOT NULL,
            "normalized_description" "text" NOT NULL,
            "amount" numeric(18,2) NOT NULL,
            "category_id" "uuid" NOT NULL,
            "source_type" "text" NOT NULL,
            "source_page" integer,
            "source_row_number" integer DEFAULT 1 NOT NULL,
            "identity_key" "text" NOT NULL,
            "occurrence_index" integer DEFAULT 1 NOT NULL,
            "is_hidden_by_user" boolean DEFAULT false NOT NULL,
            "version" integer DEFAULT 1 NOT NULL,
            "created_at" timestamp with time zone NOT NULL,
            "updated_at" timestamp with time zone NOT NULL,
            "identity_version" integer DEFAULT 1 NOT NULL,
            "source_id_namespace" "text",
            "source_id_value" "text",
            "category_confirmed" boolean DEFAULT true NOT NULL,
            "merchant_key" "text" GENERATED ALWAYS AS ("argus_merchant_key"("normalized_description")) STORED,
            "description_unavailable" boolean DEFAULT false NOT NULL,
            "description_provenance" "text" DEFAULT 'unknown'::"text" NOT NULL,
            CONSTRAINT "transactions_identity_version_check" CHECK (("identity_version" > 0)),
            CONSTRAINT "transactions_occurrence_index_check" CHECK (("occurrence_index" > 0)),
            CONSTRAINT "transactions_source_id_pair_check" CHECK ((("source_id_namespace" IS NULL) = ("source_id_value" IS NULL)))
        );

        ALTER TABLE ONLY "budget_plan_state"
            ADD CONSTRAINT "budget_plan_state_pkey" PRIMARY KEY ("customer_id");

        ALTER TABLE ONLY "categories"
            ADD CONSTRAINT "categories_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "categories"
            ADD CONSTRAINT "categories_customer_id_id_kind_key" UNIQUE ("customer_id", "id", "kind");

        ALTER TABLE ONLY "categories"
            ADD CONSTRAINT "categories_customer_id_normalized_name_key" UNIQUE ("customer_id", "normalized_name");

        ALTER TABLE ONLY "categories"
            ADD CONSTRAINT "categories_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "category_budget_plans"
            ADD CONSTRAINT "category_budget_plans_pkey" PRIMARY KEY ("customer_id", "category_id");

        ALTER TABLE ONLY "category_group_memberships"
            ADD CONSTRAINT "category_group_memberships_pkey" PRIMARY KEY ("customer_id", "category_id");

        ALTER TABLE ONLY "category_group_state"
            ADD CONSTRAINT "category_group_state_pkey" PRIMARY KEY ("customer_id");

        ALTER TABLE ONLY "category_groups"
            ADD CONSTRAINT "category_groups_customer_normalized_name_key" UNIQUE ("customer_id", "normalized_name");

        ALTER TABLE ONLY "category_groups"
            ADD CONSTRAINT "category_groups_pkey" PRIMARY KEY ("customer_id", "id");

        ALTER TABLE ONLY "customers"
            ADD CONSTRAINT "customers_canonical_email_key" UNIQUE ("canonical_email");

        ALTER TABLE ONLY "customers"
            ADD CONSTRAINT "customers_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "email_verification_tokens"
            ADD CONSTRAINT "email_verification_tokens_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "email_verification_tokens"
            ADD CONSTRAINT "email_verification_tokens_token_hash_key" UNIQUE ("token_hash");

        ALTER TABLE ONLY "financial_accounts"
            ADD CONSTRAINT "financial_accounts_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "financial_accounts"
            ADD CONSTRAINT "financial_accounts_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "import_commit_receipts"
            ADD CONSTRAINT "import_commit_receipts_customer_id_operation_id_key" UNIQUE ("customer_id", "operation_id");

        ALTER TABLE ONLY "import_commit_receipts"
            ADD CONSTRAINT "import_commit_receipts_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "import_quota_locks"
            ADD CONSTRAINT "import_quota_locks_pkey" PRIMARY KEY ("customer_id");

        ALTER TABLE ONLY "import_review_rows"
            ADD CONSTRAINT "import_review_rows_pkey" PRIMARY KEY ("row_id");

        ALTER TABLE ONLY "import_review_rows"
            ADD CONSTRAINT "import_review_rows_review_id_row_id_key" UNIQUE ("review_id", "row_id");

        ALTER TABLE ONLY "import_reviews"
            ADD CONSTRAINT "import_reviews_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "import_reviews"
            ADD CONSTRAINT "import_reviews_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "merchant_tags"
            ADD CONSTRAINT "merchant_tags_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "merchant_tags"
            ADD CONSTRAINT "merchant_tags_customer_id_normalized_name_key" UNIQUE ("customer_id", "normalized_name");

        ALTER TABLE ONLY "merchant_tags"
            ADD CONSTRAINT "merchant_tags_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "password_reset_tokens"
            ADD CONSTRAINT "password_reset_tokens_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "password_reset_tokens"
            ADD CONSTRAINT "password_reset_tokens_token_hash_key" UNIQUE ("token_hash");

        ALTER TABLE ONLY "salary_cycle_starts"
            ADD CONSTRAINT "salary_cycle_starts_customer_date_key" UNIQUE ("customer_id", "start_date");

        ALTER TABLE ONLY "salary_cycle_starts"
            ADD CONSTRAINT "salary_cycle_starts_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "salary_cycle_starts"
            ADD CONSTRAINT "salary_cycle_starts_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "salary_cycle_state"
            ADD CONSTRAINT "salary_cycle_state_pkey" PRIMARY KEY ("customer_id");

        ALTER TABLE ONLY "savings_goal_entries"
            ADD CONSTRAINT "savings_goal_entries_pkey" PRIMARY KEY ("customer_id", "id");

        ALTER TABLE ONLY "savings_goals"
            ADD CONSTRAINT "savings_goals_pkey" PRIMARY KEY ("customer_id", "id");

        ALTER TABLE ONLY "sessions"
            ADD CONSTRAINT "sessions_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "sessions"
            ADD CONSTRAINT "sessions_token_hash_key" UNIQUE ("token_hash");

        ALTER TABLE ONLY "statement_imports"
            ADD CONSTRAINT "statement_imports_customer_account_id_key" UNIQUE ("customer_id", "financial_account_id", "id");

        ALTER TABLE ONLY "statement_imports"
            ADD CONSTRAINT "statement_imports_customer_id_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "statement_imports"
            ADD CONSTRAINT "statement_imports_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "transaction_merchant_tags"
            ADD CONSTRAINT "transaction_merchant_tags_pkey" PRIMARY KEY ("transaction_id", "merchant_tag_id");

        ALTER TABLE ONLY "transaction_operation_items"
            ADD CONSTRAINT "transaction_operation_items_pkey" PRIMARY KEY ("customer_id", "operation_id", "transaction_id");

        ALTER TABLE ONLY "transaction_operations"
            ADD CONSTRAINT "transaction_operations_pkey" PRIMARY KEY ("customer_id", "operation_id");

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_customer_id_key" UNIQUE ("customer_id", "id");

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_identity_occurrence_key" UNIQUE ("customer_id", "financial_account_id", "identity_key", "occurrence_index");

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_pkey" PRIMARY KEY ("id");

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_statement_row_key" UNIQUE ("customer_id", "statement_import_id", "source_row_number");

        CREATE INDEX "categories_customer_id_idx" ON "categories" USING "btree" ("customer_id");

        CREATE UNIQUE INDEX "categories_customer_system_uidx" ON "categories" USING "btree" ("customer_id") WHERE ("is_system" = true);

        CREATE INDEX "category_group_memberships_group_idx" ON "category_group_memberships" USING "btree" ("customer_id", "group_id");

        CREATE INDEX "email_verification_tokens_customer_id_idx" ON "email_verification_tokens" USING "btree" ("customer_id");

        CREATE INDEX "financial_accounts_customer_id_idx" ON "financial_accounts" USING "btree" ("customer_id");

        CREATE INDEX "import_commit_receipts_customer_idx" ON "import_commit_receipts" USING "btree" ("customer_id", "operation_id");

        CREATE INDEX "import_review_rows_review_idx" ON "import_review_rows" USING "btree" ("review_id", "source_row_number");

        CREATE INDEX "import_reviews_account_idx" ON "import_reviews" USING "btree" ("customer_id", "financial_account_id");

        CREATE INDEX "import_reviews_customer_status_idx" ON "import_reviews" USING "btree" ("customer_id", "status", "expires_at");

        CREATE UNIQUE INDEX "merchant_aliases_customer_alias_key" ON "merchant_aliases" USING "btree" ("customer_id", "normalized_alias");

        CREATE INDEX "merchant_aliases_customer_idx" ON "merchant_aliases" USING "btree" ("customer_id");

        CREATE INDEX "merchant_tags_customer_id_idx" ON "merchant_tags" USING "btree" ("customer_id");

        CREATE INDEX "password_reset_tokens_customer_id_idx" ON "password_reset_tokens" USING "btree" ("customer_id");

        CREATE INDEX "savings_goal_entries_goal_timeline_idx" ON "savings_goal_entries" USING "btree" ("customer_id", "goal_id", "occurred_on", "recorded_at", "id");

        CREATE UNIQUE INDEX "savings_goal_entries_reversal_uidx" ON "savings_goal_entries" USING "btree" ("customer_id", "reverses_entry_id") WHERE ("reverses_entry_id" IS NOT NULL);

        CREATE INDEX "savings_goals_customer_status_created_idx" ON "savings_goals" USING "btree" ("customer_id", "is_archived", "created_at", "id");

        CREATE INDEX "sessions_customer_id_idx" ON "sessions" USING "btree" ("customer_id");

        CREATE UNIQUE INDEX "statement_imports_fingerprint_slot_uidx" ON "statement_imports" USING "btree" ("customer_id", "financial_account_id", "statement_fingerprint", "fingerprint_occurrence");

        CREATE INDEX "statement_imports_history_idx" ON "statement_imports" USING "btree" ("customer_id", "created_at" DESC, "id" DESC);

        CREATE INDEX "transaction_merchant_tags_customer_tag_idx" ON "transaction_merchant_tags" USING "btree" ("customer_id", "merchant_tag_id");

        CREATE INDEX "transaction_merchant_tags_tag_idx" ON "transaction_merchant_tags" USING "btree" ("merchant_tag_id");

        CREATE INDEX "transaction_operation_items_header_idx" ON "transaction_operation_items" USING "btree" ("customer_id", "operation_id", "ordinal");

        CREATE INDEX "transaction_operations_customer_status_idx" ON "transaction_operations" USING "btree" ("customer_id", "status", "expires_at");

        CREATE INDEX "transaction_operations_terminal_idx" ON "transaction_operations" USING "btree" ("customer_id", "terminal_at" DESC) WHERE ("status" <> 'Prepared'::"text");

        CREATE INDEX "transactions_customer_account_idx" ON "transactions" USING "btree" ("customer_id", "financial_account_id");

        CREATE INDEX "transactions_customer_amount_idx" ON "transactions" USING "btree" ("customer_id", "amount", "id");

        CREATE INDEX "transactions_customer_category_idx" ON "transactions" USING "btree" ("customer_id", "category_id");

        CREATE INDEX "transactions_customer_date_idx" ON "transactions" USING "btree" ("customer_id", "transaction_date", "id");

        CREATE INDEX "transactions_customer_merchant_key_idx" ON "transactions" USING "btree" ("customer_id", "merchant_key", "transaction_date");

        CREATE INDEX "transactions_customer_unconfirmed_idx" ON "transactions" USING "btree" ("customer_id") WHERE ("category_confirmed" = false);

        CREATE INDEX "transactions_near_match_idx" ON "transactions" USING "btree" ("customer_id", "financial_account_id", "amount", "transaction_date");

        CREATE INDEX "transactions_statement_children_idx" ON "transactions" USING "btree" ("customer_id", "statement_import_id", "source_row_number");

        ALTER TABLE ONLY "budget_plan_state"
            ADD CONSTRAINT "budget_plan_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "categories"
            ADD CONSTRAINT "categories_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "category_budget_plans"
            ADD CONSTRAINT "category_budget_plans_category_fkey" FOREIGN KEY ("customer_id", "category_id", "category_kind") REFERENCES "categories"("customer_id", "id", "kind");

        ALTER TABLE ONLY "category_budget_plans"
            ADD CONSTRAINT "category_budget_plans_customer_state_fkey" FOREIGN KEY ("customer_id") REFERENCES "budget_plan_state"("customer_id") ON DELETE CASCADE;

        ALTER TABLE ONLY "category_group_memberships"
            ADD CONSTRAINT "category_group_memberships_category_fkey" FOREIGN KEY ("customer_id", "category_id", "category_kind") REFERENCES "categories"("customer_id", "id", "kind");

        ALTER TABLE ONLY "category_group_memberships"
            ADD CONSTRAINT "category_group_memberships_group_fkey" FOREIGN KEY ("customer_id", "group_id") REFERENCES "category_groups"("customer_id", "id");

        ALTER TABLE ONLY "category_group_state"
            ADD CONSTRAINT "category_group_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "category_groups"
            ADD CONSTRAINT "category_groups_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "email_verification_tokens"
            ADD CONSTRAINT "email_verification_tokens_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id");

        ALTER TABLE ONLY "financial_accounts"
            ADD CONSTRAINT "financial_accounts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "import_commit_receipts"
            ADD CONSTRAINT "import_commit_receipts_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "financial_accounts"("customer_id", "id") ON DELETE RESTRICT;

        ALTER TABLE ONLY "import_commit_receipts"
            ADD CONSTRAINT "import_commit_receipts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "import_quota_locks"
            ADD CONSTRAINT "import_quota_locks_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "import_review_rows"
            ADD CONSTRAINT "import_review_rows_customer_id_review_id_fkey" FOREIGN KEY ("customer_id", "review_id") REFERENCES "import_reviews"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "import_reviews"
            ADD CONSTRAINT "import_reviews_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "financial_accounts"("customer_id", "id") ON DELETE RESTRICT;

        ALTER TABLE ONLY "import_reviews"
            ADD CONSTRAINT "import_reviews_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_category_id_fkey" FOREIGN KEY ("category_id") REFERENCES "categories"("id") ON DELETE SET NULL;

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_customer_category_fk" FOREIGN KEY ("customer_id", "category_id") REFERENCES "categories"("customer_id", "id");

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_customer_tag_fk" FOREIGN KEY ("customer_id", "merchant_tag_id") REFERENCES "merchant_tags"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "merchant_aliases"
            ADD CONSTRAINT "merchant_aliases_merchant_tag_id_fkey" FOREIGN KEY ("merchant_tag_id") REFERENCES "merchant_tags"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "merchant_tags"
            ADD CONSTRAINT "merchant_tags_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "password_reset_tokens"
            ADD CONSTRAINT "password_reset_tokens_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id");

        ALTER TABLE ONLY "salary_cycle_starts"
            ADD CONSTRAINT "salary_cycle_starts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "salary_cycle_state"
            ADD CONSTRAINT "salary_cycle_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "savings_goal_entries"
            ADD CONSTRAINT "savings_goal_entries_customer_goal_fkey" FOREIGN KEY ("customer_id", "goal_id") REFERENCES "savings_goals"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "savings_goals"
            ADD CONSTRAINT "savings_goals_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "sessions"
            ADD CONSTRAINT "sessions_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id");

        ALTER TABLE ONLY "statement_imports"
            ADD CONSTRAINT "statement_imports_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "financial_accounts"("customer_id", "id") ON DELETE RESTRICT;

        ALTER TABLE ONLY "statement_imports"
            ADD CONSTRAINT "statement_imports_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_merchant_tags"
            ADD CONSTRAINT "transaction_merchant_tags_merchant_tag_id_fkey" FOREIGN KEY ("merchant_tag_id") REFERENCES "merchant_tags"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_merchant_tags"
            ADD CONSTRAINT "transaction_merchant_tags_tag_fk" FOREIGN KEY ("customer_id", "merchant_tag_id") REFERENCES "merchant_tags"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_merchant_tags"
            ADD CONSTRAINT "transaction_merchant_tags_transaction_fk" FOREIGN KEY ("customer_id", "transaction_id") REFERENCES "transactions"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_merchant_tags"
            ADD CONSTRAINT "transaction_merchant_tags_transaction_id_fkey" FOREIGN KEY ("transaction_id") REFERENCES "transactions"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_operation_items"
            ADD CONSTRAINT "transaction_operation_items_customer_id_operation_id_fkey" FOREIGN KEY ("customer_id", "operation_id") REFERENCES "transaction_operations"("customer_id", "operation_id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transaction_operations"
            ADD CONSTRAINT "transaction_operations_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_customer_id_category_id_fkey" FOREIGN KEY ("customer_id", "category_id") REFERENCES "categories"("customer_id", "id") ON DELETE RESTRICT;

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "financial_accounts"("customer_id", "id") ON DELETE RESTRICT;

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "customers"("id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_customer_id_statement_import_id_fkey" FOREIGN KEY ("customer_id", "statement_import_id") REFERENCES "statement_imports"("customer_id", "id") ON DELETE CASCADE;

        ALTER TABLE ONLY "transactions"
            ADD CONSTRAINT "transactions_statement_account_fk" FOREIGN KEY ("customer_id", "financial_account_id", "statement_import_id") REFERENCES "statement_imports"("customer_id", "financial_account_id", "id") ON DELETE CASCADE;
        """;
}
