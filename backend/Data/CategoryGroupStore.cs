using System.Globalization;
using argus.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

public sealed record CategoryGroupRecord(Guid Id, string DisplayName);

public sealed record CategoryGroupCategoryRecord(Guid Id, string DisplayName, bool IsArchived, Guid? GroupId);

public sealed record SuggestedGroupRecord(string DisplayName, bool AlreadyExists, IReadOnlyList<string> Categories);

public sealed record CategoryGroupSnapshot(string Revision,
                                           IReadOnlyList<CategoryGroupRecord> Groups,
                                           IReadOnlyList<CategoryGroupCategoryRecord> Categories,
                                           IReadOnlyList<SuggestedGroupRecord> SuggestedGroups);

public abstract record CategoryGroupOutcome
{
    public sealed record Success(CategoryGroupSnapshot Snapshot) : CategoryGroupOutcome;

    public sealed record InvalidRequest : CategoryGroupOutcome;

    public sealed record NotFound : CategoryGroupOutcome;

    public sealed record StaleRevision : CategoryGroupOutcome;

    public sealed record DuplicateName : CategoryGroupOutcome;

    public sealed record CategoryIneligible : CategoryGroupOutcome;
}

/// <summary>
/// Customer-scoped expense category group persistence. Names are owned display
/// data; a workspace-local revision serializes edits made from an older view.
/// Every write takes the existing bounded exclusive customer scope, compares the
/// presented revision under that lock, and returns the committed snapshot.
/// </summary>
public sealed class CategoryGroupStore(IDbContextFactory<ArgusDbContext> contextFactory)
{
    public async Task<CategoryGroupSnapshot> ListAsync(FinanceAuthority authority, CancellationToken cancellationToken = default)
    {
        await using var scope = await CustomerDbScope.OpenSharedAsync(contextFactory, authority, cancellationToken);
        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(scope.Context, authority.CustomerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return snapshot;
    }

    public async Task<CategoryGroupOutcome> CreateAsync(FinanceAuthority authority,
                                                        string? displayName,
                                                        string? expectedRevision,
                                                        CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!FinanceStore.TryNormalizeName(displayName, out string? name, out string? normalizedName) ||
            !TryParseRevision(expectedRevision, out long expected))
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(contextFactory, authority, cancellationToken);
        var context = scope.Context;
        if (await ReadRevisionAsync(context, customerId, cancellationToken) != expected)
        {
            return new CategoryGroupOutcome.StaleRevision();
        }
        if (await context.CategoryGroups.AnyAsync(
                group => group.CustomerId == customerId && group.NormalizedName == normalizedName,
                cancellationToken))
        {
            return new CategoryGroupOutcome.DuplicateName();
        }

        DateTime now = DateTime.UtcNow;
        context.CategoryGroups.Add(new CategoryGroup
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            DisplayName = name,
            NormalizedName = normalizedName,
            CreatedAt = now,
            UpdatedAt = now,
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (PersistenceErrors.IsUniqueViolation(exception))
        {
            return new CategoryGroupOutcome.DuplicateName();
        }

        await NextRevisionAsync(context, customerId, cancellationToken);
        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(context, customerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new CategoryGroupOutcome.Success(snapshot);
    }

    public async Task<CategoryGroupOutcome> RenameAsync(FinanceAuthority authority,
                                                        Guid groupId,
                                                        string? displayName,
                                                        string? expectedRevision,
                                                        CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!FinanceStore.TryNormalizeName(displayName, out string? name, out string? normalizedName) ||
            !TryParseRevision(expectedRevision, out long expected))
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(contextFactory, authority, cancellationToken);
        var context = scope.Context;
        CategoryGroup? group = await LockGroupAsync(context, customerId, groupId, cancellationToken);
        if (group is null)
        {
            return new CategoryGroupOutcome.NotFound();
        }
        if (await ReadRevisionAsync(context, customerId, cancellationToken) != expected)
        {
            return new CategoryGroupOutcome.StaleRevision();
        }

        if (string.Equals(group.DisplayName, name, StringComparison.Ordinal) &&
            string.Equals(group.NormalizedName, normalizedName, StringComparison.Ordinal))
        {
            CategoryGroupSnapshot unchanged = await ReadSnapshotAsync(context, customerId, cancellationToken);
            await scope.CommitAsync(cancellationToken);

            return new CategoryGroupOutcome.Success(unchanged);
        }

        bool duplicate = await context.CategoryGroups.AnyAsync(
            other => other.CustomerId == customerId &&
                     other.Id != groupId &&
                     other.NormalizedName == normalizedName,
            cancellationToken);
        if (duplicate)
        {
            return new CategoryGroupOutcome.DuplicateName();
        }

        // NormalizedName is part of the workspace-unique key, so EF refuses to
        // track it as a modified property. Apply the rename through one owned
        // statement while the group row lock is held.
        context.Entry(group).State = EntityState.Detached;
        try
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE category_groups
                SET display_name = {name}, normalized_name = {normalizedName}, updated_at = NOW()
                WHERE customer_id = {customerId} AND id = {groupId}
                """, cancellationToken);
        }
        catch (Exception exception) when (PersistenceErrors.IsUniqueViolation(exception))
        {
            return new CategoryGroupOutcome.DuplicateName();
        }

        await NextRevisionAsync(context, customerId, cancellationToken);
        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(context, customerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new CategoryGroupOutcome.Success(snapshot);
    }

    public async Task<CategoryGroupOutcome> DeleteAsync(FinanceAuthority authority,
                                                        Guid groupId,
                                                        string? expectedRevision,
                                                        CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!TryParseRevision(expectedRevision, out long expected))
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(contextFactory, authority, cancellationToken);
        var context = scope.Context;
        CategoryGroup? group = await LockGroupAsync(context, customerId, groupId, cancellationToken);
        if (group is null)
        {
            return new CategoryGroupOutcome.NotFound();
        }
        if (await ReadRevisionAsync(context, customerId, cancellationToken) != expected)
        {
            return new CategoryGroupOutcome.StaleRevision();
        }

        await context.CategoryGroupMemberships
            .Where(membership => membership.CustomerId == customerId && membership.GroupId == groupId)
            .ExecuteDeleteAsync(cancellationToken);
        context.CategoryGroups.Remove(group);
        await context.SaveChangesAsync(cancellationToken);
        await NextRevisionAsync(context, customerId, cancellationToken);
        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(context, customerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new CategoryGroupOutcome.Success(snapshot);
    }

    public async Task<CategoryGroupOutcome> SetMembershipAsync(FinanceAuthority authority,
                                                               Guid categoryId,
                                                               Guid? groupId,
                                                               string? expectedRevision,
                                                               CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!TryParseRevision(expectedRevision, out long expected))
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(contextFactory, authority, cancellationToken);
        var context = scope.Context;
        Category? category = await LockCategoryAsync(context, customerId, categoryId, cancellationToken);
        if (category is null)
        {
            return new CategoryGroupOutcome.NotFound();
        }
        if (!string.Equals(category.Kind, "Expense", StringComparison.Ordinal))
        {
            return new CategoryGroupOutcome.CategoryIneligible();
        }
        if (groupId is Guid targetGroupId &&
            !await context.CategoryGroups.AnyAsync(
                group => group.CustomerId == customerId && group.Id == targetGroupId,
                cancellationToken))
        {
            return new CategoryGroupOutcome.NotFound();
        }
        if (await ReadRevisionAsync(context, customerId, cancellationToken) != expected)
        {
            return new CategoryGroupOutcome.StaleRevision();
        }

        CategoryGroupMembership? membership = await context.CategoryGroupMemberships.SingleOrDefaultAsync(
            item => item.CustomerId == customerId && item.CategoryId == categoryId,
            cancellationToken);
        Guid? currentGroupId = membership?.GroupId;
        if (currentGroupId == groupId)
        {
            CategoryGroupSnapshot unchanged = await ReadSnapshotAsync(context, customerId, cancellationToken);
            await scope.CommitAsync(cancellationToken);

            return new CategoryGroupOutcome.Success(unchanged);
        }

        DateTime now = DateTime.UtcNow;
        if (groupId is null)
        {
            if (membership is not null)
            {
                context.CategoryGroupMemberships.Remove(membership);
                await context.SaveChangesAsync(cancellationToken);
            }
        }
        else if (membership is null)
        {
            context.CategoryGroupMemberships.Add(new CategoryGroupMembership
            {
                CustomerId = customerId,
                CategoryId = categoryId,
                CategoryKind = "Expense",
                GroupId = groupId.Value,
                UpdatedAt = now,
            });
            await context.SaveChangesAsync(cancellationToken);
        }
        else
        {
            membership.GroupId = groupId.Value;
            membership.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
        }

        await NextRevisionAsync(context, customerId, cancellationToken);
        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(context, customerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new CategoryGroupOutcome.Success(snapshot);
    }

    /// <summary>
    /// Applies one opt-in suggested expense group atomically when its name is
    /// still missing. Only active default Expense categories with matching
    /// names that are not already grouped are assigned; customized, archived
    /// or already-grouped categories and existing groups are left alone.
    /// </summary>
    public async Task<CategoryGroupOutcome> ApplySuggestedGroupAsync(FinanceAuthority authority,
                                                                     string? displayName,
                                                                     string? expectedRevision,
                                                                     CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!FinanceStore.TryNormalizeName(displayName, out _, out string? normalizedGroupName) ||
            !TryParseRevision(expectedRevision, out long expected))
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        (string GroupName, string[] CategoryNames)? match = null;
        foreach ((string groupName, string[] categoryNames) in CategoryDefaults.SuggestedGroups)
        {
            if (string.Equals(groupName.ToLowerInvariant(), normalizedGroupName, StringComparison.Ordinal))
            {
                match = (groupName, categoryNames);
                break;
            }
        }

        if (match is null)
        {
            return new CategoryGroupOutcome.InvalidRequest();
        }

        await using var scope = await CustomerDbScope.OpenExclusiveBoundedAsync(contextFactory, authority, cancellationToken);
        var context = scope.Context;
        if (await ReadRevisionAsync(context, customerId, cancellationToken) != expected)
        {
            return new CategoryGroupOutcome.StaleRevision();
        }

        List<CategoryGroup> existingGroups = await context.CategoryGroups
            .AsNoTracking()
            .Where(group => group.CustomerId == customerId)
            .ToListAsync(cancellationToken);
        if (existingGroups.Any(group => string.Equals(group.NormalizedName, normalizedGroupName, StringComparison.Ordinal)))
        {
            CategoryGroupSnapshot unchanged = await ReadSnapshotAsync(context, customerId, cancellationToken);
            await scope.CommitAsync(cancellationToken);

            return new CategoryGroupOutcome.Success(unchanged);
        }

        List<Category> categories = await context.Categories
            .AsNoTracking()
            .Where(category => category.CustomerId == customerId &&
                               category.Kind == "Expense" &&
                               category.IsDefault &&
                               !category.IsArchived)
            .ToListAsync(cancellationToken);
        HashSet<Guid> groupedCategoryIds = (await context.CategoryGroupMemberships
            .AsNoTracking()
            .Where(membership => membership.CustomerId == customerId)
            .Select(membership => membership.CategoryId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        DateTime now = DateTime.UtcNow;
        Guid groupId = Guid.NewGuid();
        context.CategoryGroups.Add(new CategoryGroup
        {
            Id = groupId,
            CustomerId = customerId,
            DisplayName = match.Value.GroupName,
            NormalizedName = normalizedGroupName,
            CreatedAt = now,
            UpdatedAt = now,
        });
        foreach (string categoryName in match.Value.CategoryNames)
        {
            string normalizedCategoryName = categoryName.ToLowerInvariant();
            Category? category = categories.FirstOrDefault(item =>
                item.CustomerId == customerId &&
                string.Equals(item.NormalizedName, normalizedCategoryName, StringComparison.Ordinal));
            if (category is null || groupedCategoryIds.Contains(category.Id))
            {
                continue;
            }

            context.CategoryGroupMemberships.Add(new CategoryGroupMembership
            {
                CustomerId = customerId,
                CategoryId = category.Id,
                CategoryKind = "Expense",
                GroupId = groupId,
                UpdatedAt = now,
            });
            groupedCategoryIds.Add(category.Id);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (PersistenceErrors.IsUniqueViolation(exception))
        {
            return new CategoryGroupOutcome.StaleRevision();
        }
        await NextRevisionAsync(context, customerId, cancellationToken);

        CategoryGroupSnapshot snapshot = await ReadSnapshotAsync(context, customerId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new CategoryGroupOutcome.Success(snapshot);
    }

    /// <summary>
    /// Advances the workspace grouping revision once for one committed change
    /// set. A first effective change creates revision one; the row is retained
    /// after every group is removed.
    /// </summary>
    internal static async Task<long> NextRevisionAsync(ArgusDbContext context,
                                                       Guid customerId,
                                                       CancellationToken cancellationToken)
    {
        List<long> revisions = await context.Database.SqlQuery<long>($"""
            INSERT INTO category_group_state (customer_id, revision, updated_at)
            VALUES ({customerId}, 1, NOW())
            ON CONFLICT (customer_id) DO UPDATE
                SET revision = category_group_state.revision + 1, updated_at = NOW()
            RETURNING revision
            """).ToListAsync(cancellationToken);

        return revisions.Single();
    }

    /// <summary>
    /// Removes any membership owned by this category and advances the grouping
    /// revision only when an association existed. The caller owns the exclusive
    /// customer scope and the surrounding transaction.
    /// </summary>
    internal static async Task<bool> RemoveMembershipAsync(ArgusDbContext context,
                                                           Guid customerId,
                                                           Guid categoryId,
                                                           CancellationToken cancellationToken)
    {
        int removed = await context.CategoryGroupMemberships
            .Where(membership => membership.CustomerId == customerId && membership.CategoryId == categoryId)
            .ExecuteDeleteAsync(cancellationToken);
        if (removed > 0)
        {
            await NextRevisionAsync(context, customerId, cancellationToken);

            return true;
        }

        return false;
    }

    internal static async Task<long> ReadRevisionAsync(ArgusDbContext context,
                                                       Guid customerId,
                                                       CancellationToken cancellationToken) =>
        await context.CategoryGroupStates
            .AsNoTracking()
            .Where(state => state.CustomerId == customerId)
            .Select(state => state.Revision)
            .SingleOrDefaultAsync(cancellationToken);

    internal static bool TryParseRevision(string? value, out long revision)
    {
        revision = 0;

        return value is not null &&
               value.Length is > 0 and <= 19 &&
               (value == "0" || value[0] != '0') &&
               value.All(character => character is >= '0' and <= '9') &&
               long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out revision) &&
               revision >= 0;
    }

    private static async Task<CategoryGroupSnapshot> ReadSnapshotAsync(ArgusDbContext context,
                                                                       Guid customerId,
                                                                       CancellationToken cancellationToken)
    {
        long revision = await ReadRevisionAsync(context, customerId, cancellationToken);
        List<CategoryGroup> groupRows = await context.CategoryGroups
            .AsNoTracking()
            .Where(group => group.CustomerId == customerId)
            .OrderBy(group => group.DisplayName)
            .ThenBy(group => group.Id)
            .ToListAsync(cancellationToken);
        List<CategoryGroupRecord> groups = groupRows
            .Select(group => new CategoryGroupRecord(group.Id, group.DisplayName))
            .ToList();
        HashSet<string> existingGroupNames = groupRows
            .Select(group => group.NormalizedName)
            .ToHashSet(StringComparer.Ordinal);
        List<Category> categories = await context.Categories
            .AsNoTracking()
            .Where(category => category.CustomerId == customerId && category.Kind == "Expense")
            .OrderBy(category => category.IsArchived)
            .ThenBy(category => category.SortOrder)
            .ThenBy(category => category.DisplayName)
            .ThenBy(category => category.Id)
            .ToListAsync(cancellationToken);
        Dictionary<Guid, Guid> memberships = await context.CategoryGroupMemberships
            .AsNoTracking()
            .Where(membership => membership.CustomerId == customerId)
            .ToDictionaryAsync(membership => membership.CategoryId, membership => membership.GroupId, cancellationToken);

        return new CategoryGroupSnapshot(
            revision.ToString(CultureInfo.InvariantCulture),
            groups,
            categories
                .Select(category => new CategoryGroupCategoryRecord(
                    category.Id,
                    category.DisplayName,
                    category.IsArchived,
                    memberships.TryGetValue(category.Id, out Guid groupId) ? groupId : null))
                .ToArray(),
            CategoryDefaults.SuggestedGroups
                .Select(suggestion => new SuggestedGroupRecord(
                    suggestion.GroupName,
                    existingGroupNames.Contains(suggestion.GroupName.ToLowerInvariant()),
                    suggestion.CategoryNames))
                .ToArray());
    }

    private static async Task<CategoryGroup?> LockGroupAsync(ArgusDbContext context,
                                                             Guid customerId,
                                                             Guid groupId,
                                                             CancellationToken cancellationToken)
    {
        List<Guid> ids = await context.Database.SqlQuery<Guid>($"""
            SELECT id FROM category_groups WHERE customer_id = {customerId} AND id = {groupId} FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return null;
        }

        return await context.CategoryGroups.SingleAsync(
            group => group.CustomerId == customerId && group.Id == groupId,
            cancellationToken);
    }

    private static async Task<Category?> LockCategoryAsync(ArgusDbContext context,
                                                           Guid customerId,
                                                           Guid categoryId,
                                                           CancellationToken cancellationToken)
    {
        List<Guid> ids = await context.Database.SqlQuery<Guid>($"""
            SELECT id FROM categories WHERE customer_id = {customerId} AND id = {categoryId} FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return null;
        }

        return await context.Categories.SingleAsync(
            category => category.CustomerId == customerId && category.Id == categoryId,
            cancellationToken);
    }
}
