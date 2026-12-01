using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0015_category_budget_plans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "categories_customer_id_id_kind_key",
                table: "categories",
                columns: new[] { "customer_id", "id", "kind" });

            migrationBuilder.CreateTable(
                name: "budget_plan_state",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("budget_plan_state_pkey", x => x.customer_id);
                    table.CheckConstraint("budget_plan_state_revision_check", "revision > 0");
                    table.ForeignKey(
                        name: "budget_plan_state_customer_id_fkey",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "category_budget_plans",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category_kind = table.Column<string>(type: "text", nullable: false),
                    planned_amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    changed_revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("category_budget_plans_pkey", x => new { x.customer_id, x.category_id });
                    table.CheckConstraint("category_budget_plans_category_kind_check", "category_kind = 'Expense'");
                    table.CheckConstraint("category_budget_plans_changed_revision_check", "changed_revision > 0");
                    table.CheckConstraint("category_budget_plans_planned_amount_check", "planned_amount > 0 AND planned_amount <= 9999999999999999.99");
                    table.ForeignKey(
                        name: "category_budget_plans_category_fkey",
                        columns: x => new { x.customer_id, x.category_id, x.category_kind },
                        principalTable: "categories",
                        principalColumns: new[] { "customer_id", "id", "kind" });
                    table.ForeignKey(
                        name: "category_budget_plans_customer_state_fkey",
                        column: x => x.customer_id,
                        principalTable: "budget_plan_state",
                        principalColumn: "customer_id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Prefix 15 adds its own forced-RLS policies and least-privilege
            // grants. Earlier prefix policy SQL stays frozen.
            migrationBuilder.Sql(CustomerIsolationSql.BuildCategoryBudgetPlanIsolationSql());
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("category budget plan migrations do not support destructive reversal");
    }
}
