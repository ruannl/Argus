--
-- PostgreSQL database dump
--


-- Dumped from database version 16.15 (Debian 16.15-1.pgdg13+2)
-- Dumped by pg_dump version 16.15 (Debian 16.15-1.pgdg13+2)

SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

--
-- Name: SCHEMA "public"; Type: COMMENT; Schema: -; Owner: pg_database_owner
--

COMMENT ON SCHEMA "public" IS 'standard public schema';


--
-- Name: argus_cleanup_import_reviews(); Type: FUNCTION; Schema: public; Owner: argus_owner
--

CREATE FUNCTION "public"."argus_cleanup_import_reviews"() RETURNS "jsonb"
    LANGUAGE "plpgsql" SECURITY DEFINER
    SET "search_path" TO 'public', 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    expired_ids uuid[];
    expired_count integer := 0;
    pruned_count integer := 0;
BEGIN
    SELECT array_agg(id) INTO expired_ids
    FROM (
        SELECT id
        FROM import_reviews
        WHERE status = 'Prepared' AND expires_at <= clock_timestamp()
        ORDER BY expires_at
        LIMIT 1000
        FOR UPDATE
    ) expired;

    IF expired_ids IS NOT NULL THEN
        DELETE FROM import_review_rows WHERE review_id = ANY(expired_ids);
        UPDATE import_reviews
        SET status = 'Expired',
            parser_config = '{}'::jsonb,
            start_date = NULL,
            end_date = NULL,
            statement_fingerprint = '',
            summary_hash = '',
            total_rows = 0,
            imported_count = 0,
            suppressed_count = 0,
            skipped_count = 0,
            possible_duplicate_count = 0,
            exact_override_count = 0,
            statement_override = FALSE,
            statement_override_count = 0,
            payload_bytes = 0,
            version = version + 1,
            updated_at = clock_timestamp()
        WHERE id = ANY(expired_ids);
        GET DIAGNOSTICS expired_count = ROW_COUNT;
    END IF;

    DELETE FROM import_reviews
    WHERE status IN ('Abandoned', 'Expired')
      AND updated_at < clock_timestamp() - INTERVAL '30 days';
    GET DIAGNOSTICS pruned_count = ROW_COUNT;

    RETURN jsonb_build_object('expired', expired_count, 'pruned', pruned_count);
END
$$;


ALTER FUNCTION "public"."argus_cleanup_import_reviews"() OWNER TO "argus_owner";

--
-- Name: argus_cleanup_transaction_operations(); Type: FUNCTION; Schema: public; Owner: argus_owner
--

CREATE FUNCTION "public"."argus_cleanup_transaction_operations"() RETURNS "jsonb"
    LANGUAGE "plpgsql" SECURITY DEFINER
    SET "search_path" TO 'public', 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    customer_ids uuid[];
    operation_ids uuid[];
    expired_count integer := 0;
BEGIN
    SELECT array_agg(customer_id), array_agg(operation_id)
    INTO customer_ids, operation_ids
    FROM (
        SELECT customer_id, operation_id
        FROM transaction_operations
        WHERE status = 'Prepared' AND expires_at <= clock_timestamp()
        ORDER BY expires_at
        LIMIT 1000
        FOR UPDATE
    ) expired;

    IF customer_ids IS NOT NULL THEN
        DELETE FROM transaction_operation_items i
        USING unnest(customer_ids, operation_ids) AS expired(customer_id, operation_id)
        WHERE i.customer_id = expired.customer_id
          AND i.operation_id = expired.operation_id;

        UPDATE transaction_operations o
        SET status = 'Expired',
            terminal_at = clock_timestamp(),
            action = '{}'::jsonb,
            target_stamps = '{}'::jsonb,
            updated_at = clock_timestamp()
        FROM unnest(customer_ids, operation_ids) AS expired(customer_id, operation_id)
        WHERE o.customer_id = expired.customer_id
          AND o.operation_id = expired.operation_id
          AND o.status = 'Prepared'
          AND o.expires_at <= clock_timestamp();
        GET DIAGNOSTICS expired_count = ROW_COUNT;
    END IF;

    RETURN jsonb_build_object('expired', expired_count);
END
$$;


ALTER FUNCTION "public"."argus_cleanup_transaction_operations"() OWNER TO "argus_owner";

--
-- Name: argus_current_customer_id(); Type: FUNCTION; Schema: public; Owner: argus_owner
--

CREATE FUNCTION "public"."argus_current_customer_id"() RETURNS "uuid"
    LANGUAGE "plpgsql"
    SET "search_path" TO 'public', 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    customer_text text := current_setting('argus.customer_id', true);
    session_text text := current_setting('argus.session_hash', true);
    transaction_text text := current_setting('argus.transaction_id', true);
    result_customer uuid;
BEGIN
    IF customer_text IS NULL OR session_text IS NULL OR transaction_text IS NULL THEN
        RETURN NULL;
    END IF;
    IF customer_text = '' OR session_text = '' OR transaction_text = '' THEN
        RETURN NULL;
    END IF;
    IF customer_text !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' THEN
        RETURN NULL;
    END IF;
    IF customer_text = '00000000-0000-0000-0000-000000000000' THEN
        RETURN NULL;
    END IF;
    IF session_text !~ '^[0-9a-f]{64}$' THEN
        RETURN NULL;
    END IF;
    IF transaction_text !~ '^[0-9]+$' THEN
        RETURN NULL;
    END IF;
    IF transaction_text IS DISTINCT FROM pg_current_xact_id_if_assigned()::text THEN
        RETURN NULL;
    END IF;

    SELECT c.id INTO result_customer
    FROM customers c
    JOIN sessions s ON s.customer_id = c.id
    WHERE c.id = customer_text::uuid
      AND s.token_hash = session_text
      AND s.revoked_at IS NULL
      AND s.expires_at > clock_timestamp()
      AND s.last_seen_at > clock_timestamp() - INTERVAL '30 minutes'
      AND c.email_verified_at IS NOT NULL
      AND c.subscriber_activated_at IS NOT NULL;

    RETURN result_customer;
END
$_$;


ALTER FUNCTION "public"."argus_current_customer_id"() OWNER TO "argus_owner";

--
-- Name: argus_merchant_key("text"); Type: FUNCTION; Schema: public; Owner: argus_owner
--

CREATE FUNCTION "public"."argus_merchant_key"("description" "text") RETURNS "text"
    LANGUAGE "sql" IMMUTABLE PARALLEL SAFE
    AS $_$
    SELECT string_agg(token, ' ' ORDER BY ordinality)
    FROM (
        SELECT token, ordinality
        FROM unnest(regexp_split_to_array(lower(coalesce(description, '')), '[^a-z0-9]+'))
             WITH ORDINALITY AS parts(token, ordinality)
        WHERE token <> ''
          AND token !~ '^[0-9]+$'
          AND token !~ '^(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)$'
          AND token !~ '^(account|adjustment|adjustments|app|atm|balance|bank|card|cash|charge|charges|cheque|cr|credit|credits|debit|debits|deposit|deposits|dr|eft|electronic|fee|fees|fixed|for|from|fuel|immediate|instalment|instalments|instant|int|interest|internal|into|merchant|mobile|monthly|on|online|order|overdraft|payment|payments|pos|purchase|purchases|rebate|ref|reference|retail|reversal|savings|scheduled|service|services|shop|statement|store|the|to|transfer|transfers|unpaid|vat|via|with|withdrawal|withdrawals)$'
          AND length(token) > 1
        ORDER BY ordinality
        LIMIT 2
    ) AS significant
$_$;


ALTER FUNCTION "public"."argus_merchant_key"("description" "text") OWNER TO "argus_owner";

SET default_tablespace = '';

SET default_table_access_method = "heap";

--
-- Name: __EFMigrationsHistory; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL
);


ALTER TABLE "public"."__EFMigrationsHistory" OWNER TO "argus_owner";

--
-- Name: budget_plan_state; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."budget_plan_state" (
    "customer_id" "uuid" NOT NULL,
    "revision" bigint NOT NULL,
    CONSTRAINT "budget_plan_state_revision_check" CHECK (("revision" > 0))
);

ALTER TABLE ONLY "public"."budget_plan_state" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."budget_plan_state" OWNER TO "argus_owner";

--
-- Name: categories; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."categories" (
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

ALTER TABLE ONLY "public"."categories" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."categories" OWNER TO "argus_owner";

--
-- Name: category_budget_plans; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."category_budget_plans" (
    "customer_id" "uuid" NOT NULL,
    "category_id" "uuid" NOT NULL,
    "category_kind" "text" NOT NULL,
    "planned_amount" numeric(18,2) NOT NULL,
    "changed_revision" bigint NOT NULL,
    CONSTRAINT "category_budget_plans_category_kind_check" CHECK (("category_kind" = 'Expense'::"text")),
    CONSTRAINT "category_budget_plans_changed_revision_check" CHECK (("changed_revision" > 0)),
    CONSTRAINT "category_budget_plans_planned_amount_check" CHECK ((("planned_amount" > (0)::numeric) AND ("planned_amount" <= 9999999999999999.99)))
);

ALTER TABLE ONLY "public"."category_budget_plans" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."category_budget_plans" OWNER TO "argus_owner";

--
-- Name: category_group_memberships; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."category_group_memberships" (
    "customer_id" "uuid" NOT NULL,
    "category_id" "uuid" NOT NULL,
    "category_kind" "text" NOT NULL,
    "group_id" "uuid" NOT NULL,
    "updated_at" timestamp with time zone NOT NULL,
    CONSTRAINT "category_group_memberships_category_kind_check" CHECK (("category_kind" = 'Expense'::"text"))
);

ALTER TABLE ONLY "public"."category_group_memberships" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."category_group_memberships" OWNER TO "argus_owner";

--
-- Name: category_group_state; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."category_group_state" (
    "customer_id" "uuid" NOT NULL,
    "revision" bigint NOT NULL,
    "updated_at" timestamp with time zone NOT NULL,
    CONSTRAINT "category_group_state_revision_check" CHECK (("revision" > 0))
);

ALTER TABLE ONLY "public"."category_group_state" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."category_group_state" OWNER TO "argus_owner";

--
-- Name: category_groups; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."category_groups" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "display_name" "text" NOT NULL,
    "normalized_name" "text" NOT NULL,
    "created_at" timestamp with time zone NOT NULL,
    "updated_at" timestamp with time zone NOT NULL
);

ALTER TABLE ONLY "public"."category_groups" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."category_groups" OWNER TO "argus_owner";

--
-- Name: customers; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."customers" (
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


ALTER TABLE "public"."customers" OWNER TO "argus_owner";

--
-- Name: data_migrations; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."data_migrations" (
    "name" "text" NOT NULL,
    "applied_at" timestamp with time zone DEFAULT "now"() NOT NULL
);


ALTER TABLE "public"."data_migrations" OWNER TO "argus_owner";

--
-- Name: email_verification_tokens; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."email_verification_tokens" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "token_hash" "text" NOT NULL,
    "expires_at" timestamp with time zone NOT NULL,
    "consumed_at" timestamp with time zone,
    "created_at" timestamp with time zone NOT NULL
);


ALTER TABLE "public"."email_verification_tokens" OWNER TO "argus_owner";

--
-- Name: financial_accounts; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."financial_accounts" (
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

ALTER TABLE ONLY "public"."financial_accounts" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."financial_accounts" OWNER TO "argus_owner";

--
-- Name: import_commit_receipts; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."import_commit_receipts" (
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

ALTER TABLE ONLY "public"."import_commit_receipts" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."import_commit_receipts" OWNER TO "argus_owner";

--
-- Name: import_quota_locks; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."import_quota_locks" (
    "customer_id" "uuid" NOT NULL,
    "locked_at" timestamp with time zone DEFAULT "now"() NOT NULL
);

ALTER TABLE ONLY "public"."import_quota_locks" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."import_quota_locks" OWNER TO "argus_owner";

--
-- Name: import_review_rows; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."import_review_rows" (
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

ALTER TABLE ONLY "public"."import_review_rows" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."import_review_rows" OWNER TO "argus_owner";

--
-- Name: import_reviews; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."import_reviews" (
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

ALTER TABLE ONLY "public"."import_reviews" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."import_reviews" OWNER TO "argus_owner";

--
-- Name: merchant_aliases; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."merchant_aliases" (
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

ALTER TABLE ONLY "public"."merchant_aliases" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."merchant_aliases" OWNER TO "argus_owner";

--
-- Name: merchant_tags; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."merchant_tags" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "display_name" "text" NOT NULL,
    "normalized_name" "text" NOT NULL,
    "is_archived" boolean DEFAULT false NOT NULL,
    "archived_at" timestamp with time zone,
    "created_at" timestamp with time zone NOT NULL,
    "updated_at" timestamp with time zone NOT NULL
);

ALTER TABLE ONLY "public"."merchant_tags" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."merchant_tags" OWNER TO "argus_owner";

--
-- Name: password_reset_tokens; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."password_reset_tokens" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "token_hash" "text" NOT NULL,
    "expires_at" timestamp with time zone NOT NULL,
    "consumed_at" timestamp with time zone,
    "created_at" timestamp with time zone NOT NULL
);


ALTER TABLE "public"."password_reset_tokens" OWNER TO "argus_owner";

--
-- Name: salary_cycle_starts; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."salary_cycle_starts" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "start_date" "date" NOT NULL,
    "created_at" timestamp with time zone NOT NULL
);

ALTER TABLE ONLY "public"."salary_cycle_starts" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."salary_cycle_starts" OWNER TO "argus_owner";

--
-- Name: salary_cycle_state; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."salary_cycle_state" (
    "customer_id" "uuid" NOT NULL,
    "revision" bigint NOT NULL,
    "updated_at" timestamp with time zone NOT NULL,
    CONSTRAINT "salary_cycle_state_revision_check" CHECK (("revision" > 0))
);

ALTER TABLE ONLY "public"."salary_cycle_state" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."salary_cycle_state" OWNER TO "argus_owner";

--
-- Name: savings_goal_entries; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."savings_goal_entries" (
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

ALTER TABLE ONLY "public"."savings_goal_entries" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."savings_goal_entries" OWNER TO "argus_owner";

--
-- Name: savings_goals; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."savings_goals" (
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

ALTER TABLE ONLY "public"."savings_goals" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."savings_goals" OWNER TO "argus_owner";

--
-- Name: schema_migrations; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."schema_migrations" (
    "name" "text" NOT NULL,
    "applied_at" timestamp with time zone DEFAULT "now"() NOT NULL
);


ALTER TABLE "public"."schema_migrations" OWNER TO "argus_owner";

--
-- Name: sessions; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."sessions" (
    "id" "uuid" NOT NULL,
    "customer_id" "uuid" NOT NULL,
    "token_hash" "text" NOT NULL,
    "expires_at" timestamp with time zone NOT NULL,
    "revoked_at" timestamp with time zone,
    "last_seen_at" timestamp with time zone NOT NULL,
    "created_at" timestamp with time zone NOT NULL
);


ALTER TABLE "public"."sessions" OWNER TO "argus_owner";

--
-- Name: statement_imports; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."statement_imports" (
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

ALTER TABLE ONLY "public"."statement_imports" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."statement_imports" OWNER TO "argus_owner";

--
-- Name: transaction_merchant_tags; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."transaction_merchant_tags" (
    "transaction_id" "uuid" NOT NULL,
    "merchant_tag_id" "uuid" NOT NULL,
    "assigned_at" timestamp with time zone DEFAULT "now"() NOT NULL,
    "customer_id" "uuid" NOT NULL
);

ALTER TABLE ONLY "public"."transaction_merchant_tags" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."transaction_merchant_tags" OWNER TO "argus_owner";

--
-- Name: transaction_operation_items; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."transaction_operation_items" (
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

ALTER TABLE ONLY "public"."transaction_operation_items" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."transaction_operation_items" OWNER TO "argus_owner";

--
-- Name: transaction_operations; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."transaction_operations" (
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

ALTER TABLE ONLY "public"."transaction_operations" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."transaction_operations" OWNER TO "argus_owner";

--
-- Name: transactions; Type: TABLE; Schema: public; Owner: argus_owner
--

CREATE TABLE "public"."transactions" (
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
    "merchant_key" "text" GENERATED ALWAYS AS ("public"."argus_merchant_key"("normalized_description")) STORED,
    "description_unavailable" boolean DEFAULT false NOT NULL,
    "description_provenance" "text" DEFAULT 'unknown'::"text" NOT NULL,
    CONSTRAINT "transactions_identity_version_check" CHECK (("identity_version" > 0)),
    CONSTRAINT "transactions_occurrence_index_check" CHECK (("occurrence_index" > 0)),
    CONSTRAINT "transactions_source_id_pair_check" CHECK ((("source_id_namespace" IS NULL) = ("source_id_value" IS NULL)))
);

ALTER TABLE ONLY "public"."transactions" FORCE ROW LEVEL SECURITY;


ALTER TABLE "public"."transactions" OWNER TO "argus_owner";

--
-- Name: __EFMigrationsHistory PK___EFMigrationsHistory; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."__EFMigrationsHistory"
    ADD CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId");


--
-- Name: budget_plan_state budget_plan_state_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."budget_plan_state"
    ADD CONSTRAINT "budget_plan_state_pkey" PRIMARY KEY ("customer_id");


--
-- Name: categories categories_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."categories"
    ADD CONSTRAINT "categories_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: categories categories_customer_id_id_kind_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."categories"
    ADD CONSTRAINT "categories_customer_id_id_kind_key" UNIQUE ("customer_id", "id", "kind");


--
-- Name: categories categories_customer_id_normalized_name_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."categories"
    ADD CONSTRAINT "categories_customer_id_normalized_name_key" UNIQUE ("customer_id", "normalized_name");


--
-- Name: categories categories_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."categories"
    ADD CONSTRAINT "categories_pkey" PRIMARY KEY ("id");


--
-- Name: category_budget_plans category_budget_plans_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_budget_plans"
    ADD CONSTRAINT "category_budget_plans_pkey" PRIMARY KEY ("customer_id", "category_id");


--
-- Name: category_group_memberships category_group_memberships_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_group_memberships"
    ADD CONSTRAINT "category_group_memberships_pkey" PRIMARY KEY ("customer_id", "category_id");


--
-- Name: category_group_state category_group_state_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_group_state"
    ADD CONSTRAINT "category_group_state_pkey" PRIMARY KEY ("customer_id");


--
-- Name: category_groups category_groups_customer_normalized_name_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_groups"
    ADD CONSTRAINT "category_groups_customer_normalized_name_key" UNIQUE ("customer_id", "normalized_name");


--
-- Name: category_groups category_groups_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_groups"
    ADD CONSTRAINT "category_groups_pkey" PRIMARY KEY ("customer_id", "id");


--
-- Name: customers customers_canonical_email_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."customers"
    ADD CONSTRAINT "customers_canonical_email_key" UNIQUE ("canonical_email");


--
-- Name: customers customers_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."customers"
    ADD CONSTRAINT "customers_pkey" PRIMARY KEY ("id");


--
-- Name: data_migrations data_migrations_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."data_migrations"
    ADD CONSTRAINT "data_migrations_pkey" PRIMARY KEY ("name");


--
-- Name: email_verification_tokens email_verification_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."email_verification_tokens"
    ADD CONSTRAINT "email_verification_tokens_pkey" PRIMARY KEY ("id");


--
-- Name: email_verification_tokens email_verification_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."email_verification_tokens"
    ADD CONSTRAINT "email_verification_tokens_token_hash_key" UNIQUE ("token_hash");


--
-- Name: financial_accounts financial_accounts_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."financial_accounts"
    ADD CONSTRAINT "financial_accounts_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: financial_accounts financial_accounts_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."financial_accounts"
    ADD CONSTRAINT "financial_accounts_pkey" PRIMARY KEY ("id");


--
-- Name: import_commit_receipts import_commit_receipts_customer_id_operation_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_commit_receipts"
    ADD CONSTRAINT "import_commit_receipts_customer_id_operation_id_key" UNIQUE ("customer_id", "operation_id");


--
-- Name: import_commit_receipts import_commit_receipts_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_commit_receipts"
    ADD CONSTRAINT "import_commit_receipts_pkey" PRIMARY KEY ("id");


--
-- Name: import_quota_locks import_quota_locks_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_quota_locks"
    ADD CONSTRAINT "import_quota_locks_pkey" PRIMARY KEY ("customer_id");


--
-- Name: import_review_rows import_review_rows_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_review_rows"
    ADD CONSTRAINT "import_review_rows_pkey" PRIMARY KEY ("row_id");


--
-- Name: import_review_rows import_review_rows_review_id_row_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_review_rows"
    ADD CONSTRAINT "import_review_rows_review_id_row_id_key" UNIQUE ("review_id", "row_id");


--
-- Name: import_reviews import_reviews_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_reviews"
    ADD CONSTRAINT "import_reviews_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: import_reviews import_reviews_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_reviews"
    ADD CONSTRAINT "import_reviews_pkey" PRIMARY KEY ("id");


--
-- Name: merchant_aliases merchant_aliases_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_pkey" PRIMARY KEY ("id");


--
-- Name: merchant_tags merchant_tags_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_tags"
    ADD CONSTRAINT "merchant_tags_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: merchant_tags merchant_tags_customer_id_normalized_name_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_tags"
    ADD CONSTRAINT "merchant_tags_customer_id_normalized_name_key" UNIQUE ("customer_id", "normalized_name");


--
-- Name: merchant_tags merchant_tags_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_tags"
    ADD CONSTRAINT "merchant_tags_pkey" PRIMARY KEY ("id");


--
-- Name: password_reset_tokens password_reset_tokens_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."password_reset_tokens"
    ADD CONSTRAINT "password_reset_tokens_pkey" PRIMARY KEY ("id");


--
-- Name: password_reset_tokens password_reset_tokens_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."password_reset_tokens"
    ADD CONSTRAINT "password_reset_tokens_token_hash_key" UNIQUE ("token_hash");


--
-- Name: salary_cycle_starts salary_cycle_starts_customer_date_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_starts"
    ADD CONSTRAINT "salary_cycle_starts_customer_date_key" UNIQUE ("customer_id", "start_date");


--
-- Name: salary_cycle_starts salary_cycle_starts_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_starts"
    ADD CONSTRAINT "salary_cycle_starts_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: salary_cycle_starts salary_cycle_starts_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_starts"
    ADD CONSTRAINT "salary_cycle_starts_pkey" PRIMARY KEY ("id");


--
-- Name: salary_cycle_state salary_cycle_state_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_state"
    ADD CONSTRAINT "salary_cycle_state_pkey" PRIMARY KEY ("customer_id");


--
-- Name: savings_goal_entries savings_goal_entries_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."savings_goal_entries"
    ADD CONSTRAINT "savings_goal_entries_pkey" PRIMARY KEY ("customer_id", "id");


--
-- Name: savings_goals savings_goals_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."savings_goals"
    ADD CONSTRAINT "savings_goals_pkey" PRIMARY KEY ("customer_id", "id");


--
-- Name: schema_migrations schema_migrations_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."schema_migrations"
    ADD CONSTRAINT "schema_migrations_pkey" PRIMARY KEY ("name");


--
-- Name: sessions sessions_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."sessions"
    ADD CONSTRAINT "sessions_pkey" PRIMARY KEY ("id");


--
-- Name: sessions sessions_token_hash_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."sessions"
    ADD CONSTRAINT "sessions_token_hash_key" UNIQUE ("token_hash");


--
-- Name: statement_imports statement_imports_customer_account_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."statement_imports"
    ADD CONSTRAINT "statement_imports_customer_account_id_key" UNIQUE ("customer_id", "financial_account_id", "id");


--
-- Name: statement_imports statement_imports_customer_id_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."statement_imports"
    ADD CONSTRAINT "statement_imports_customer_id_id_key" UNIQUE ("customer_id", "id");


--
-- Name: statement_imports statement_imports_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."statement_imports"
    ADD CONSTRAINT "statement_imports_pkey" PRIMARY KEY ("id");


--
-- Name: transaction_merchant_tags transaction_merchant_tags_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_merchant_tags"
    ADD CONSTRAINT "transaction_merchant_tags_pkey" PRIMARY KEY ("transaction_id", "merchant_tag_id");


--
-- Name: transaction_operation_items transaction_operation_items_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_operation_items"
    ADD CONSTRAINT "transaction_operation_items_pkey" PRIMARY KEY ("customer_id", "operation_id", "transaction_id");


--
-- Name: transaction_operations transaction_operations_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_operations"
    ADD CONSTRAINT "transaction_operations_pkey" PRIMARY KEY ("customer_id", "operation_id");


--
-- Name: transactions transactions_customer_id_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_customer_id_key" UNIQUE ("customer_id", "id");


--
-- Name: transactions transactions_identity_occurrence_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_identity_occurrence_key" UNIQUE ("customer_id", "financial_account_id", "identity_key", "occurrence_index");


--
-- Name: transactions transactions_pkey; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_pkey" PRIMARY KEY ("id");


--
-- Name: transactions transactions_statement_row_key; Type: CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_statement_row_key" UNIQUE ("customer_id", "statement_import_id", "source_row_number");


--
-- Name: categories_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "categories_customer_id_idx" ON "public"."categories" USING "btree" ("customer_id");


--
-- Name: categories_customer_system_uidx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE UNIQUE INDEX "categories_customer_system_uidx" ON "public"."categories" USING "btree" ("customer_id") WHERE ("is_system" = true);


--
-- Name: category_group_memberships_group_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "category_group_memberships_group_idx" ON "public"."category_group_memberships" USING "btree" ("customer_id", "group_id");


--
-- Name: email_verification_tokens_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "email_verification_tokens_customer_id_idx" ON "public"."email_verification_tokens" USING "btree" ("customer_id");


--
-- Name: financial_accounts_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "financial_accounts_customer_id_idx" ON "public"."financial_accounts" USING "btree" ("customer_id");


--
-- Name: import_commit_receipts_customer_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "import_commit_receipts_customer_idx" ON "public"."import_commit_receipts" USING "btree" ("customer_id", "operation_id");


--
-- Name: import_review_rows_review_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "import_review_rows_review_idx" ON "public"."import_review_rows" USING "btree" ("review_id", "source_row_number");


--
-- Name: import_reviews_account_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "import_reviews_account_idx" ON "public"."import_reviews" USING "btree" ("customer_id", "financial_account_id");


--
-- Name: import_reviews_customer_status_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "import_reviews_customer_status_idx" ON "public"."import_reviews" USING "btree" ("customer_id", "status", "expires_at");


--
-- Name: merchant_aliases_customer_alias_key; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE UNIQUE INDEX "merchant_aliases_customer_alias_key" ON "public"."merchant_aliases" USING "btree" ("customer_id", "normalized_alias");


--
-- Name: merchant_aliases_customer_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "merchant_aliases_customer_idx" ON "public"."merchant_aliases" USING "btree" ("customer_id");


--
-- Name: merchant_tags_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "merchant_tags_customer_id_idx" ON "public"."merchant_tags" USING "btree" ("customer_id");


--
-- Name: password_reset_tokens_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "password_reset_tokens_customer_id_idx" ON "public"."password_reset_tokens" USING "btree" ("customer_id");


--
-- Name: savings_goal_entries_goal_timeline_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "savings_goal_entries_goal_timeline_idx" ON "public"."savings_goal_entries" USING "btree" ("customer_id", "goal_id", "occurred_on", "recorded_at", "id");


--
-- Name: savings_goal_entries_reversal_uidx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE UNIQUE INDEX "savings_goal_entries_reversal_uidx" ON "public"."savings_goal_entries" USING "btree" ("customer_id", "reverses_entry_id") WHERE ("reverses_entry_id" IS NOT NULL);


--
-- Name: savings_goals_customer_status_created_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "savings_goals_customer_status_created_idx" ON "public"."savings_goals" USING "btree" ("customer_id", "is_archived", "created_at", "id");


--
-- Name: sessions_customer_id_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "sessions_customer_id_idx" ON "public"."sessions" USING "btree" ("customer_id");


--
-- Name: statement_imports_fingerprint_slot_uidx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE UNIQUE INDEX "statement_imports_fingerprint_slot_uidx" ON "public"."statement_imports" USING "btree" ("customer_id", "financial_account_id", "statement_fingerprint", "fingerprint_occurrence");


--
-- Name: statement_imports_history_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "statement_imports_history_idx" ON "public"."statement_imports" USING "btree" ("customer_id", "created_at" DESC, "id" DESC);


--
-- Name: transaction_merchant_tags_customer_tag_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transaction_merchant_tags_customer_tag_idx" ON "public"."transaction_merchant_tags" USING "btree" ("customer_id", "merchant_tag_id");


--
-- Name: transaction_merchant_tags_tag_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transaction_merchant_tags_tag_idx" ON "public"."transaction_merchant_tags" USING "btree" ("merchant_tag_id");


--
-- Name: transaction_operation_items_header_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transaction_operation_items_header_idx" ON "public"."transaction_operation_items" USING "btree" ("customer_id", "operation_id", "ordinal");


--
-- Name: transaction_operations_customer_status_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transaction_operations_customer_status_idx" ON "public"."transaction_operations" USING "btree" ("customer_id", "status", "expires_at");


--
-- Name: transaction_operations_terminal_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transaction_operations_terminal_idx" ON "public"."transaction_operations" USING "btree" ("customer_id", "terminal_at" DESC) WHERE ("status" <> 'Prepared'::"text");


--
-- Name: transactions_customer_account_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_account_idx" ON "public"."transactions" USING "btree" ("customer_id", "financial_account_id");


--
-- Name: transactions_customer_amount_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_amount_idx" ON "public"."transactions" USING "btree" ("customer_id", "amount", "id");


--
-- Name: transactions_customer_category_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_category_idx" ON "public"."transactions" USING "btree" ("customer_id", "category_id");


--
-- Name: transactions_customer_date_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_date_idx" ON "public"."transactions" USING "btree" ("customer_id", "transaction_date", "id");


--
-- Name: transactions_customer_merchant_key_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_merchant_key_idx" ON "public"."transactions" USING "btree" ("customer_id", "merchant_key", "transaction_date");


--
-- Name: transactions_customer_unconfirmed_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_customer_unconfirmed_idx" ON "public"."transactions" USING "btree" ("customer_id") WHERE ("category_confirmed" = false);


--
-- Name: transactions_near_match_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_near_match_idx" ON "public"."transactions" USING "btree" ("customer_id", "financial_account_id", "amount", "transaction_date");


--
-- Name: transactions_statement_children_idx; Type: INDEX; Schema: public; Owner: argus_owner
--

CREATE INDEX "transactions_statement_children_idx" ON "public"."transactions" USING "btree" ("customer_id", "statement_import_id", "source_row_number");


--
-- Name: budget_plan_state budget_plan_state_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."budget_plan_state"
    ADD CONSTRAINT "budget_plan_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: categories categories_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."categories"
    ADD CONSTRAINT "categories_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: category_budget_plans category_budget_plans_category_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_budget_plans"
    ADD CONSTRAINT "category_budget_plans_category_fkey" FOREIGN KEY ("customer_id", "category_id", "category_kind") REFERENCES "public"."categories"("customer_id", "id", "kind");


--
-- Name: category_budget_plans category_budget_plans_customer_state_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_budget_plans"
    ADD CONSTRAINT "category_budget_plans_customer_state_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."budget_plan_state"("customer_id") ON DELETE CASCADE;


--
-- Name: category_group_memberships category_group_memberships_category_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_group_memberships"
    ADD CONSTRAINT "category_group_memberships_category_fkey" FOREIGN KEY ("customer_id", "category_id", "category_kind") REFERENCES "public"."categories"("customer_id", "id", "kind");


--
-- Name: category_group_memberships category_group_memberships_group_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_group_memberships"
    ADD CONSTRAINT "category_group_memberships_group_fkey" FOREIGN KEY ("customer_id", "group_id") REFERENCES "public"."category_groups"("customer_id", "id");


--
-- Name: category_group_state category_group_state_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_group_state"
    ADD CONSTRAINT "category_group_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: category_groups category_groups_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."category_groups"
    ADD CONSTRAINT "category_groups_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: email_verification_tokens email_verification_tokens_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."email_verification_tokens"
    ADD CONSTRAINT "email_verification_tokens_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id");


--
-- Name: financial_accounts financial_accounts_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."financial_accounts"
    ADD CONSTRAINT "financial_accounts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: import_commit_receipts import_commit_receipts_customer_id_financial_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_commit_receipts"
    ADD CONSTRAINT "import_commit_receipts_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "public"."financial_accounts"("customer_id", "id") ON DELETE RESTRICT;


--
-- Name: import_commit_receipts import_commit_receipts_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_commit_receipts"
    ADD CONSTRAINT "import_commit_receipts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: import_quota_locks import_quota_locks_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_quota_locks"
    ADD CONSTRAINT "import_quota_locks_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: import_review_rows import_review_rows_customer_id_review_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_review_rows"
    ADD CONSTRAINT "import_review_rows_customer_id_review_id_fkey" FOREIGN KEY ("customer_id", "review_id") REFERENCES "public"."import_reviews"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: import_reviews import_reviews_customer_id_financial_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_reviews"
    ADD CONSTRAINT "import_reviews_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "public"."financial_accounts"("customer_id", "id") ON DELETE RESTRICT;


--
-- Name: import_reviews import_reviews_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."import_reviews"
    ADD CONSTRAINT "import_reviews_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: merchant_aliases merchant_aliases_category_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_category_id_fkey" FOREIGN KEY ("category_id") REFERENCES "public"."categories"("id") ON DELETE SET NULL;


--
-- Name: merchant_aliases merchant_aliases_customer_category_fk; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_customer_category_fk" FOREIGN KEY ("customer_id", "category_id") REFERENCES "public"."categories"("customer_id", "id");


--
-- Name: merchant_aliases merchant_aliases_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: merchant_aliases merchant_aliases_customer_tag_fk; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_customer_tag_fk" FOREIGN KEY ("customer_id", "merchant_tag_id") REFERENCES "public"."merchant_tags"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: merchant_aliases merchant_aliases_merchant_tag_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_aliases"
    ADD CONSTRAINT "merchant_aliases_merchant_tag_id_fkey" FOREIGN KEY ("merchant_tag_id") REFERENCES "public"."merchant_tags"("id") ON DELETE CASCADE;


--
-- Name: merchant_tags merchant_tags_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."merchant_tags"
    ADD CONSTRAINT "merchant_tags_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: password_reset_tokens password_reset_tokens_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."password_reset_tokens"
    ADD CONSTRAINT "password_reset_tokens_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id");


--
-- Name: salary_cycle_starts salary_cycle_starts_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_starts"
    ADD CONSTRAINT "salary_cycle_starts_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: salary_cycle_state salary_cycle_state_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."salary_cycle_state"
    ADD CONSTRAINT "salary_cycle_state_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: savings_goal_entries savings_goal_entries_customer_goal_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."savings_goal_entries"
    ADD CONSTRAINT "savings_goal_entries_customer_goal_fkey" FOREIGN KEY ("customer_id", "goal_id") REFERENCES "public"."savings_goals"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: savings_goals savings_goals_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."savings_goals"
    ADD CONSTRAINT "savings_goals_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: sessions sessions_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."sessions"
    ADD CONSTRAINT "sessions_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id");


--
-- Name: statement_imports statement_imports_customer_id_financial_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."statement_imports"
    ADD CONSTRAINT "statement_imports_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "public"."financial_accounts"("customer_id", "id") ON DELETE RESTRICT;


--
-- Name: statement_imports statement_imports_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."statement_imports"
    ADD CONSTRAINT "statement_imports_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: transaction_merchant_tags transaction_merchant_tags_merchant_tag_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_merchant_tags"
    ADD CONSTRAINT "transaction_merchant_tags_merchant_tag_id_fkey" FOREIGN KEY ("merchant_tag_id") REFERENCES "public"."merchant_tags"("id") ON DELETE CASCADE;


--
-- Name: transaction_merchant_tags transaction_merchant_tags_tag_fk; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_merchant_tags"
    ADD CONSTRAINT "transaction_merchant_tags_tag_fk" FOREIGN KEY ("customer_id", "merchant_tag_id") REFERENCES "public"."merchant_tags"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: transaction_merchant_tags transaction_merchant_tags_transaction_fk; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_merchant_tags"
    ADD CONSTRAINT "transaction_merchant_tags_transaction_fk" FOREIGN KEY ("customer_id", "transaction_id") REFERENCES "public"."transactions"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: transaction_merchant_tags transaction_merchant_tags_transaction_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_merchant_tags"
    ADD CONSTRAINT "transaction_merchant_tags_transaction_id_fkey" FOREIGN KEY ("transaction_id") REFERENCES "public"."transactions"("id") ON DELETE CASCADE;


--
-- Name: transaction_operation_items transaction_operation_items_customer_id_operation_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_operation_items"
    ADD CONSTRAINT "transaction_operation_items_customer_id_operation_id_fkey" FOREIGN KEY ("customer_id", "operation_id") REFERENCES "public"."transaction_operations"("customer_id", "operation_id") ON DELETE CASCADE;


--
-- Name: transaction_operations transaction_operations_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transaction_operations"
    ADD CONSTRAINT "transaction_operations_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: transactions transactions_customer_id_category_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_customer_id_category_id_fkey" FOREIGN KEY ("customer_id", "category_id") REFERENCES "public"."categories"("customer_id", "id") ON DELETE RESTRICT;


--
-- Name: transactions transactions_customer_id_financial_account_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_customer_id_financial_account_id_fkey" FOREIGN KEY ("customer_id", "financial_account_id") REFERENCES "public"."financial_accounts"("customer_id", "id") ON DELETE RESTRICT;


--
-- Name: transactions transactions_customer_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_customer_id_fkey" FOREIGN KEY ("customer_id") REFERENCES "public"."customers"("id") ON DELETE CASCADE;


--
-- Name: transactions transactions_customer_id_statement_import_id_fkey; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_customer_id_statement_import_id_fkey" FOREIGN KEY ("customer_id", "statement_import_id") REFERENCES "public"."statement_imports"("customer_id", "id") ON DELETE CASCADE;


--
-- Name: transactions transactions_statement_account_fk; Type: FK CONSTRAINT; Schema: public; Owner: argus_owner
--

ALTER TABLE ONLY "public"."transactions"
    ADD CONSTRAINT "transactions_statement_account_fk" FOREIGN KEY ("customer_id", "financial_account_id", "statement_import_id") REFERENCES "public"."statement_imports"("customer_id", "financial_account_id", "id") ON DELETE CASCADE;


--
-- Name: budget_plan_state argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."budget_plan_state" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: categories argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."categories" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: category_budget_plans argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."category_budget_plans" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: category_group_memberships argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."category_group_memberships" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: category_group_state argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."category_group_state" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: category_groups argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."category_groups" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: financial_accounts argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."financial_accounts" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: import_commit_receipts argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."import_commit_receipts" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: import_quota_locks argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."import_quota_locks" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: import_review_rows argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."import_review_rows" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: import_reviews argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."import_reviews" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: merchant_aliases argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."merchant_aliases" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: merchant_tags argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."merchant_tags" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: salary_cycle_starts argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."salary_cycle_starts" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: salary_cycle_state argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."salary_cycle_state" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: savings_goal_entries argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."savings_goal_entries" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: savings_goals argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."savings_goals" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: statement_imports argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."statement_imports" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: transaction_merchant_tags argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."transaction_merchant_tags" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: transaction_operation_items argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."transaction_operation_items" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: transaction_operations argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."transaction_operations" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: transactions argus_owner_maintenance; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_owner_maintenance" ON "public"."transactions" TO "argus_owner" USING (true) WITH CHECK (true);


--
-- Name: budget_plan_state argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."budget_plan_state" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: categories argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."categories" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: category_budget_plans argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."category_budget_plans" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: category_group_memberships argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."category_group_memberships" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: category_group_state argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."category_group_state" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: category_groups argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."category_groups" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: financial_accounts argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."financial_accounts" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: import_commit_receipts argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."import_commit_receipts" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: import_quota_locks argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."import_quota_locks" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: import_review_rows argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."import_review_rows" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: import_reviews argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."import_reviews" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: merchant_aliases argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."merchant_aliases" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: merchant_tags argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."merchant_tags" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: salary_cycle_starts argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."salary_cycle_starts" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: salary_cycle_state argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."salary_cycle_state" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: savings_goal_entries argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."savings_goal_entries" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: savings_goals argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."savings_goals" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: statement_imports argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."statement_imports" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: transaction_merchant_tags argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."transaction_merchant_tags" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: transaction_operation_items argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."transaction_operation_items" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: transaction_operations argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."transaction_operations" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: transactions argus_runtime_customer; Type: POLICY; Schema: public; Owner: argus_owner
--

CREATE POLICY "argus_runtime_customer" ON "public"."transactions" TO "argus_runtime" USING (("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id"))) WITH CHECK (COALESCE(("customer_id" = ( SELECT "public"."argus_current_customer_id"() AS "argus_current_customer_id")), false));


--
-- Name: budget_plan_state; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."budget_plan_state" ENABLE ROW LEVEL SECURITY;

--
-- Name: categories; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."categories" ENABLE ROW LEVEL SECURITY;

--
-- Name: category_budget_plans; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."category_budget_plans" ENABLE ROW LEVEL SECURITY;

--
-- Name: category_group_memberships; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."category_group_memberships" ENABLE ROW LEVEL SECURITY;

--
-- Name: category_group_state; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."category_group_state" ENABLE ROW LEVEL SECURITY;

--
-- Name: category_groups; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."category_groups" ENABLE ROW LEVEL SECURITY;

--
-- Name: financial_accounts; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."financial_accounts" ENABLE ROW LEVEL SECURITY;

--
-- Name: import_commit_receipts; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."import_commit_receipts" ENABLE ROW LEVEL SECURITY;

--
-- Name: import_quota_locks; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."import_quota_locks" ENABLE ROW LEVEL SECURITY;

--
-- Name: import_review_rows; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."import_review_rows" ENABLE ROW LEVEL SECURITY;

--
-- Name: import_reviews; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."import_reviews" ENABLE ROW LEVEL SECURITY;

--
-- Name: merchant_aliases; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."merchant_aliases" ENABLE ROW LEVEL SECURITY;

--
-- Name: merchant_tags; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."merchant_tags" ENABLE ROW LEVEL SECURITY;

--
-- Name: salary_cycle_starts; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."salary_cycle_starts" ENABLE ROW LEVEL SECURITY;

--
-- Name: salary_cycle_state; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."salary_cycle_state" ENABLE ROW LEVEL SECURITY;

--
-- Name: savings_goal_entries; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."savings_goal_entries" ENABLE ROW LEVEL SECURITY;

--
-- Name: savings_goals; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."savings_goals" ENABLE ROW LEVEL SECURITY;

--
-- Name: statement_imports; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."statement_imports" ENABLE ROW LEVEL SECURITY;

--
-- Name: transaction_merchant_tags; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."transaction_merchant_tags" ENABLE ROW LEVEL SECURITY;

--
-- Name: transaction_operation_items; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."transaction_operation_items" ENABLE ROW LEVEL SECURITY;

--
-- Name: transaction_operations; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."transaction_operations" ENABLE ROW LEVEL SECURITY;

--
-- Name: transactions; Type: ROW SECURITY; Schema: public; Owner: argus_owner
--

ALTER TABLE "public"."transactions" ENABLE ROW LEVEL SECURITY;

--
-- Name: SCHEMA "public"; Type: ACL; Schema: -; Owner: pg_database_owner
--

GRANT ALL ON SCHEMA "public" TO "argus_owner";
GRANT USAGE ON SCHEMA "public" TO "argus_runtime";


--
-- Name: FUNCTION "argus_cleanup_import_reviews"(); Type: ACL; Schema: public; Owner: argus_owner
--

REVOKE ALL ON FUNCTION "public"."argus_cleanup_import_reviews"() FROM PUBLIC;
GRANT ALL ON FUNCTION "public"."argus_cleanup_import_reviews"() TO "argus_runtime";


--
-- Name: FUNCTION "argus_cleanup_transaction_operations"(); Type: ACL; Schema: public; Owner: argus_owner
--

REVOKE ALL ON FUNCTION "public"."argus_cleanup_transaction_operations"() FROM PUBLIC;
GRANT ALL ON FUNCTION "public"."argus_cleanup_transaction_operations"() TO "argus_runtime";


--
-- Name: FUNCTION "argus_current_customer_id"(); Type: ACL; Schema: public; Owner: argus_owner
--

REVOKE ALL ON FUNCTION "public"."argus_current_customer_id"() FROM PUBLIC;
GRANT ALL ON FUNCTION "public"."argus_current_customer_id"() TO "argus_runtime";


--
-- Name: FUNCTION "argus_merchant_key"("description" "text"); Type: ACL; Schema: public; Owner: argus_owner
--

REVOKE ALL ON FUNCTION "public"."argus_merchant_key"("description" "text") FROM PUBLIC;
GRANT ALL ON FUNCTION "public"."argus_merchant_key"("description" "text") TO "argus_runtime";


--
-- Name: TABLE "__EFMigrationsHistory"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT ON TABLE "public"."__EFMigrationsHistory" TO "argus_runtime";


--
-- Name: TABLE "budget_plan_state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."budget_plan_state" TO "argus_runtime";


--
-- Name: COLUMN "budget_plan_state"."revision"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("revision") ON TABLE "public"."budget_plan_state" TO "argus_runtime";


--
-- Name: TABLE "categories"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."display_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("display_name") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."normalized_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_name") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."kind"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("kind") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."is_default"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_default") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."is_archived"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_archived") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."archived_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("archived_at") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."sort_order"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("sort_order") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: COLUMN "categories"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."categories" TO "argus_runtime";


--
-- Name: TABLE "category_budget_plans"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."category_budget_plans" TO "argus_runtime";


--
-- Name: COLUMN "category_budget_plans"."planned_amount"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("planned_amount") ON TABLE "public"."category_budget_plans" TO "argus_runtime";


--
-- Name: COLUMN "category_budget_plans"."changed_revision"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("changed_revision") ON TABLE "public"."category_budget_plans" TO "argus_runtime";


--
-- Name: TABLE "category_group_memberships"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."category_group_memberships" TO "argus_runtime";


--
-- Name: COLUMN "category_group_memberships"."group_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("group_id") ON TABLE "public"."category_group_memberships" TO "argus_runtime";


--
-- Name: COLUMN "category_group_memberships"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."category_group_memberships" TO "argus_runtime";


--
-- Name: TABLE "category_group_state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."category_group_state" TO "argus_runtime";


--
-- Name: COLUMN "category_group_state"."revision"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("revision") ON TABLE "public"."category_group_state" TO "argus_runtime";


--
-- Name: COLUMN "category_group_state"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."category_group_state" TO "argus_runtime";


--
-- Name: TABLE "category_groups"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."category_groups" TO "argus_runtime";


--
-- Name: COLUMN "category_groups"."display_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("display_name") ON TABLE "public"."category_groups" TO "argus_runtime";


--
-- Name: COLUMN "category_groups"."normalized_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_name") ON TABLE "public"."category_groups" TO "argus_runtime";


--
-- Name: COLUMN "category_groups"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."category_groups" TO "argus_runtime";


--
-- Name: TABLE "customers"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT INSERT("id") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."canonical_email"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT INSERT("canonical_email") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."password_hash"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT INSERT("password_hash"),UPDATE("password_hash") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."email_verified_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("email_verified_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."subscriber_activated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("subscriber_activated_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."next_billing_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("next_billing_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."created_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT INSERT("created_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT INSERT("updated_at"),UPDATE("updated_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."failed_login_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("failed_login_count") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."locked_until"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("locked_until") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."categories_seeded_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("categories_seeded_at") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: COLUMN "customers"."suggestion_exclusions"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suggestion_exclusions") ON TABLE "public"."customers" TO "argus_runtime";


--
-- Name: TABLE "data_migrations"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT ON TABLE "public"."data_migrations" TO "argus_runtime";


--
-- Name: TABLE "email_verification_tokens"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."email_verification_tokens" TO "argus_runtime";


--
-- Name: COLUMN "email_verification_tokens"."consumed_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("consumed_at") ON TABLE "public"."email_verification_tokens" TO "argus_runtime";


--
-- Name: TABLE "financial_accounts"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."display_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("display_name") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."institution"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("institution") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."is_archived"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_archived") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."archived_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("archived_at") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: COLUMN "financial_accounts"."import_version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("import_version") ON TABLE "public"."financial_accounts" TO "argus_runtime";


--
-- Name: TABLE "import_commit_receipts"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: COLUMN "import_commit_receipts"."state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("state") ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: COLUMN "import_commit_receipts"."result"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("result") ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: COLUMN "import_commit_receipts"."deletion_digest"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("deletion_digest") ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: COLUMN "import_commit_receipts"."deletion_expected_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("deletion_expected_count") ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: COLUMN "import_commit_receipts"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."import_commit_receipts" TO "argus_runtime";


--
-- Name: TABLE "import_quota_locks"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."import_quota_locks" TO "argus_runtime";


--
-- Name: COLUMN "import_quota_locks"."locked_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("locked_at") ON TABLE "public"."import_quota_locks" TO "argus_runtime";


--
-- Name: TABLE "import_review_rows"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."raw_values"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("raw_values") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."transaction_date"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("transaction_date") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."description"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("description") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."normalized_description"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_description") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."amount_cents"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("amount_cents") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."validation_codes"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("validation_codes") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."warnings"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("warnings") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."duplicate_state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("duplicate_state") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."duplicate_reasons"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("duplicate_reasons") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."matching_transaction_ids"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("matching_transaction_ids") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."matching_import_ids"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("matching_import_ids") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."near_candidates"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("near_candidates") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."near_candidate_total"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("near_candidate_total") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."within_file_group"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("within_file_group") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."within_file_state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("within_file_state") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."skip"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("skip") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."override"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("override") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."suggested_tag_ids"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suggested_tag_ids") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."selected_tag_ids"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("selected_tag_ids") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."suggested_category_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suggested_category_id") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."selected_category_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("selected_category_id") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."category_decided"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("category_decided") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."suggested_category_evidence"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suggested_category_evidence") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."suggested_tag_evidence"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suggested_tag_evidence") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."keep_without_description"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("keep_without_description") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: COLUMN "import_review_rows"."replace_transaction_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("replace_transaction_id") ON TABLE "public"."import_review_rows" TO "argus_runtime";


--
-- Name: TABLE "import_reviews"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."parser_config"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("parser_config") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."start_date"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("start_date") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."end_date"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("end_date") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("version") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."status"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("status") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."account_import_version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("account_import_version") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."statement_fingerprint"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("statement_fingerprint") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."summary_hash"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("summary_hash") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."total_rows"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("total_rows") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."imported_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("imported_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."suppressed_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("suppressed_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."skipped_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("skipped_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."possible_duplicate_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("possible_duplicate_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."exact_override_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("exact_override_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."statement_override"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("statement_override") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."statement_override_count"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("statement_override_count") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."payload_bytes"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("payload_bytes") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: COLUMN "import_reviews"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."import_reviews" TO "argus_runtime";


--
-- Name: TABLE "merchant_aliases"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: COLUMN "merchant_aliases"."display_alias"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("display_alias") ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: COLUMN "merchant_aliases"."normalized_alias"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_alias") ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: COLUMN "merchant_aliases"."merchant_tag_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("merchant_tag_id") ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: COLUMN "merchant_aliases"."category_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("category_id") ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: COLUMN "merchant_aliases"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."merchant_aliases" TO "argus_runtime";


--
-- Name: TABLE "merchant_tags"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: COLUMN "merchant_tags"."display_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("display_name") ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: COLUMN "merchant_tags"."normalized_name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_name") ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: COLUMN "merchant_tags"."is_archived"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_archived") ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: COLUMN "merchant_tags"."archived_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("archived_at") ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: COLUMN "merchant_tags"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."merchant_tags" TO "argus_runtime";


--
-- Name: TABLE "password_reset_tokens"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."password_reset_tokens" TO "argus_runtime";


--
-- Name: COLUMN "password_reset_tokens"."consumed_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("consumed_at") ON TABLE "public"."password_reset_tokens" TO "argus_runtime";


--
-- Name: TABLE "salary_cycle_starts"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."salary_cycle_starts" TO "argus_runtime";


--
-- Name: TABLE "salary_cycle_state"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."salary_cycle_state" TO "argus_runtime";


--
-- Name: COLUMN "salary_cycle_state"."revision"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("revision") ON TABLE "public"."salary_cycle_state" TO "argus_runtime";


--
-- Name: COLUMN "salary_cycle_state"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."salary_cycle_state" TO "argus_runtime";


--
-- Name: TABLE "savings_goal_entries"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."savings_goal_entries" TO "argus_runtime";


--
-- Name: TABLE "savings_goals"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."name"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("name") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."target_amount"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("target_amount") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."target_date"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("target_date") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."is_archived"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_archived") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."archived_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("archived_at") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("version") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: COLUMN "savings_goals"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."savings_goals" TO "argus_runtime";


--
-- Name: TABLE "schema_migrations"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT ON TABLE "public"."schema_migrations" TO "argus_runtime";


--
-- Name: TABLE "sessions"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."sessions" TO "argus_runtime";


--
-- Name: COLUMN "sessions"."revoked_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("revoked_at") ON TABLE "public"."sessions" TO "argus_runtime";


--
-- Name: COLUMN "sessions"."last_seen_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("last_seen_at") ON TABLE "public"."sessions" TO "argus_runtime";


--
-- Name: TABLE "statement_imports"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."statement_imports" TO "argus_runtime";


--
-- Name: COLUMN "statement_imports"."is_hidden"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_hidden") ON TABLE "public"."statement_imports" TO "argus_runtime";


--
-- Name: COLUMN "statement_imports"."hidden_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("hidden_at") ON TABLE "public"."statement_imports" TO "argus_runtime";


--
-- Name: COLUMN "statement_imports"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."statement_imports" TO "argus_runtime";


--
-- Name: COLUMN "statement_imports"."version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("version") ON TABLE "public"."statement_imports" TO "argus_runtime";


--
-- Name: TABLE "transaction_merchant_tags"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."transaction_merchant_tags" TO "argus_runtime";


--
-- Name: TABLE "transaction_operation_items"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."transaction_operation_items" TO "argus_runtime";


--
-- Name: TABLE "transaction_operations"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."status"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("status") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."action"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("action") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."target_stamps"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("target_stamps") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."applied_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("applied_at") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."terminal_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("terminal_at") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: COLUMN "transaction_operations"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."transaction_operations" TO "argus_runtime";


--
-- Name: TABLE "transactions"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT SELECT,INSERT,DELETE ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."description"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("description") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."normalized_description"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("normalized_description") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."category_id"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("category_id") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."identity_key"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("identity_key") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."occurrence_index"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("occurrence_index") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."is_hidden_by_user"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("is_hidden_by_user") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."version"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("version") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."updated_at"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("updated_at") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."category_confirmed"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("category_confirmed") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."description_unavailable"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("description_unavailable") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- Name: COLUMN "transactions"."description_provenance"; Type: ACL; Schema: public; Owner: argus_owner
--

GRANT UPDATE("description_provenance") ON TABLE "public"."transactions" TO "argus_runtime";


--
-- PostgreSQL database dump complete
--
