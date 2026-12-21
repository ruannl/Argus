using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace argus.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class _0017_default_category_backfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Standardize untouched defaults for already-seeded workspaces. A
            // category is untouched only while it still carries its seeded
            // default name, kind, default flag and active state; anything the
            // customer renamed, changed kind, archived or deleted stays alone.
            migrationBuilder.Sql("""
                UPDATE categories AS category
                SET display_name = 'Dining out',
                    normalized_name = 'dining out',
                    sort_order = 2,
                    updated_at = NOW()
                WHERE category.is_default
                  AND NOT category.is_system
                  AND NOT category.is_archived
                  AND category.kind = 'Expense'
                  AND category.display_name = 'Dining and takeaways'
                  AND category.normalized_name = 'dining and takeaways'
                  AND EXISTS (
                      SELECT 1
                      FROM customers AS customer
                      WHERE customer.id = category.customer_id
                        AND customer.categories_seeded_at IS NOT NULL)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM categories AS existing
                      WHERE existing.customer_id = category.customer_id
                        AND existing.normalized_name = 'dining out'
                        AND existing.id <> category.id);

                UPDATE categories AS category
                SET display_name = 'Education',
                    normalized_name = 'education',
                    sort_order = 8,
                    updated_at = NOW()
                WHERE category.is_default
                  AND NOT category.is_system
                  AND NOT category.is_archived
                  AND category.kind = 'Expense'
                  AND category.display_name = 'Education and school fees'
                  AND category.normalized_name = 'education and school fees'
                  AND EXISTS (
                      SELECT 1
                      FROM customers AS customer
                      WHERE customer.id = category.customer_id
                        AND customer.categories_seeded_at IS NOT NULL)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM categories AS existing
                      WHERE existing.customer_id = category.customer_id
                        AND existing.normalized_name = 'education'
                        AND existing.id <> category.id);

                UPDATE categories AS category
                SET sort_order = legacy.sort_order,
                    updated_at = NOW()
                FROM (VALUES
                    ('Groceries', 'Expense', 1),
                    ('Transport', 'Expense', 3),
                    ('Utilities', 'Expense', 5),
                    ('Health', 'Expense', 6),
                    ('Shopping', 'Expense', 9),
                    ('Entertainment', 'Expense', 10),
                    ('Subscriptions', 'Expense', 11),
                    ('Travel', 'Expense', 12),
                    ('Fees and charges', 'Expense', 13),
                    ('Other expenses', 'Expense', 14),
                    ('Salary', 'Income', 15),
                    ('Other income', 'Income', 16),
                    ('Transfers', 'Transfer', 17),
                    ('Excluded', 'Excluded', 18)
                ) AS legacy(display_name, kind, sort_order)
                WHERE category.is_default
                  AND NOT category.is_system
                  AND NOT category.is_archived
                  AND category.display_name = legacy.display_name
                  AND category.normalized_name = lower(legacy.display_name)
                  AND category.kind = legacy.kind
                  AND category.sort_order <> legacy.sort_order
                  AND EXISTS (
                      SELECT 1
                      FROM customers AS customer
                      WHERE customer.id = category.customer_id
                        AND customer.categories_seeded_at IS NOT NULL);

                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system,
                    is_default, is_archived, archived_at, sort_order, created_at, updated_at
                )
                SELECT gen_random_uuid(), customer.id, 'Insurance', 'insurance', 'Expense', FALSE,
                       TRUE, FALSE, NULL, 7, NOW(), NOW()
                FROM customers AS customer
                WHERE customer.categories_seeded_at IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM categories AS category
                      WHERE category.customer_id = customer.id
                        AND category.normalized_name = 'insurance');

                DO $default_housing$
                DECLARE
                    customer_row RECORD;
                    housing_sources UUID[];
                    target_id UUID;
                    other_housing UUID[];
                    other_source UUID;
                    has_budget_change BOOLEAN;
                    budget_revision BIGINT;
                    source_has_membership BOOLEAN;
                    chosen_membership_source UUID;
                BEGIN
                    FOR customer_row IN
                        SELECT customer.id AS customer_id
                        FROM customers AS customer
                        WHERE customer.categories_seeded_at IS NOT NULL
                          AND NOT EXISTS (
                              SELECT 1
                              FROM categories AS target
                              WHERE target.customer_id = customer.id
                                AND target.normalized_name = 'housing')
                          AND EXISTS (
                              SELECT 1
                              FROM categories AS source
                              WHERE source.customer_id = customer.id
                                AND source.is_default
                                AND NOT source.is_system
                                AND NOT source.is_archived
                                AND source.kind = 'Expense'
                                AND (
                                    (source.display_name = 'Housing and rent' AND source.normalized_name = 'housing and rent')
                                    OR (source.display_name = 'Home loan' AND source.normalized_name = 'home loan')
                                    OR (source.display_name = 'Levies' AND source.normalized_name = 'levies')
                                ))
                        ORDER BY customer.id
                    LOOP
                        SELECT array_agg(
                                   source.id
                                   ORDER BY CASE source.normalized_name
                                       WHEN 'housing and rent' THEN 1
                                       WHEN 'home loan' THEN 2
                                       ELSE 3
                                   END)
                        INTO housing_sources
                        FROM categories AS source
                        WHERE source.customer_id = customer_row.customer_id
                          AND source.is_default
                          AND NOT source.is_system
                          AND NOT source.is_archived
                          AND source.kind = 'Expense'
                          AND (
                              (source.display_name = 'Housing and rent' AND source.normalized_name = 'housing and rent')
                              OR (source.display_name = 'Home loan' AND source.normalized_name = 'home loan')
                              OR (source.display_name = 'Levies' AND source.normalized_name = 'levies')
                          );

                        target_id := housing_sources[1];
                        other_housing := array_remove(housing_sources, target_id);
                        has_budget_change := FALSE;
                        budget_revision := NULL;
                        source_has_membership := FALSE;
                        chosen_membership_source := NULL;

                        UPDATE categories
                        SET display_name = 'Housing',
                            normalized_name = 'housing',
                            sort_order = 4,
                            updated_at = NOW()
                        WHERE customer_id = customer_row.customer_id
                          AND id = target_id;

                        UPDATE transactions
                        SET category_id = target_id,
                            version = version + 1,
                            updated_at = NOW()
                        WHERE customer_id = customer_row.customer_id
                          AND category_id = ANY(other_housing);

                        UPDATE merchant_aliases
                        SET category_id = target_id,
                            updated_at = NOW()
                        WHERE customer_id = customer_row.customer_id
                          AND category_id = ANY(other_housing);

                        UPDATE import_review_rows
                        SET suggested_category_id = CASE
                                WHEN suggested_category_id = ANY(other_housing) THEN target_id
                                ELSE suggested_category_id
                            END,
                            selected_category_id = CASE
                                WHEN selected_category_id = ANY(other_housing) THEN target_id
                                ELSE selected_category_id
                            END,
                            updated_at = NOW()
                        WHERE customer_id = customer_row.customer_id
                          AND (suggested_category_id = ANY(other_housing)
                               OR selected_category_id = ANY(other_housing));

                        FOREACH other_source IN ARRAY other_housing LOOP
                            IF EXISTS (
                                SELECT 1
                                FROM category_budget_plans AS plan
                                WHERE plan.customer_id = customer_row.customer_id
                                  AND plan.category_id = other_source)
                            THEN
                                IF NOT has_budget_change THEN
                                    INSERT INTO budget_plan_state (customer_id, revision)
                                    VALUES (customer_row.customer_id, 1)
                                    ON CONFLICT (customer_id)
                                    DO UPDATE SET revision = budget_plan_state.revision + 1
                                    RETURNING revision INTO budget_revision;
                                    has_budget_change := TRUE;
                                END IF;

                                IF EXISTS (
                                    SELECT 1
                                    FROM category_budget_plans AS plan
                                    WHERE plan.customer_id = customer_row.customer_id
                                      AND plan.category_id = target_id)
                                THEN
                                    UPDATE category_budget_plans AS target_plan
                                    SET planned_amount = target_plan.planned_amount + source_plan.planned_amount,
                                        changed_revision = budget_revision
                                    FROM category_budget_plans AS source_plan
                                    WHERE target_plan.customer_id = customer_row.customer_id
                                      AND target_plan.category_id = target_id
                                      AND source_plan.customer_id = customer_row.customer_id
                                      AND source_plan.category_id = other_source;

                                    DELETE FROM category_budget_plans
                                    WHERE customer_id = customer_row.customer_id
                                      AND category_id = other_source;
                                ELSE
                                    UPDATE category_budget_plans
                                    SET category_id = target_id,
                                        changed_revision = budget_revision
                                    WHERE customer_id = customer_row.customer_id
                                      AND category_id = other_source;
                                END IF;
                            END IF;
                        END LOOP;

                        IF EXISTS (
                            SELECT 1
                            FROM category_group_memberships AS membership
                            WHERE membership.customer_id = customer_row.customer_id
                              AND membership.category_id = ANY(other_housing))
                        THEN
                            source_has_membership := TRUE;
                        END IF;

                        IF NOT EXISTS (
                            SELECT 1
                            FROM category_group_memberships AS membership
                            WHERE membership.customer_id = customer_row.customer_id
                              AND membership.category_id = target_id)
                           AND source_has_membership
                        THEN
                            SELECT membership.category_id
                            INTO chosen_membership_source
                            FROM category_group_memberships AS membership
                            WHERE membership.customer_id = customer_row.customer_id
                              AND membership.category_id = ANY(other_housing)
                            ORDER BY array_position(housing_sources, membership.category_id)
                            LIMIT 1;

                            UPDATE category_group_memberships
                            SET category_id = target_id,
                                updated_at = NOW()
                            WHERE customer_id = customer_row.customer_id
                              AND category_id = chosen_membership_source;
                        END IF;

                        DELETE FROM category_group_memberships
                        WHERE customer_id = customer_row.customer_id
                          AND category_id = ANY(other_housing);

                        IF source_has_membership THEN
                            INSERT INTO category_group_state (customer_id, revision, updated_at)
                            VALUES (customer_row.customer_id, 1, NOW())
                            ON CONFLICT (customer_id)
                            DO UPDATE SET revision = category_group_state.revision + 1,
                                          updated_at = NOW();
                        END IF;

                        DELETE FROM categories
                        WHERE customer_id = customer_row.customer_id
                          AND id = ANY(other_housing);
                    END LOOP;
                END
                $default_housing$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("default category backfill migrations do not support destructive reversal");
    }
}
