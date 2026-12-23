using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0016_category_groups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "category_group_state",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("category_group_state_pkey", x => x.customer_id);
                    table.CheckConstraint("category_group_state_revision_check", "revision > 0");
                    table.ForeignKey(
                        name: "category_group_state_customer_id_fkey",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "category_groups",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    normalized_name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("category_groups_pkey", x => new { x.customer_id, x.id });
                    table.UniqueConstraint("category_groups_customer_normalized_name_key", x => new { x.customer_id, x.normalized_name });
                    table.ForeignKey(
                        name: "category_groups_customer_id_fkey",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "category_group_memberships",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category_kind = table.Column<string>(type: "text", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("category_group_memberships_pkey", x => new { x.customer_id, x.category_id });
                    table.CheckConstraint("category_group_memberships_category_kind_check", "category_kind = 'Expense'");
                    table.ForeignKey(
                        name: "category_group_memberships_category_fkey",
                        columns: x => new { x.customer_id, x.category_id, x.category_kind },
                        principalTable: "categories",
                        principalColumns: new[] { "customer_id", "id", "kind" });
                    table.ForeignKey(
                        name: "category_group_memberships_group_fkey",
                        columns: x => new { x.customer_id, x.group_id },
                        principalTable: "category_groups",
                        principalColumns: new[] { "customer_id", "id" });
                });

            migrationBuilder.CreateIndex(
                name: "category_group_memberships_group_idx",
                table: "category_group_memberships",
                columns: new[] { "customer_id", "group_id" });

            // Prefix 16 adds its own forced-RLS policies and least-privilege
            // grants. Earlier prefix policy SQL stays frozen.
            migrationBuilder.Sql(CustomerIsolationSql.BuildCategoryGroupIsolationSql());
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("category group migrations do not support destructive reversal");
    }
}
