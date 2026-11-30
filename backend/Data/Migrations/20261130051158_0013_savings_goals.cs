using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0013_savings_goals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "savings_goals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    goal_kind = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    target_amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    set_aside_amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    paid_amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    target_date = table.Column<DateOnly>(type: "date", nullable: true),
                    amounts_confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false),
                    archived_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("savings_goals_pkey", x => new { x.customer_id, x.id });
                    table.CheckConstraint("savings_goals_amounts_check", "set_aside_amount >= 0 AND paid_amount >= 0 AND (goal_kind <> 'reserve' OR paid_amount = 0)");
                    table.CheckConstraint("savings_goals_archive_check", "(is_archived AND archived_at IS NOT NULL) OR (NOT is_archived AND archived_at IS NULL)");
                    table.CheckConstraint("savings_goals_goal_kind_check", "goal_kind IN ('reserve', 'planned_expense')");
                    table.CheckConstraint("savings_goals_target_amount_check", "target_amount > 0");
                    table.CheckConstraint("savings_goals_version_check", "version > 0");
                    table.ForeignKey(
                        name: "savings_goals_customer_id_fkey",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "savings_goals_customer_status_created_idx",
                table: "savings_goals",
                columns: new[] { "customer_id", "is_archived", "created_at", "id" });

            // Prefix 13 adds its own forced-RLS policies and least-privilege
            // grants. Prefix 11 and 12 policy SQL stays frozen.
            migrationBuilder.Sql(CustomerIsolationSql.BuildSavingsGoalIsolationSql());
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("savings-goal migrations do not support destructive reversal");
    }
}
