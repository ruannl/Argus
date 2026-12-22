using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0020_default_category_additions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Add the new consumer-default categories to every seeded
            // workspace when its name is still free. A customer-created
            // category with the same name wins and is left untouched.
            migrationBuilder.Sql("""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system,
                    is_default, is_archived, archived_at, sort_order, created_at, updated_at
                )
                SELECT gen_random_uuid(),
                       customer.id,
                       defaults.display_name,
                       lower(defaults.display_name),
                       defaults.kind,
                       FALSE,
                       TRUE,
                       FALSE,
                       NULL,
                       defaults.sort_order,
                       NOW(),
                       NOW()
                FROM customers AS customer
                CROSS JOIN (VALUES
                    ('Internet', 'Expense', 6),
                    ('Phone / mobile', 'Expense', 7),
                    ('Home security', 'Expense', 8),
                    ('Childcare', 'Expense', 23),
                    ('Pets', 'Expense', 24),
                    ('Debt repayments', 'Expense', 30),
                    ('Savings and investments', 'Transfer', 36)
                ) AS defaults(display_name, kind, sort_order)
                WHERE customer.categories_seeded_at IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM categories AS existing
                      WHERE existing.customer_id = customer.id
                        AND existing.normalized_name = lower(defaults.display_name));
                """);

            // Move untouched active defaults to the revised display order.
            // Renamed, kind-changed, archived and custom categories keep their
            // current order and are never recreated or rewritten here.
            migrationBuilder.Sql("""
                UPDATE categories AS category
                SET sort_order = defaults.sort_order,
                    updated_at = NOW()
                FROM (VALUES
                    ('Rent / bond repayment', 'Expense', 1),
                    ('Rates and taxes', 'Expense', 2),
                    ('Levies', 'Expense', 3),
                    ('Utilities', 'Expense', 4),
                    ('Home maintenance', 'Expense', 5),
                    ('Internet', 'Expense', 6),
                    ('Phone / mobile', 'Expense', 7),
                    ('Home security', 'Expense', 8),
                    ('Fuel', 'Expense', 9),
                    ('Public transport and rides', 'Expense', 10),
                    ('Vehicle maintenance', 'Expense', 11),
                    ('Parking and tolls', 'Expense', 12),
                    ('Medical aid', 'Expense', 13),
                    ('Medical insurance', 'Expense', 14),
                    ('Medical expenses', 'Expense', 15),
                    ('Short-term insurance', 'Expense', 16),
                    ('Life and funeral cover', 'Expense', 17),
                    ('Groceries', 'Expense', 18),
                    ('Dining out', 'Expense', 19),
                    ('Clothing', 'Expense', 20),
                    ('Personal care', 'Expense', 21),
                    ('Household goods', 'Expense', 22),
                    ('Childcare', 'Expense', 23),
                    ('Pets', 'Expense', 24),
                    ('Education', 'Expense', 25),
                    ('Entertainment', 'Expense', 26),
                    ('Subscriptions', 'Expense', 27),
                    ('Travel', 'Expense', 28),
                    ('Gifts and donations', 'Expense', 29),
                    ('Debt repayments', 'Expense', 30),
                    ('Bank fees and charges', 'Expense', 31),
                    ('Other expenses', 'Expense', 32),
                    ('Salary', 'Income', 33),
                    ('Other income', 'Income', 34),
                    ('Transfers', 'Transfer', 35),
                    ('Savings and investments', 'Transfer', 36),
                    ('Excluded', 'Excluded', 37)
                ) AS defaults(display_name, kind, sort_order)
                WHERE category.is_default
                  AND NOT category.is_system
                  AND NOT category.is_archived
                  AND category.kind = defaults.kind
                  AND category.display_name = defaults.display_name
                  AND category.normalized_name = lower(defaults.display_name)
                  AND EXISTS (
                      SELECT 1
                      FROM customers AS customer
                      WHERE customer.id = category.customer_id
                        AND customer.categories_seeded_at IS NOT NULL)
                  AND category.sort_order <> defaults.sort_order;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("default category addition migrations do not support destructive reversal");
    }
}
