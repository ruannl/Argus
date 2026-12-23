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

    private static readonly HashSet<string> _genericMerchantTokens = new(StringComparer.Ordinal)
    {
        "account", "atm", "bank", "card", "cash", "credit", "debit", "eft",
        "fee", "fees", "for", "from", "instalment", "instalments", "into",
        "merchant", "mobile", "online", "order", "payment", "pos", "purchase",
        "ref", "reference", "retail", "scheduled", "service", "services",
        "shop", "statement", "store", "the", "transfer", "via", "with",
    };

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
        string[] keys = descriptions
            .Select(description => MerchantKey.FromDescription(description))
            .Where(key => key is not null)
            .Select(key => key!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (keys.Length > 0)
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
                    on new { transaction.CustomerId, Id = transaction.CategoryId } equals new { category.CustomerId, category.Id }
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
            await LoadSimilarCategoriesAsync(context, customerId, descriptions, history, aliases, cancellationToken);

        return new SuggestionData(history, aliases, similarCategories);
    }

    private static async Task<IReadOnlyDictionary<string, SimilarCategoryRule>> LoadSimilarCategoriesAsync(
        ArgusDbContext context,
        Guid customerId,
        IReadOnlyList<string> descriptions,
        IReadOnlyDictionary<string, HistoryRule> history,
        IReadOnlyList<AliasRule> aliases,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, SimilarCategoryRule>(StringComparer.Ordinal);
        string[] primaryTokens = descriptions
            .Where(description => !HasDirectCategoryEvidence(description, history, aliases))
            .Select(description => MerchantKey.PrimaryToken(description))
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
            string primaryToken = PrimaryTokenFromMerchantKey(row.MerchantKey);
            if (!IsUsableFamilyToken(primaryToken))
            {
                continue;
            }
            if (!merchants.TryGetValue(row.MerchantKey, out HistoricalMerchant? merchant))
            {
                merchant = new HistoricalMerchant(row.MerchantKey, primaryToken);
                merchants[row.MerchantKey] = merchant;
            }
            merchant.Categories[row.CategoryId] = (row.CategoryName, row.Count);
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
                                                  IReadOnlyList<AliasRule> aliases)
    {
        string? key = MerchantKey.FromDescription(description);
        if (key is not null &&
            history.TryGetValue(key, out HistoryRule? rule) &&
            rule.CategoryId is not null)
        {
            return true;
        }

        return aliases.Any(alias =>
            alias.CategoryId is not null && TagSuggestions.Matches(description, alias.Tokens));
    }

    private static string PrimaryTokenFromMerchantKey(string merchantKey)
    {
        int separator = merchantKey.IndexOf(' ');
        return separator < 0 ? merchantKey : merchantKey[..separator];
    }

    private static bool IsUsableFamilyToken(string? token) =>
        token is not null &&
        token.Length >= MinimumFamilyTokenLength &&
        !_genericMerchantTokens.Contains(token);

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
