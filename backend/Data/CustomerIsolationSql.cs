namespace argus.Server.Data;

/// <summary>
/// Frozen function bodies for the initial baseline and reconciliation schema.
/// New versions must use separate constants so the original migration keeps
/// emitting the exact same SQL. The customer-isolation schema includes
/// transaction/session authority helper, owner-only cleanup gateways, RLS on
/// all protected relations and the runtime grant allowlist. The SQL is kept
/// out of the EF migration body so tests and validators can compare the same
/// contract text.
/// </summary>
public static class CustomerIsolationSql
{
    /// <summary>
    /// Expected definition for <c>argus_current_customer_id</c>. The startup validator compares
    /// the installed prosrc against this text after whitespace normalization.
    /// </summary>
    public const string AuthorityFunctionBody = """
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
        """;

    /// <summary>
    /// Expected definition for <c>argus_cleanup_import_reviews</c>. The startup validator compares
    /// the installed prosrc against this text after whitespace normalization.
    /// </summary>
    public const string ImportCleanupBody = """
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
        """;

    /// <summary>
    /// Expected definition for <c>argus_cleanup_transaction_operations</c>. The startup validator compares
    /// the installed prosrc against this text after whitespace normalization.
    /// </summary>
    public const string TransactionCleanupBody = """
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
        """;
}
