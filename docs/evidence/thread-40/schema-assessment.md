# Thread #40 — Schema assessment, without redesign

Reviewed the actual fresh catalog at `4e25a55` on PostgreSQL 16.15 against the
current entity model, isolation contract and consuming code. The migration
chain's 26 steps and two historical ledgers are a maintenance cost by design;
their existence does not establish defects in the resulting business schema.
No application object is changed by this assessment.

## Confirmed costs and candidate follow-up

- **Two statement-child indexes maintain the same search keys.**
  `transactions_statement_row_key` is a unique B-tree required by the
  same-customer/statement/source-row uniqueness constraint.
  `transactions_statement_children_idx` is a non-unique B-tree on exactly
  the same columns and order. Neither is partial, clustered or a replica
  identity. The disposable catalog showed only the secondary index's
  dependencies on its three columns; the unique index has the internal
  dependency on the uniqueness constraint. A restricted-runtime plan on
  10,000 rows across 50 synthetic statements used the secondary index for
  both the statement count and the ordered first page implemented by
  `StatementImportStore.GetStatementAsync` and `ReadStatementRowsAsync`.
  When only the unique index was visible in the rolled-back test transaction,
  both queries used it with the same scan/sort shape and row-security
  predicates. Both indexes occupied 835,584 bytes in this sample. Maintaining
  the second index adds storage and write work. Confidence is high for the
  overlap in these paths, not for a production latency claim. Consider
  removing only the secondary index in a separate schema decision after
  representative comparison of writes, deletes/cascades and report queries.
  This baseline preserves both. See `statement-index-probe.sql` and
  `statement-index-probe.txt`.

## Intentional constraints and observed limits

| Area | Observation and impact | Confidence / action |
| --- | --- | --- |
| Customer-leading indexes | The reference retains separate customer-leading transaction indexes for account, category, amount, date and merchant key, and the partial unconfirmed index. `TransactionReadQueries` and `ReportStore` constrain by customer and use different filters/orderings. Common first columns do not make these definitions equivalent. | High about actual definitions and consumers; unknown use frequencies. Make no reduction on this evidence. |
| Composite ownership keys | Transaction foreign keys bind the customer to account and category, and bind customer/account/statement together; category-group memberships and budgets bind category ownership and kind. This prevents a valid foreign identifier from linking a row to a different owner, account or category kind. `CustomerDbScope` establishes separate transaction-local row visibility. | High; retain the composite keys and row security together. |
| Nullable source identifier pair | `transactions_source_id_pair_check` and `import_review_rows_source_id_pair_check` require either both source pieces or neither, not a partially populated pair. `StatementImportStore` writes both features together and supports sources lacking an external ID. Non-null does not imply non-empty; the database check is a pairing invariant, not source-format validation. | High on pair enforcement; no defect shown in supported imports. Retain both checks. |
| Description provenance | `transactions.description_provenance` is `NOT NULL DEFAULT 'unknown'` with an explicit runtime column update grant, distinct from `description_unavailable`. `StatementImportStore` uses provenance for matching and replacement decisions. No database enum check was observed; `unknown` remains a valid fallback and the migration does not infer it from the old flag. | High; preserve the column, grant and separate runtime logic. No new constraint without an explicit business decision. |
| Monetary representation | Transactions use signed `numeric(18,2)` and import drafts store integer cents; budgets and goal entries enforce positive values while the application checks goal-kind and balance rules separately. A transaction's direction is conveyed by sign, so a universal positive-amount constraint would break behavior. | High on catalog/app boundaries. No representation change. |
| Paid-cost source check | PostgreSQL accepts a `CHECK` when its result is unknown. In the recorded `savings_goal_entries_source_check`, a `paid_cost` whose `source` is SQL NULL makes the whole expression unknown rather than false. `GoalRequestParser` requires a source for the supported write path and `GoalStore` writes the validated request. This is a database-layer gap for an alternate writer, not proof that the current API admits such a row. | High on the constraint expression; no production rows examined. A separate goal-ledger schema decision can tighten it after checking data and all legitimate writers. Preserve current behavior in this baseline. |
| Retention and cascades | The restricted cleanup routines expire review payloads and operation manifests in bounded batches, and prune eligible review headers after 30 days; they do not give runtime unrestricted deletes. Statement children cascade with their statement, while import receipts and operation items deliberately lack a cascading link to the live statement or transaction, preserving replay/deletion evidence. | High on definitions and source. Long-term production retention volume and operator needs are unknown. No change. |

There is no production workload measurement behind the index, retention or
latency observations. The redundant-index candidate and any constraint
hardening belong to separately approved schema work, not to this migration
baseline.
