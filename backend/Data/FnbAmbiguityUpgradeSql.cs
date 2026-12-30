namespace argus.Server.Data;

/// <summary>
/// Conservative upgrade SQL for FNB PDF transactions and prepared reviews that
/// predate the persisted description provenance. Historical rows are marked
/// unavailable for duplicate decisions but never given overwrite authority;
/// known-readable provenance and prepared candidate bounds are preserved.
/// </summary>
public static class FnbAmbiguityUpgradeSql
{
    public const string UpgradeSql = """
        UPDATE transactions
        SET description_unavailable = TRUE
        WHERE source_type IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf')
          AND description_provenance = 'unknown'
          AND description_unavailable = FALSE;

        UPDATE import_review_rows r
        SET duplicate_reasons = r.duplicate_reasons || '["ambiguous_description_match"]'::jsonb
        FROM import_reviews rv
        WHERE rv.id = r.review_id
          AND rv.status = 'Prepared'
          AND rv.source_kind IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf')
          AND NOT (r.duplicate_reasons @> '["ambiguous_description_match"]'::jsonb)
          AND (
              EXISTS (
                  SELECT 1
                  FROM transactions t
                  WHERE t.customer_id = r.customer_id
                    AND t.financial_account_id = rv.financial_account_id
                    AND t.transaction_date = r.transaction_date
                    AND t.amount * 100 = r.amount_cents
                    AND t.source_type = rv.source_kind
                    AND t.normalized_description <> r.normalized_description
                    AND (
                        t.description_unavailable
                        OR t.normalized_description = ''
                        OR r.warnings @> '["description_unavailable"]'::jsonb
                        OR r.normalized_description = ''
                    )
              )
              OR EXISTS (
                  SELECT 1
                  FROM jsonb_array_elements(r.near_candidates) c
                  JOIN import_review_rows other
                    ON other.review_id = r.review_id
                   AND other.row_id = (c->>'candidateId')::uuid
                  WHERE c->>'source' = 'review'
                    AND (
                        r.warnings @> '["description_unavailable"]'::jsonb
                        OR other.warnings @> '["description_unavailable"]'::jsonb
                        OR r.normalized_description = ''
                        OR other.normalized_description = ''
                    )
              )
          );
        """;
}
