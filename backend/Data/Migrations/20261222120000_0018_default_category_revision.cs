using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0018_default_category_revision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1. Rename untouched defaults that have a direct replacement in
            // the revised consumer-oriented default set. A rename is skipped
            // when its target name is already taken, and renamed, kind-changed
            // or archived categories never match.
            migrationBuilder.Sql("""
                DO $default_renames$
                DECLARE
                    mapping RECORD;
                BEGIN
                    FOR mapping IN
                        SELECT * FROM (VALUES
                            ('Dining and takeaways', 'Dining out', 'Expense', 16),
                            ('Restaurants', 'Dining out', 'Expense', 16),
                            ('Housing', 'Rent / bond repayment', 'Expense', 1),
                            ('Housing and rent', 'Rent / bond repayment', 'Expense', 1),
                            ('Home loan', 'Rent / bond repayment', 'Expense', 1),
                            ('Electricity', 'Utilities', 'Expense', 4),
                            ('Health', 'Medical expenses', 'Expense', 12),
                            ('Medical Insurance', 'Medical insurance', 'Expense', 11),
                            ('Education and school fees', 'Education', 'Expense', 20),
                            ('Electronics and repairs', 'Household goods', 'Expense', 19),
                            ('Fees and charges', 'Bank fees and charges', 'Expense', 25),
                            ('Rental income', 'Other income', 'Income', 28)
                        ) AS items(old_name, new_name, kind, sort_order)
                    LOOP
                        UPDATE categories AS category
                        SET display_name = mapping.new_name,
                            normalized_name = lower(mapping.new_name),
                            sort_order = mapping.sort_order,
                            updated_at = NOW()
                        WHERE category.is_default
                          AND NOT category.is_system
                          AND NOT category.is_archived
                          AND category.kind = mapping.kind
                          AND category.display_name = mapping.old_name
                          AND category.normalized_name = lower(mapping.old_name)
                          AND EXISTS (
                              SELECT 1
                              FROM customers AS customer
                              WHERE customer.id = category.customer_id
                                AND customer.categories_seeded_at IS NOT NULL)
                          AND NOT EXISTS (
                              SELECT 1
                              FROM categories AS existing
                              WHERE existing.customer_id = category.customer_id
                                AND existing.normalized_name = lower(mapping.new_name)
                                AND existing.id <> category.id);
                    END LOOP;
                END
                $default_renames$;
                """);

            // 2. Insert missing defaults from the revised set. Old standardized
            // names that remain in the new set are not recreated when absent,
            // so a customer's deletion or rename is respected; all genuinely
            // new names are added when no category already owns that name.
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
                    ('Rent / bond repayment', 'Expense', 1),
                    ('Rates and taxes', 'Expense', 2),
                    ('Levies', 'Expense', 3),
                    ('Utilities', 'Expense', 4),
                    ('Home maintenance', 'Expense', 5),
                    ('Fuel', 'Expense', 6),
                    ('Public transport and rides', 'Expense', 7),
                    ('Vehicle maintenance', 'Expense', 8),
                    ('Parking and tolls', 'Expense', 9),
                    ('Medical aid', 'Expense', 10),
                    ('Medical insurance', 'Expense', 11),
                    ('Medical expenses', 'Expense', 12),
                    ('Short-term insurance', 'Expense', 13),
                    ('Life and funeral cover', 'Expense', 14),
                    ('Groceries', 'Expense', 15),
                    ('Dining out', 'Expense', 16),
                    ('Clothing', 'Expense', 17),
                    ('Personal care', 'Expense', 18),
                    ('Household goods', 'Expense', 19),
                    ('Education', 'Expense', 20),
                    ('Entertainment', 'Expense', 21),
                    ('Subscriptions', 'Expense', 22),
                    ('Travel', 'Expense', 23),
                    ('Gifts and donations', 'Expense', 24),
                    ('Bank fees and charges', 'Expense', 25),
                    ('Other expenses', 'Expense', 26),
                    ('Salary', 'Income', 27),
                    ('Other income', 'Income', 28),
                    ('Transfers', 'Transfer', 29),
                    ('Excluded', 'Excluded', 30)
                ) AS defaults(display_name, kind, sort_order)
                WHERE customer.categories_seeded_at IS NOT NULL
                  AND lower(defaults.display_name) NOT IN (
                      'groceries',
                      'dining out',
                      'utilities',
                      'education',
                      'entertainment',
                      'subscriptions',
                      'travel',
                      'other expenses',
                      'salary',
                      'other income',
                      'transfers',
                      'excluded')
                  AND NOT EXISTS (
                      SELECT 1
                      FROM categories AS existing
                      WHERE existing.customer_id = customer.id
                        AND existing.normalized_name = lower(defaults.display_name));
                """);

            // 3. Archive untouched old defaults that have no direct counterpart
            // in the revised set. Their rows and ids stay in place, preserving
            // transactions, aliases, review rows, budgets and group memberships.
            migrationBuilder.Sql("""
                DO $obsolete_defaults$
                DECLARE
                    obsolete RECORD;
                BEGIN
                    FOR obsolete IN
                        SELECT * FROM (VALUES
                            ('Transport', 'Expense'),
                            ('Insurance', 'Expense'),
                            ('Shopping', 'Expense'),
                            ('Interest', 'Expense'),
                            ('Health', 'Expense'),
                            ('Housing', 'Expense'),
                            ('Housing and rent', 'Expense'),
                            ('Home loan', 'Expense'),
                            ('Dining and takeaways', 'Expense'),
                            ('Restaurants', 'Expense'),
                            ('Education and school fees', 'Expense'),
                            ('Electricity', 'Expense'),
                            ('Medical Insurance', 'Expense'),
                            ('Fees and charges', 'Expense'),
                            ('Rental income', 'Income'),
                            ('Electronics and repairs', 'Expense')
                        ) AS items(display_name, kind)
                    LOOP
                        UPDATE categories AS category
                        SET is_archived = TRUE,
                            archived_at = NOW(),
                            updated_at = NOW()
                        WHERE category.is_default
                          AND NOT category.is_system
                          AND NOT category.is_archived
                          AND category.kind = obsolete.kind
                          AND category.display_name = obsolete.display_name
                          AND category.normalized_name = lower(obsolete.display_name)
                          AND EXISTS (
                              SELECT 1
                              FROM customers AS customer
                              WHERE customer.id = category.customer_id
                                AND customer.categories_seeded_at IS NOT NULL);
                    END LOOP;
                END
                $obsolete_defaults$;
                """);

            // 4. Apply the revised sort order to active untouched defaults.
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
                    ('Fuel', 'Expense', 6),
                    ('Public transport and rides', 'Expense', 7),
                    ('Vehicle maintenance', 'Expense', 8),
                    ('Parking and tolls', 'Expense', 9),
                    ('Medical aid', 'Expense', 10),
                    ('Medical insurance', 'Expense', 11),
                    ('Medical expenses', 'Expense', 12),
                    ('Short-term insurance', 'Expense', 13),
                    ('Life and funeral cover', 'Expense', 14),
                    ('Groceries', 'Expense', 15),
                    ('Dining out', 'Expense', 16),
                    ('Clothing', 'Expense', 17),
                    ('Personal care', 'Expense', 18),
                    ('Household goods', 'Expense', 19),
                    ('Education', 'Expense', 20),
                    ('Entertainment', 'Expense', 21),
                    ('Subscriptions', 'Expense', 22),
                    ('Travel', 'Expense', 23),
                    ('Gifts and donations', 'Expense', 24),
                    ('Bank fees and charges', 'Expense', 25),
                    ('Other expenses', 'Expense', 26),
                    ('Salary', 'Income', 27),
                    ('Other income', 'Income', 28),
                    ('Transfers', 'Transfer', 29),
                    ('Excluded', 'Excluded', 30)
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

            // 5. Seed the default Housing group as the worked example for
            // existing seeded workspaces that do not already have a group with
            // that name. Existing groups and their memberships are left alone.
            migrationBuilder.Sql("""
                DO $housing_example$
                DECLARE
                    customer_row RECORD;
                    created_group UUID;
                BEGIN
                    FOR customer_row IN
                        SELECT customer.id AS customer_id
                        FROM customers AS customer
                        WHERE customer.categories_seeded_at IS NOT NULL
                          AND NOT EXISTS (
                              SELECT 1
                              FROM category_groups AS groups
                              WHERE groups.customer_id = customer.id
                                AND groups.normalized_name = 'housing')
                          AND EXISTS (
                              SELECT 1
                              FROM categories AS category
                              WHERE category.customer_id = customer.id
                                AND category.is_default
                                AND NOT category.is_system
                                AND NOT category.is_archived
                                AND category.kind = 'Expense'
                                AND category.normalized_name IN (
                                    'rent / bond repayment',
                                    'rates and taxes',
                                    'levies',
                                    'utilities',
                                    'home maintenance'))
                        ORDER BY customer.id
                    LOOP
                        INSERT INTO category_groups (
                            id, customer_id, display_name, normalized_name, created_at, updated_at
                        )
                        VALUES (
                            gen_random_uuid(), customer_row.customer_id, 'Housing', 'housing', NOW(), NOW()
                        )
                        RETURNING id INTO created_group;

                        INSERT INTO category_group_memberships (
                            customer_id, category_id, category_kind, group_id, updated_at
                        )
                        SELECT customer_row.customer_id, category.id, 'Expense', created_group, NOW()
                        FROM categories AS category
                        WHERE category.customer_id = customer_row.customer_id
                          AND category.is_default
                          AND NOT category.is_system
                          AND NOT category.is_archived
                          AND category.kind = 'Expense'
                          AND category.normalized_name IN (
                              'rent / bond repayment',
                              'rates and taxes',
                              'levies',
                              'utilities',
                              'home maintenance')
                          AND NOT EXISTS (
                              SELECT 1
                              FROM category_group_memberships AS membership
                              WHERE membership.customer_id = category.customer_id
                                AND membership.category_id = category.id);

                        INSERT INTO category_group_state (customer_id, revision, updated_at)
                        VALUES (customer_row.customer_id, 1, NOW())
                        ON CONFLICT (customer_id) DO UPDATE
                            SET revision = category_group_state.revision + 1,
                                updated_at = NOW();
                    END LOOP;
                END
                $housing_example$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("default category revision migrations do not support destructive reversal");
    }
}
