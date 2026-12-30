namespace argus.Server.Finance;

public sealed record AliasRule(Guid Id, string[] Tokens, Guid TagId, Guid? CategoryId);

public sealed record HistoryRule(IReadOnlyDictionary<Guid, int> TagCounts,
                                 Guid? CategoryId,
                                 int CategoryCount,
                                 int TotalCount);

public sealed record SimilarCategoryRule(Guid CategoryId,
                                         int CategoryCount,
                                         int TotalCount);

public sealed record SuggestionEvidence(string Kind, int? UsedCount = null, int? TotalCount = null);

public static class SuggestionEvidenceKinds
{
    public const string Alias = "alias";
    public const string History = "history";
    public const string TagName = "tag_name";
    public const string TagNamePartial = "tag_name_partial";
}

public sealed record SuggestionData(IReadOnlyDictionary<string, HistoryRule> History,
                                    IReadOnlyList<AliasRule> Aliases,
                                    IReadOnlyDictionary<string, SimilarCategoryRule>? SimilarCategories = null,
                                    IReadOnlySet<string>? ExcludedTokens = null)
{
    public static SuggestionData Empty { get; } = new(
        new Dictionary<string, HistoryRule>(StringComparer.Ordinal),
        [],
        new Dictionary<string, SimilarCategoryRule>(StringComparer.Ordinal));
}

public sealed record SuggestionResult(Guid[] TagIds,
                                      Guid? CategoryId,
                                      IReadOnlyDictionary<Guid, SuggestionEvidence> TagEvidence,
                                      SuggestionEvidence? CategoryEvidence);

/// <summary>
/// Combines explicit user aliases, the user's own historical choices, and the
/// token fallback. Aliases win over history; history wins over token matching.
/// Suggestions are advisory; callers cap the returned list for a bounded response.
/// </summary>
public static class MerchantSuggestions
{
    public const int MaxSuggestions = 20;

    public static SuggestionResult Build(string normalizedDescription,
                                         IReadOnlyList<(Guid Id, string[] Tokens)> activeTags,
                                         SuggestionData data)
    {
        var ordered = new List<Guid>();
        var evidence = new Dictionary<Guid, SuggestionEvidence>();
        Guid? categoryId = null;
        SuggestionEvidence? categoryEvidence = null;

        void AddTag(Guid id, SuggestionEvidence reason)
        {
            if (evidence.TryAdd(id, reason))
            {
                ordered.Add(id);
            }
        }

        foreach (AliasRule alias in data.Aliases)
        {
            if (!TagSuggestions.Matches(normalizedDescription, alias.Tokens))
            {
                continue;
            }

            AddTag(alias.TagId, new SuggestionEvidence(SuggestionEvidenceKinds.Alias));
            if (categoryId is null && alias.CategoryId is Guid aliasCategory)
            {
                categoryId = aliasCategory;
                categoryEvidence = new SuggestionEvidence(SuggestionEvidenceKinds.Alias);
            }
        }

        string? key = MerchantKey.FromDescription(normalizedDescription, data.ExcludedTokens);
        if (key is not null && data.History.TryGetValue(key, out HistoryRule? history))
        {
            Dictionary<Guid, int> order = activeTags
                .Select((tag, index) => (tag.Id, index))
                .ToDictionary(entry => entry.Id, entry => entry.index);
            foreach (Guid tagId in history.TagCounts
                         .OrderByDescending(entry => entry.Value)
                         .ThenBy(entry => order.GetValueOrDefault(entry.Key, int.MaxValue))
                         .ThenBy(entry => entry.Key)
                         .Select(entry => entry.Key))
            {
                int used = history.TagCounts[tagId];
                AddTag(tagId, new SuggestionEvidence(
                    SuggestionEvidenceKinds.History,
                    used,
                    history.TotalCount));
            }
            if (categoryId is null && history.CategoryId is Guid historicalCategory)
            {
                categoryId = historicalCategory;
                categoryEvidence = new SuggestionEvidence(
                    SuggestionEvidenceKinds.History,
                    history.CategoryCount,
                    history.TotalCount);
            }
        }

        // Exact merchant-key history wins. When it has no category, use the
        // customer's confirmed category history for the same merchant family
        // (for example Woolworths branches or Spar/SuperSpar variants).
        if (categoryId is null &&
            MerchantKey.PrimaryToken(normalizedDescription, data.ExcludedTokens) is string primaryToken &&
            data.SimilarCategories is not null &&
            data.SimilarCategories.TryGetValue(primaryToken, out SimilarCategoryRule? similarCategory))
        {
            categoryId = similarCategory.CategoryId;
            categoryEvidence = new SuggestionEvidence(
                SuggestionEvidenceKinds.History,
                similarCategory.CategoryCount,
                similarCategory.TotalCount);
        }

        foreach ((Guid tagId, bool exact) in TagSuggestions.MatchWithQuality(normalizedDescription, activeTags))
        {
            AddTag(tagId, new SuggestionEvidence(
                exact ? SuggestionEvidenceKinds.TagName : SuggestionEvidenceKinds.TagNamePartial));
        }

        return new SuggestionResult(ordered.ToArray(), categoryId, evidence, categoryEvidence);
    }
}
