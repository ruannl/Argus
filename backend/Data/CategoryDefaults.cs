using argus.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>
/// The one source of default category names, default and suggested expense
/// groups, and the seed mechanics shared by offline seeding and request-time
/// lazy initialization. The caller owns the transaction and, for request
/// paths, the already-admitted customer lock.
/// </summary>
public static class CategoryDefaults
{
    public static readonly (string Name, string Kind, bool IsSystem, int SortOrder)[] All =
    [
        ("Uncategorised", "Uncategorised", true, 0),
        ("Rent / bond repayment", "Expense", false, 1),
        ("Rates and taxes", "Expense", false, 2),
        ("Levies", "Expense", false, 3),
        ("Utilities", "Expense", false, 4),
        ("Home maintenance", "Expense", false, 5),
        ("Fuel", "Expense", false, 6),
        ("Public transport and rides", "Expense", false, 7),
        ("Vehicle maintenance", "Expense", false, 8),
        ("Parking and tolls", "Expense", false, 9),
        ("Medical aid", "Expense", false, 10),
        ("Medical insurance", "Expense", false, 11),
        ("Medical expenses", "Expense", false, 12),
        ("Short-term insurance", "Expense", false, 13),
        ("Life and funeral cover", "Expense", false, 14),
        ("Groceries", "Expense", false, 15),
        ("Dining out", "Expense", false, 16),
        ("Clothing", "Expense", false, 17),
        ("Personal care", "Expense", false, 18),
        ("Household goods", "Expense", false, 19),
        ("Education", "Expense", false, 20),
        ("Entertainment", "Expense", false, 21),
        ("Subscriptions", "Expense", false, 22),
        ("Travel", "Expense", false, 23),
        ("Gifts and donations", "Expense", false, 24),
        ("Bank fees and charges", "Expense", false, 25),
        ("Other expenses", "Expense", false, 26),
        ("Salary", "Income", false, 27),
        ("Other income", "Income", false, 28),
        ("Transfers", "Transfer", false, 29),
        ("Excluded", "Excluded", false, 30),
    ];

    /// <summary>
    /// Seeded as the one worked example of an expense group. Every member is
    /// an active default Expense category in <see cref="All"/>.
    /// </summary>
    public static readonly (string GroupName, string[] CategoryNames)[] DefaultGroups =
    [
        ("Housing",
         [
             "Rent / bond repayment",
             "Rates and taxes",
             "Levies",
             "Utilities",
             "Home maintenance",
         ]),
    ];

    /// <summary>
    /// Optional groups a customer can add from Settings. Each category belongs
    /// to at most one group, so these partition the remaining Expense defaults
    /// without overlapping the default Housing example.
    /// </summary>
    public static readonly (string GroupName, string[] CategoryNames)[] SuggestedGroups =
    [
        ("Transport",
         [
             "Fuel",
             "Public transport and rides",
             "Vehicle maintenance",
             "Parking and tolls",
         ]),
        ("Health",
         [
             "Medical aid",
             "Medical insurance",
             "Medical expenses",
         ]),
        ("Insurance",
         [
             "Short-term insurance",
             "Life and funeral cover",
         ]),
        ("Everyday",
         [
             "Groceries",
             "Dining out",
             "Clothing",
             "Personal care",
             "Household goods",
             "Education",
             "Entertainment",
             "Subscriptions",
             "Travel",
             "Gifts and donations",
         ]),
        ("Admin",
         [
             "Bank fees and charges",
             "Other expenses",
         ]),
    ];

    /// <summary>
    /// Seeds the system bucket, the 30 default categories, and the default
    /// Housing expense group exactly once per customer. When
    /// <paramref name="customerLocked"/> is false this method takes the
    /// customer row lock itself; request scopes enter with the exclusive lock
    /// already held.
    /// </summary>
    public static async Task EnsureSeededAsync(ArgusDbContext context,
                                               Guid customerId,
                                               bool customerLocked,
                                               CancellationToken cancellationToken = default)
    {
        if (!customerLocked)
        {
            List<Guid> locked = await context.Database.SqlQuery<Guid>($"""
                SELECT id FROM customers WHERE id = {customerId} FOR UPDATE
                """).ToListAsync(cancellationToken);
            if (locked.Count == 0)
            {
                return;
            }
        }

        Customer? customer = await context.Customers.SingleOrDefaultAsync(item => item.Id == customerId, cancellationToken);
        if (customer is null || customer.CategoriesSeededAt is not null)
        {
            return;
        }

        foreach ((string name, string kind, bool isSystem, int sortOrder) in All)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system,
                    is_default, is_archived, archived_at, sort_order, created_at, updated_at
                )
                VALUES (
                    {Guid.NewGuid()}, {customerId}, {name}, {name.ToLowerInvariant()}, {kind}, {isSystem},
                    TRUE, FALSE, NULL, {sortOrder}, NOW(), NOW()
                )
                ON CONFLICT (customer_id, normalized_name) DO NOTHING
                """, cancellationToken);
        }

        bool groupCreated = false;
        foreach ((string groupName, string[] categoryNames) in DefaultGroups)
        {
            Guid groupId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ({groupId}, {customerId}, {groupName}, {groupName.ToLowerInvariant()}, NOW(), NOW())
                ON CONFLICT (customer_id, normalized_name) DO NOTHING
                """, cancellationToken);

            int inserted = await context.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM category_groups
                WHERE customer_id = {customerId} AND id = {groupId}
                """).SingleAsync(cancellationToken);
            if (inserted == 0)
            {
                continue;
            }

            groupCreated = true;
            foreach (string categoryName in categoryNames)
            {
                string normalizedName = categoryName.ToLowerInvariant();
                await context.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO category_group_memberships (
                        customer_id, category_id, category_kind, group_id, updated_at
                    )
                    SELECT {customerId}, category.id, 'Expense', {groupId}, NOW()
                    FROM categories AS category
                    WHERE category.customer_id = {customerId}
                      AND category.normalized_name = {normalizedName}
                      AND category.kind = 'Expense'
                      AND category.is_default
                      AND NOT category.is_archived
                    ON CONFLICT (customer_id, category_id) DO NOTHING
                    """, cancellationToken);
            }
        }

        if (groupCreated)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ({customerId}, 1, NOW())
                ON CONFLICT (customer_id) DO UPDATE
                    SET revision = category_group_state.revision + 1, updated_at = NOW()
                """, cancellationToken);
        }

        customer.CategoriesSeededAt = DateTime.UtcNow;
        customer.UpdatedAt = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
    }
}
