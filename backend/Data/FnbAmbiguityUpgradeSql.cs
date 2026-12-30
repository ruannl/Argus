namespace argus.Server.Data;

/// <summary>
/// Conservative upgrade SQL for FNB PDF transactions and prepared reviews that
/// predate the persisted description_unavailable flag. Historical provenance is
/// treated as unavailable so no overwrite or duplicate decision is guessed.
/// </summary>
public static class FnbAmbiguityUpgradeSql
{
    public const string UpgradeSql = """
        UPDATE transactions
        SET description_unavailable = TRUE
        WHERE source_type IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf');

        WITH missing AS (
            SELECT r.row_id,
                   jsonb_agg(jsonb_build_object(
                       'candidateId', t.id::text,
                       'source', 'existing',
                       'importId', t.statement_import_id::text,
                       'transactionDate', to_char(t.transaction_date, 'YYYY-MM-DD'),
                       'amount', t.amount::text,
                       'description', t.description,
                       'similarity', 0,
                       'reasons', jsonb_build_array('near_match', 'ambiguous_description_match'),
                       'existingDescriptionUnavailable', TRUE
                   )) AS added,
                   COUNT(*) AS added_count
            FROM import_review_rows r
            JOIN import_reviews rv ON rv.id = r.review_id
            JOIN transactions t
              ON t.customer_id = r.customer_id
             AND t.financial_account_id = rv.financial_account_id
             AND t.transaction_date = r.transaction_date
             AND t.amount * 100 = r.amount_cents
             AND t.source_type = rv.source_kind
             AND t.normalized_description <> r.normalized_description
            WHERE rv.status = 'Prepared'
              AND rv.source_kind IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf')
              AND r.transaction_date IS NOT NULL
              AND r.amount_cents IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1
                  FROM jsonb_array_elements(r.near_candidates) c
                  WHERE c->>'source' = 'existing'
                    AND c->>'candidateId' = t.id::text
              )
            GROUP BY r.row_id
        )
        UPDATE import_review_rows r
        SET near_candidates = r.near_candidates || m.added,
            near_candidate_total = r.near_candidate_total + m.added_count,
            duplicate_reasons = (
                CASE WHEN r.duplicate_reasons @> '["near_match"]'::jsonb
                     THEN r.duplicate_reasons
                     ELSE r.duplicate_reasons || '["near_match"]'::jsonb END
            ) || CASE WHEN r.duplicate_reasons @> '["ambiguous_description_match"]'::jsonb
                      THEN '[]'::jsonb
                      ELSE '["ambiguous_description_match"]'::jsonb END
        FROM missing m
        WHERE r.row_id = m.row_id;

        WITH transformed AS (
            SELECT r.row_id,
                   jsonb_agg(
                       CASE WHEN amb.ambiguous THEN
                           c.candidate || jsonb_build_object(
                               'reasons',
                               CASE WHEN COALESCE(c.candidate->'reasons', '[]'::jsonb) @> '["ambiguous_description_match"]'::jsonb
                                    THEN COALESCE(c.candidate->'reasons', '[]'::jsonb)
                                    ELSE COALESCE(c.candidate->'reasons', '[]'::jsonb) || '["ambiguous_description_match"]'::jsonb END,
                               'existingDescriptionUnavailable',
                               CASE WHEN c.candidate->>'source' = 'existing' THEN TRUE
                                    ELSE COALESCE((c.candidate->>'existingDescriptionUnavailable')::boolean, FALSE) END)
                       ELSE c.candidate END
                       ORDER BY c.ordinality
                   ) AS candidates,
                   bool_or(amb.ambiguous) AS any_ambiguous
            FROM import_review_rows r
            JOIN import_reviews rv ON rv.id = r.review_id
            CROSS JOIN LATERAL jsonb_array_elements(r.near_candidates) WITH ORDINALITY AS c(candidate, ordinality)
            CROSS JOIN LATERAL (
                SELECT CASE
                    WHEN c.candidate->>'source' = 'existing' THEN EXISTS (
                        SELECT 1 FROM transactions t
                        WHERE t.id = (c.candidate->>'candidateId')::uuid
                          AND t.customer_id = r.customer_id
                          AND t.source_type = rv.source_kind)
                    WHEN c.candidate->>'source' = 'review' THEN (
                        r.warnings @> '["description_unavailable"]'::jsonb OR EXISTS (
                            SELECT 1 FROM import_review_rows other
                            WHERE other.review_id = r.review_id
                              AND other.row_id = (c.candidate->>'candidateId')::uuid
                              AND other.warnings @> '["description_unavailable"]'::jsonb))
                    ELSE FALSE
                END AS ambiguous
            ) amb
            WHERE rv.status = 'Prepared'
              AND rv.source_kind IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf')
              AND r.near_candidate_total > 0
            GROUP BY r.row_id
        )
        UPDATE import_review_rows r
        SET near_candidates = t.candidates,
            duplicate_reasons = CASE
                WHEN t.any_ambiguous AND NOT (r.duplicate_reasons @> '["ambiguous_description_match"]'::jsonb)
                THEN r.duplicate_reasons || '["ambiguous_description_match"]'::jsonb
                ELSE r.duplicate_reasons END
        FROM transformed t
        WHERE r.row_id = t.row_id;
        """;
}
