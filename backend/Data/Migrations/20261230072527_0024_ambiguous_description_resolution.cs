using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0024_ambiguous_description_resolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "description_unavailable",
                table: "transactions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "replace_transaction_id",
                table: "import_review_rows",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "description_provenance",
                table: "transactions",
                type: "text",
                nullable: false,
                defaultValue: "unknown");

            migrationBuilder.Sql($"""
                UPDATE transactions
                SET description_unavailable = TRUE
                WHERE source_type IN ('fnb_cheque_pdf', 'fnb_credit_card_pdf')
                  AND description = 'No description'
                  AND normalized_description = '';

                GRANT UPDATE (description, normalized_description, identity_key, occurrence_index, description_unavailable, description_provenance)
                    ON TABLE transactions TO {DatabaseIsolationContract.RuntimeRole};
                GRANT UPDATE (replace_transaction_id)
                    ON TABLE import_review_rows TO {DatabaseIsolationContract.RuntimeRole};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("ambiguous description resolution migrations do not support destructive reversal");
    }
}
