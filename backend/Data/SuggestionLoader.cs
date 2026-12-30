using System.Text.Json;
using System.Text.RegularExpressions;
using argus.Server.Finance;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>
/// Loads suggestion inputs for a customer: the tags and categories they chose
/// for the same generic merchant key, their explicit alias rules, plus a
/// bounded category fallback from the customer's confirmed history for the same
/// merchant family. Read-only and bounded by the supplied descriptions and the
/// alias limit.
/// </summary>
public static class SuggestionLoader
{
    private const int MaxSimilarHistoryRows = 5_000;
    private const int MinimumFamilyTokenLength = 4;

    public static async Task<SuggestionData> LoadAsync(ArgusDbContext context,
                                                       Guid customerId,
                                                       IReadOnlyCollection<string> normalizedDescriptions,
                                                       CancellationToken cancellationToken)
    {
        var tagCounts = new Dictionary<string, Dictionary<Guid, int>>(StringComparer.Ordinal);
        var categoryCounts = new Dictionary<string, Dictionary<Guid, (string Name, int Count)>>(StringComparer.Ordinal);
        var totalCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        string[] descriptions = normalizedDescriptions
            .Where(description => !string.IsNullOrWhiteSpace(description))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        IReadOnlySet<string> excludedTokens = await LoadExcludedTokensAsync(context, customerId, cancellationToken);
        string[] keys = descriptions
            .Select(description => MerchantKey.FromDescription(description, excludedTokens))
            .Where(key => key is not null)
            .Select(key => key!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (keys.Length > 0)
        {
            if (excludedTokens.Count == 0)
            {
                await LoadExactHistoryAsync(context, customerId, keys, totalCounts, tagCounts, categoryCounts, cancellationToken);
            }
            else
            {
                await LoadFilteredExactHistoryAsync(context, customerId, keys, excludedTokens, totalCounts, tagCounts, categoryCounts, cancellationToken);
            }
        }

        var history = new Dictionary<string, HistoryRule>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            var tags = tagCounts.TryGetValue(key, out Dictionary<Guid, int>? counts)
                ? new Dictionary<Guid, int>(counts)
                : new Dictionary<Guid, int>();
            Guid? category = null;
            int categoryCount = 0;
            if (categoryCounts.TryGetValue(key, out Dictionary<Guid, (string Name, int Count)>? categories) &&
                categories.Count > 0)
            {
                KeyValuePair<Guid, (string Name, int Count)> top = categories
                    .OrderByDescending(entry => entry.Value.Count)
                    .ThenBy(entry => entry.Value.Name, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Key)
                    .First();
                category = top.Key;
                categoryCount = top.Value.Count;
            }
            history[key] = new HistoryRule(
                tags,
                category,
                categoryCount,
                totalCounts.GetValueOrDefault(key));
        }

        List<AliasRule> aliases = await LoadAliasesAsync(context, customerId, cancellationToken);
        IReadOnlyDictionary<string, SimilarCategoryRule> similarCategories =
            await LoadSimilarCategoriesAsync(context, customerId, descriptions, history, aliases, excludedTokens, cancellationToken);

        return new SuggestionData(history, aliases, similarCategories, excludedTokens);
    }

    private static async Task<IReadOnlyDictionary<string, SimilarCategoryRule>> LoadSimilarCategoriesAsync(
        ArgusDbContext context,
        Guid customerId,
        IReadOnlyList<string> descriptions,
        IReadOnlyDictionary<string, HistoryRule> history,
        IReadOnlyList<AliasRule> aliases,
        IReadOnlySet<string> excludedTokens,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, SimilarCategoryRule>(StringComparer.Ordinal);
        string[] primaryTokens = descriptions
            .Where(description => !HasDirectCategoryEvidence(description, history, aliases, excludedTokens))
            .Select(description => MerchantKey.PrimaryToken(description, excludedTokens))
            .Where(IsUsableFamilyToken)
            .Select(token => token!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (primaryTokens.Length == 0)
        {
            return result;
        }

        var rows = await (
            from transaction in context.Transactions.AsNoTracking()
            join category in context.Categories
                on new { transaction.CustomerId, Id = transaction.CategoryId } equals new { category.CustomerId, category.Id }
            where transaction.CustomerId == customerId &&
                  transaction.CategoryConfirmed &&
                  transaction.MerchantKey != null &&
                  category.Kind != "Uncategorised" &&
                  !category.IsArchived
            group transaction by new { transaction.MerchantKey, transaction.CategoryId, category.DisplayName } into grouped
            select new
            {
                MerchantKey = grouped.Key.MerchantKey!,
                CategoryId = grouped.Key.CategoryId,
                CategoryName = grouped.Key.DisplayName,
                Count = grouped.Count(),
            }).OrderByDescending(row => row.Count)
              .ThenBy(row => row.MerchantKey)
              .ThenBy(row => row.CategoryId)
              .Take(MaxSimilarHistoryRows)
              .ToListAsync(cancellationToken);

        var merchants = new Dictionary<string, HistoricalMerchant>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            string? effectiveKey = MerchantKey.FilterStoredKey(row.MerchantKey, excludedTokens);
            string? primaryToken = MerchantKey.FirstToken(effectiveKey);
            if (effectiveKey is null || !IsUsableFamilyToken(primaryToken))
            {
                continue;
            }
            if (!merchants.TryGetValue(effectiveKey, out HistoricalMerchant? merchant))
            {
                merchant = new HistoricalMerchant(effectiveKey, primaryToken!);
                merchants[effectiveKey] = merchant;
            }
            merchant.Categories[row.CategoryId] = merchant.Categories.TryGetValue(row.CategoryId, out (string Name, int Count) existing)
                ? (row.CategoryName, existing.Count + row.Count)
                : (row.CategoryName, row.Count);
            merchant.TotalCount += row.Count;
        }
        if (merchants.Count == 0)
        {
            return result;
        }

        var exactByToken = new Dictionary<string, List<HistoricalMerchant>>(StringComparer.Ordinal);
        var bySuffix = new Dictionary<string, List<HistoricalMerchant>>(StringComparer.Ordinal);
        foreach (HistoricalMerchant merchant in merchants.Values)
        {
            AddIndex(exactByToken, merchant.PrimaryToken, merchant);
            for (int start = 0; start <= merchant.PrimaryToken.Length - MinimumFamilyTokenLength; start++)
            {
                AddIndex(bySuffix, merchant.PrimaryToken[start..], merchant);
            }
        }

        foreach (string primaryToken in primaryTokens)
        {
            var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (bySuffix.TryGetValue(primaryToken, out List<HistoricalMerchant>? longerTokens))
            {
                foreach (HistoricalMerchant merchant in longerTokens)
                {
                    matchedKeys.Add(merchant.MerchantKey);
                }
            }
            for (int start = 0; start <= primaryToken.Length - MinimumFamilyTokenLength; start++)
            {
                if (exactByToken.TryGetValue(primaryToken[start..], out List<HistoricalMerchant>? shorterTokens))
                {
                    foreach (HistoricalMerchant merchant in shorterTokens)
                    {
                        matchedKeys.Add(merchant.MerchantKey);
                    }
                }
            }
            if (matchedKeys.Count == 0)
            {
                continue;
            }

            var categoryCounts = new Dictionary<Guid, (string Name, int Count)>();
            int totalCount = 0;
            foreach (string merchantKey in matchedKeys)
            {
                HistoricalMerchant merchant = merchants[merchantKey];
                totalCount += merchant.TotalCount;
                foreach (KeyValuePair<Guid, (string Name, int Count)> category in merchant.Categories)
                {
                    categoryCounts[category.Key] =
                        categoryCounts.TryGetValue(category.Key, out (string Name, int Count) existing)
                            ? (category.Value.Name, existing.Count + category.Value.Count)
                            : category.Value;
                }
            }
            if (categoryCounts.Count == 0)
            {
                continue;
            }

            KeyValuePair<Guid, (string Name, int Count)> top = categoryCounts
                .OrderByDescending(entry => entry.Value.Count)
                .ThenBy(entry => entry.Value.Name, StringComparer.Ordinal)
                .ThenBy(entry => entry.Key)
                .First();
            result[primaryToken] = new SimilarCategoryRule(top.Key, top.Value.Count, totalCount);
        }

        return result;
    }

    private static bool HasDirectCategoryEvidence(string description,
                                                  IReadOnlyDictionary<string, HistoryRule> history,
                                                  IReadOnlyList<AliasRule> aliases,
                                                  IReadOnlySet<string> excludedTokens)
    {
        string? key = MerchantKey.FromDescription(description, excludedTokens);
        if (key is not null &&
            history.TryGetValue(key, out HistoryRule? rule) &&
            rule.CategoryId is not null)
        {
            return true;
        }

        return aliases.Any(alias =>
            alias.CategoryId is not null && TagSuggestions.Matches(description, alias.Tokens));
    }

    private static bool IsUsableFamilyToken(string? token) =>
        token is not null &&
        token.Length >= MinimumFamilyTokenLength &&
        !MerchantKey.GenericTokens.Contains(token);

    private static void AddIndex(Dictionary<string, List<HistoricalMerchant>> index,
                                 string token,
                                 HistoricalMerchant merchant)
    {
        if (!index.TryGetValue(token, out List<HistoricalMerchant>? entries))
        {
            entries = [];
            index[token] = entries;
        }
        entries.Add(merchant);
    }

    private static async Task<IReadOnlySet<string>> LoadExcludedTokensAsync(ArgusDbContext context,
                                                                             Guid customerId,
                                                                             CancellationToken cancellationToken)
    {
        JsonDocument? document = await context.Customers
            .AsNoTracking()
            .Where(customer => customer.Id == customerId)
            .Select(customer => customer.SuggestionExclusions)
            .SingleOrDefaultAsync(cancellationToken);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (SuggestionExclusionRecord exclusion in FinanceStore.ParseSuggestionExclusions(document))
        {
            foreach (string token in Regex.Split(exclusion.NormalizedKeyword, "[^a-z0-9]+"))
            {
                if (token.Length > 1)
                {
                    tokens.Add(token);
                }
            }
        }

        return tokens;
    }

    private static async Task LoadExactHistoryAsync(ArgusDbContext context,
                                                    Guid customerId,
                                                    string[] keys,
                                                    Dictionary<string, int> totalCounts,
                                                    Dictionary<string, Dictionary<Guid, int>> tagCounts,
                                                    Dictionary<string, Dictionary<Guid, (string Name, int Count)>> categoryCounts,
                                                    CancellationToken cancellationToken)
    {
        var totalRows = await context.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.CustomerId == customerId &&
                                  transaction.MerchantKey != null &&
                                  keys.Contains(transaction.MerchantKey))
            .GroupBy(transaction => transaction.MerchantKey!)
            .Select(grouped => new
            {
                MerchantKey = grouped.Key,
                Count = grouped.Count(),
            }).ToListAsync(cancellationToken);
        foreach (var row in totalRows)
        {
            totalCounts[row.MerchantKey] = row.Count;
        }

        var tagRows = await (
            from transaction in context.Transactions
            join link in context.TransactionMerchantTags
                on new { transaction.CustomerId, Id = transaction.Id } equals new { link.CustomerId, Id = link.TransactionId }
            join tag in context.MerchantTags
                on new { link.CustomerId, Id = link.MerchantTagId } equals new { tag.CustomerId, tag.Id }
            where transaction.CustomerId == customerId &&
                  keys.Contains(transaction.MerchantKey!) &&
                  !tag.IsArchived
            group link by new { transaction.MerchantKey, link.MerchantTagId } into grouped
            select new
            {
                grouped.Key.MerchantKey,
                grouped.Key.MerchantTagId,
                Count = grouped.Count(),
            }).ToListAsync(cancellationToken);
        foreach (var row in tagRows)
        {
            string key = row.MerchantKey!;
            if (!tagCounts.TryGetValue(key, out Dictionary<Guid, int>? counts))
            {
                counts = [];
                tagCounts[key] = counts;
            }
            counts[row.MerchantTagId] = row.Count;
        }

        var categoryRows = await (
            from transaction in context.Transactions
            join category in context.Categories
                on new { transaction.CustomerId, Id = transaction.CategoryId } equals new { category.CustomerId, Id = category.Id }
            where transaction.CustomerId == customerId &&
                  keys.Contains(transaction.MerchantKey!) &&
                  transaction.CategoryConfirmed &&
                  category.Kind != "Uncategorised" &&
                  !category.IsArchived
            group transaction by new { transaction.MerchantKey, transaction.CategoryId, category.DisplayName } into grouped
            select new
            {
                grouped.Key.MerchantKey,
                grouped.Key.CategoryId,
                grouped.Key.DisplayName,
                Count = grouped.Count(),
            }).ToListAsync(cancellationToken);
        foreach (var row in categoryRows)
        {
            string key = row.MerchantKey!;
            if (!categoryCounts.TryGetValue(key, out Dictionary<Guid, (string Name, int Count)>? counts))
            {
                counts = [];
                categoryCounts[key] = counts;
            }
            counts[row.CategoryId] = (row.DisplayName, row.Count);
        }
    }

    private static async Task LoadFilteredExactHistoryAsync(ArgusDbContext context,
                                                            Guid customerId,
                                                            string[] keys,
                                                            IReadOnlySet<string> excludedTokens,
                                                            Dictionary<string, int> totalCounts,
                                                            Dictionary<string, Dictionary<Guid, int>> tagCounts,
                                                            Dictionary<string, Dictionary<Guid, (string Name, int Count)>> categoryCounts,
                                                            CancellationToken cancellationToken)
    {
        string excluded = string.Join('|', excludedTokens.Order(StringComparer.Ordinal));
        string delimitedKeys = string.Join('|', keys.Order(StringComparer.Ordinal));
        const string keyedCte = """
            WITH keyed AS (
                SELECT t.id,
                       t.category_id,
                       t.category_confirmed,
                       NULLIF((SELECT string_agg(token, ' ' ORDER BY ord)
                               FROM unnest(regexp_split_to_array(t.merchant_key, ' ')) WITH ORDINALITY AS parts(token, ord)
                               WHERE token <> ''
                                 AND NOT (token = ANY(string_to_array({1}, '|')))), '') AS effective_key
                FROM transactions t
                WHERE t.customer_id = {0} AND t.merchant_key IS NOT NULL
                  AND (
                      t.merchant_key = ANY(string_to_array({2}, '|'))
                      OR EXISTS (
                          SELECT 1
                          FROM unnest(string_to_array(t.merchant_key, ' ')) AS stored(token)
                          WHERE stored.token = ANY(string_to_array({1}, '|'))
                      )
                  )
            )
            """;

        List<MerchantCountRow> totalRows = await context.Database.SqlQueryRaw<MerchantCountRow>(
            keyedCte + """
            SELECT effective_key AS "MerchantKey", COUNT(*)::int AS "Count"
            FROM keyed
            WHERE effective_key = ANY(string_to_array({2}, '|'))
            GROUP BY effective_key
            """,
            customerId,
            excluded,
            delimitedKeys).ToListAsync(cancellationToken);
        foreach (MerchantCountRow row in totalRows)
        {
            if (row.MerchantKey is not null)
            {
                totalCounts[row.MerchantKey] = row.Count;
            }
        }

        List<TagCountRow> tagRows = await context.Database.SqlQueryRaw<TagCountRow>(
            keyedCte + """
            SELECT keyed.effective_key AS "MerchantKey",
                   link.merchant_tag_id AS "MerchantTagId",
                   COUNT(*)::int AS "Count"
            FROM keyed
            JOIN transaction_merchant_tags link
              ON link.customer_id = {0} AND link.transaction_id = keyed.id
            JOIN merchant_tags tag
              ON tag.customer_id = {0} AND tag.id = link.merchant_tag_id
            WHERE keyed.effective_key = ANY(string_to_array({2}, '|'))
              AND NOT tag.is_archived
            GROUP BY keyed.effective_key, link.merchant_tag_id
            """,
            customerId,
            excluded,
            delimitedKeys).ToListAsync(cancellationToken);
        foreach (TagCountRow row in tagRows)
        {
            if (row.MerchantKey is null)
            {
                continue;
            }
            if (!tagCounts.TryGetValue(row.MerchantKey, out Dictionary<Guid, int>? counts))
            {
                counts = [];
                tagCounts[row.MerchantKey] = counts;
            }
            counts[row.MerchantTagId] = row.Count;
        }

        List<CategoryCountRow> categoryRows = await context.Database.SqlQueryRaw<CategoryCountRow>(
            keyedCte + """
            SELECT keyed.effective_key AS "MerchantKey",
                   keyed.category_id AS "CategoryId",
                   category.display_name AS "CategoryName",
                   COUNT(*)::int AS "Count"
            FROM keyed
            JOIN categories category
              ON category.customer_id = {0} AND category.id = keyed.category_id
            WHERE keyed.effective_key = ANY(string_to_array({2}, '|'))
              AND keyed.category_confirmed
              AND category.kind <> 'Uncategorised'
              AND NOT category.is_archived
            GROUP BY keyed.effective_key, keyed.category_id, category.display_name
            """,
            customerId,
            excluded,
            delimitedKeys).ToListAsync(cancellationToken);
        foreach (CategoryCountRow row in categoryRows)
        {
            if (row.MerchantKey is null)
            {
                continue;
            }
            if (!categoryCounts.TryGetValue(row.MerchantKey, out Dictionary<Guid, (string Name, int Count)>? counts))
            {
                counts = [];
                categoryCounts[row.MerchantKey] = counts;
            }
            counts[row.CategoryId] = (row.CategoryName, row.Count);
        }
    }

    private sealed class MerchantCountRow
    {
        public string? MerchantKey { get; set; }
        public int Count { get; set; }
    }

    private sealed class TagCountRow
    {
        public string? MerchantKey { get; set; }
        public Guid MerchantTagId { get; set; }
        public int Count { get; set; }
    }

    private sealed class CategoryCountRow
    {
        public string? MerchantKey { get; set; }
        public Guid CategoryId { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    private static async Task<List<AliasRule>> LoadAliasesAsync(ArgusDbContext context,
                                                                Guid customerId,
                                                                CancellationToken cancellationToken)
    {
        var aliases = await (
            from alias in context.MerchantAliases.AsNoTracking()
            join tag in context.MerchantTags
                on new { alias.CustomerId, Id = alias.MerchantTagId } equals new { tag.CustomerId, tag.Id }
            join category in context.Categories
                on new { alias.CustomerId, Id = alias.CategoryId } equals new { category.CustomerId, Id = (Guid?)category.Id } into categories
            from category in categories.DefaultIfEmpty()
            where alias.CustomerId == customerId && !tag.IsArchived
            orderby alias.NormalizedAlias, alias.Id
            select new
            {
                alias.Id,
                alias.NormalizedAlias,
                alias.MerchantTagId,
                CategoryId = category == null || category.IsArchived ? null : alias.CategoryId,
            })
            .Take(FinanceStore.MaxMerchantAliases)
            .ToListAsync(cancellationToken);

        return aliases.Select(alias => new AliasRule(
            alias.Id,
            alias.NormalizedAlias.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            alias.MerchantTagId,
            alias.CategoryId)).ToList();
    }

    private sealed class HistoricalMerchant
    {
        public HistoricalMerchant(string merchantKey, string primaryToken)
        {
            MerchantKey = merchantKey;
            PrimaryToken = primaryToken;
        }

        public string MerchantKey { get; }
        public string PrimaryToken { get; }
        public Dictionary<Guid, (string Name, int Count)> Categories { get; } = [];
        public int TotalCount { get; set; }
    }
}
