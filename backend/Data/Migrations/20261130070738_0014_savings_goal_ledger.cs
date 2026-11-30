using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0014_savings_goal_ledger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "savings_goal_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    goal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    source = table.Column<string>(type: "text", nullable: true),
                    refund_retained = table.Column<bool>(type: "boolean", nullable: true),
                    occurred_on = table.Column<DateOnly>(type: "date", nullable: false),
                    note = table.Column<string>(type: "text", nullable: true),
                    reverses_entry_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recorded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("savings_goal_entries_pkey", x => new { x.customer_id, x.id });
                    table.CheckConstraint("savings_goal_entries_amount_check", "amount > 0");
                    table.CheckConstraint("savings_goal_entries_kind_check", "kind IN ('contribution', 'withdrawal', 'paid_cost', 'refund', 'reversal')");
                    table.CheckConstraint("savings_goal_entries_refund_check", "(kind = 'refund' AND refund_retained IS NOT NULL) OR (kind <> 'refund' AND refund_retained IS NULL)");
                    table.CheckConstraint("savings_goal_entries_reversal_check", "(kind = 'reversal') = (reverses_entry_id IS NOT NULL)");
                    table.CheckConstraint("savings_goal_entries_source_check", "(kind = 'paid_cost' AND source IN ('reserve', 'outside')) OR (kind <> 'paid_cost' AND source IS NULL)");
                    table.ForeignKey(
                        name: "savings_goal_entries_customer_goal_fkey",
                        columns: x => new { x.customer_id, x.goal_id },
                        principalTable: "savings_goals",
                        principalColumns: new[] { "customer_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "savings_goal_entries_goal_timeline_idx",
                table: "savings_goal_entries",
                columns: new[] { "customer_id", "goal_id", "occurred_on", "recorded_at", "id" });

            migrationBuilder.CreateIndex(
                name: "savings_goal_entries_reversal_uidx",
                table: "savings_goal_entries",
                columns: new[] { "customer_id", "reverses_entry_id" },
                unique: true,
                filter: "reverses_entry_id IS NOT NULL");

            // Convert the old confirmed totals into opening movements before
            // the ledger becomes the only source of truth.
            migrationBuilder.Sql("""
                INSERT INTO savings_goal_entries
                    (id, customer_id, goal_id, kind, amount, source, refund_retained, occurred_on, note, reverses_entry_id, recorded_at)
                SELECT gen_random_uuid(), customer_id, id, 'contribution', set_aside_amount, NULL, NULL,
                       (amounts_confirmed_at AT TIME ZONE 'UTC')::date, NULL, NULL, amounts_confirmed_at
                FROM savings_goals
                WHERE set_aside_amount > 0;

                INSERT INTO savings_goal_entries
                    (id, customer_id, goal_id, kind, amount, source, refund_retained, occurred_on, note, reverses_entry_id, recorded_at)
                SELECT gen_random_uuid(), customer_id, id, 'paid_cost', paid_amount, 'outside', NULL,
                       (amounts_confirmed_at AT TIME ZONE 'UTC')::date, NULL, NULL, amounts_confirmed_at
                FROM savings_goals
                WHERE paid_amount > 0;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "savings_goals_amounts_check",
                table: "savings_goals");

            migrationBuilder.DropColumn(
                name: "amounts_confirmed_at",
                table: "savings_goals");

            migrationBuilder.DropColumn(
                name: "paid_amount",
                table: "savings_goals");

            migrationBuilder.DropColumn(
                name: "set_aside_amount",
                table: "savings_goals");

            // Prefix 14 adds its own forced-RLS policies and least-privilege
            // grants. Earlier prefix policy SQL stays frozen.
            migrationBuilder.Sql(CustomerIsolationSql.BuildSavingsGoalLedgerIsolationSql());
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("savings-goal ledger migrations do not support destructive reversal");
    }
}
