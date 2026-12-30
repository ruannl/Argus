using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0022_filtered_merchant_key : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                CREATE OR REPLACE FUNCTION argus_merchant_key(description TEXT) RETURNS TEXT
                LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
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
                $$;

                DROP INDEX transactions_customer_merchant_key_idx;
                ALTER TABLE transactions DROP COLUMN merchant_key;
                ALTER TABLE transactions
                    ADD COLUMN merchant_key TEXT GENERATED ALWAYS AS (argus_merchant_key(normalized_description)) STORED;
                CREATE INDEX transactions_customer_merchant_key_idx
                    ON transactions(customer_id, merchant_key, transaction_date);

                ALTER TABLE customers
                    ADD COLUMN suggestion_exclusions JSONB NOT NULL DEFAULT '[]'::jsonb;
                GRANT UPDATE (suggestion_exclusions) ON TABLE customers TO {DatabaseIsolationContract.RuntimeRole};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("filtered merchant key migrations do not support destructive reversal");
    }
}
