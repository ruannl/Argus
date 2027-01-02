using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class StatementReconciliationEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<JsonDocument>(
                name: "reconciliation_counts",
                table: "statement_imports",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<JsonDocument>(
                name: "reconciliation_state",
                table: "import_review_rows",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "transactions_customer_account_id_key",
                table: "transactions",
                columns: new[] { "customer_id", "financial_account_id", "id" });

            migrationBuilder.CreateTable(
                name: "statement_reconciliations",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    supporting_import_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_slot = table.Column<int>(type: "integer", nullable: false),
                    financial_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    decision = table.Column<string>(type: "text", nullable: false),
                    target_transaction_id = table.Column<Guid>(type: "uuid", nullable: true),
                    supporting_date = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("statement_reconciliations_pkey", x => new { x.customer_id, x.supporting_import_id, x.source_slot });
                    table.CheckConstraint("reconciliation_date", "(decision = 'match') = (supporting_date IS NOT NULL)");
                    table.CheckConstraint("reconciliation_kind", "decision IN ('match', 'separate', 'skip')");
                    table.CheckConstraint("reconciliation_slot_positive", "source_slot > 0");
                    table.CheckConstraint("reconciliation_target", "(decision = 'match') = (target_transaction_id IS NOT NULL)");
                    table.ForeignKey(
                        name: "reconciliation_support_fk",
                        columns: x => new { x.customer_id, x.financial_account_id, x.supporting_import_id },
                        principalTable: "statement_imports",
                        principalColumns: new[] { "customer_id", "financial_account_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "reconciliation_target_fk",
                        columns: x => new { x.customer_id, x.financial_account_id, x.target_transaction_id },
                        principalTable: "transactions",
                        principalColumns: new[] { "customer_id", "financial_account_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "reconciliation_reverse",
                table: "statement_reconciliations",
                columns: new[] { "customer_id", "financial_account_id", "target_transaction_id" });

            migrationBuilder.CreateIndex(
                name: "reconciliation_target_once",
                table: "statement_reconciliations",
                columns: new[] { "customer_id", "supporting_import_id", "target_transaction_id" },
                unique: true);

            migrationBuilder.Sql($"""
                ALTER TABLE statement_reconciliations ENABLE ROW LEVEL SECURITY;
                ALTER TABLE statement_reconciliations FORCE ROW LEVEL SECURITY;
                CREATE POLICY argus_runtime_customer ON statement_reconciliations
                    AS PERMISSIVE FOR ALL TO {DatabaseIsolationContract.RuntimeRole}
                    USING (customer_id = (SELECT argus_current_customer_id()))
                    WITH CHECK (COALESCE(customer_id = (SELECT argus_current_customer_id()), false));
                CREATE POLICY argus_owner_maintenance ON statement_reconciliations
                    AS PERMISSIVE FOR ALL TO {DatabaseIsolationContract.OwnerRole} USING (true) WITH CHECK (true);
                GRANT SELECT, INSERT, DELETE ON statement_reconciliations TO {DatabaseIsolationContract.RuntimeRole};
                GRANT UPDATE (reconciliation_state) ON import_review_rows TO {DatabaseIsolationContract.RuntimeRole};
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Reconciliation evidence cannot be discarded by a downgrade.");
    }
}
