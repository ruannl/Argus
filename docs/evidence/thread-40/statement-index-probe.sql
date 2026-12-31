-- Test evidence only. The capture wrapper proves the disposable cluster and
-- database identities before sending this file; all changes here roll back.
BEGIN;
SET LOCAL search_path = public, pg_catalog;

SELECT i.indexrelid::regclass, pg_get_indexdef(i.indexrelid),
       i.indisunique, i.indisreplident, i.indisclustered,
       pg_relation_size(i.indexrelid)
FROM pg_index i
WHERE i.indexrelid IN ('transactions_statement_row_key'::regclass, 'transactions_statement_children_idx'::regclass)
ORDER BY 1::text;

SELECT d.deptype, pg_describe_object(d.classid, d.objid, d.objsubid),
       pg_describe_object(d.refclassid, d.refobjid, d.refobjsubid)
FROM pg_depend d
WHERE (d.classid = 'pg_class'::regclass AND d.objid IN ('transactions_statement_row_key'::regclass, 'transactions_statement_children_idx'::regclass))
   OR (d.refclassid = 'pg_class'::regclass AND d.refobjid IN ('transactions_statement_row_key'::regclass, 'transactions_statement_children_idx'::regclass))
ORDER BY 2, 3;

INSERT INTO sessions (id, customer_id, token_hash, expires_at, last_seen_at, created_at)
SELECT '10000000-0000-0000-0000-000000000001', id, repeat('a', 64),
       clock_timestamp() + interval '1 hour', clock_timestamp(), clock_timestamp()
FROM customers WHERE canonical_email = 'user@example.test';

INSERT INTO financial_accounts (id, customer_id, display_name, created_at, updated_at)
SELECT '20000000-0000-0000-0000-000000000001', id, 'Synthetic account', now(), now()
FROM customers WHERE canonical_email = 'user@example.test';

INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label,
                              statement_fingerprint, start_date, end_date, created_at, updated_at)
SELECT ('30000000-0000-0000-0000-' || lpad(s::text, 12, '0'))::uuid, a.customer_id, a.id, 'fnb_csv',
       'Synthetic statement ' || s, 'synthetic-statement-' || s, DATE '2026-12-01', DATE '2026-12-31', now(), now()
FROM financial_accounts a CROSS JOIN generate_series(1, 50) s;

INSERT INTO transactions (id, customer_id, financial_account_id, statement_import_id, transaction_date, description,
                          normalized_description, amount, category_id, source_type, source_row_number, identity_key, created_at, updated_at)
SELECT gen_random_uuid(), s.customer_id, s.financial_account_id, s.id, DATE '2026-12-01', 'Synthetic transaction',
       'synthetic transaction', -12.34, c.id, 'fnb_csv', n, s.statement_fingerprint || ':' || n, now(), now()
FROM statement_imports s CROSS JOIN generate_series(1, 200) n
CROSS JOIN LATERAL (
    SELECT id FROM categories WHERE customer_id = s.customer_id AND kind = 'Expense' ORDER BY normalized_name LIMIT 1
) c;
ANALYZE transactions, statement_imports;

SELECT i.indexrelid::regclass, pg_relation_size(i.indexrelid)
FROM pg_index i
WHERE i.indexrelid IN ('transactions_statement_row_key'::regclass, 'transactions_statement_children_idx'::regclass)
ORDER BY i.indexrelid::regclass::text;

SELECT set_config('argus.customer_id', (SELECT id::text FROM customers WHERE canonical_email = 'user@example.test'), true) IS NOT NULL;
SELECT set_config('argus.session_hash', repeat('a', 64), true) IS NOT NULL;
SELECT set_config('argus.transaction_id', pg_current_xact_id()::text, true) IS NOT NULL;

SET LOCAL ROLE argus_runtime;
SELECT 'runtime scope established', argus_current_customer_id() IS NOT NULL;
SELECT 'with both indexes';
EXPLAIN (COSTS OFF) SELECT count(*) FROM transactions
WHERE customer_id = current_setting('argus.customer_id')::uuid AND statement_import_id = '30000000-0000-0000-0000-000000000011';
EXPLAIN (COSTS OFF) SELECT t.id, t.source_row_number, t.source_page, t.transaction_date, t.description, t.amount, t.is_hidden_by_user, s.is_hidden
FROM transactions t JOIN statement_imports s ON (t.customer_id, t.statement_import_id) = (s.customer_id, s.id)
WHERE t.customer_id = current_setting('argus.customer_id')::uuid AND t.statement_import_id = '30000000-0000-0000-0000-000000000011'
ORDER BY t.source_row_number, t.id LIMIT 200;

RESET ROLE;
SAVEPOINT both_indexes;
DROP INDEX transactions_statement_children_idx;
SET LOCAL ROLE argus_runtime;
SELECT 'with the unique constraint index only';
EXPLAIN (COSTS OFF) SELECT count(*) FROM transactions
WHERE customer_id = current_setting('argus.customer_id')::uuid AND statement_import_id = '30000000-0000-0000-0000-000000000011';
EXPLAIN (COSTS OFF) SELECT t.id, t.source_row_number, t.source_page, t.transaction_date, t.description, t.amount, t.is_hidden_by_user, s.is_hidden
FROM transactions t JOIN statement_imports s ON (t.customer_id, t.statement_import_id) = (s.customer_id, s.id)
WHERE t.customer_id = current_setting('argus.customer_id')::uuid AND t.statement_import_id = '30000000-0000-0000-0000-000000000011'
ORDER BY t.source_row_number, t.id LIMIT 200;
ROLLBACK TO both_indexes;
ROLLBACK;
