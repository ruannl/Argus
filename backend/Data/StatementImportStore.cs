using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using argus.Server.Data.Entities;
using argus.Server.Finance;
using argus.Server.Imports;
using argus.Server.OperationalHealth;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.Data;

public sealed record ImportAccountRecord(Guid Id,
                                         string DisplayName,
                                         string Currency,
                                         bool IsArchived,
                                         long ImportVersion);

public sealed record ImportNearCandidateRecord(string CandidateId,
                                               string Source,
                                               string? ImportId,
                                               string TransactionDate,
                                               string Amount,
                                               string Description,
                                               double Similarity,
                                               string[] Reasons,
                                               bool ExistingDescriptionUnavailable = false,
                                               bool ExistingDescriptionReplaceable = false);

public sealed record ImportReviewRowRecord(Guid RowId,
                                           int SourceLine,
                                           int? SourcePage,
                                           int SourceRowNumber,
                                           Dictionary<string, string?> RawValues,
                                           DateOnly? TransactionDate,
                                           string Description,
                                           string NormalizedDescription,
                                           long? AmountCents,
                                           string[] ValidationCodes,
                                           string[] Warnings,
                                           string? SourceIdNamespace,
                                           string? SourceIdValue,
                                           string DuplicateState,
                                           string[] DuplicateReasons,
                                           Guid[] MatchingTransactionIds,
                                           Guid[] MatchingImportIds,
                                           ImportNearCandidateRecord[] NearCandidates,
                                           int NearCandidateTotal,
                                           string? WithinFileGroup,
                                           string WithinFileState,
                                           bool Skip,
                                           bool Override,
                                           bool KeepWithoutDescription,
                                           Guid[] SuggestedTagIds,
                                           Guid[] SelectedTagIds,
                                           Guid? SuggestedCategoryId,
                                           Guid? SelectedCategoryId,
                                           bool CategoryDecided,
                                           IReadOnlyDictionary<Guid, SuggestionEvidence>? SuggestedTagEvidence = null,
                                           SuggestionEvidence? SuggestedCategoryEvidence = null,
                                           Guid? ReplaceTransactionId = null,
                                           ReconciliationState? Reconciliation = null)
{
    /// <summary>
    /// Returns the customer-entered description for an affected PDF row, or
    /// null while the row still carries only its extracted fallback text.
    /// </summary>
    [JsonIgnore]
    public string? EnteredDescription
    {
        get
        {
            if (!Warnings.Contains(argus.Server.Imports.ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal))
            {
                return null;
            }
            string source = RawValues.TryGetValue("description", out string? value) && value is not null
                ? value
                : string.Empty;
            if (string.Equals(source, "No description", StringComparison.Ordinal) &&
                NormalizedDescription.Length == 0)
            {
                return null;
            }
            (string sourceDisplay, string sourceNormalized, _, _) = StatementText.NormalizeDescription(source);
            if (string.Equals(Description, sourceDisplay, StringComparison.Ordinal) &&
                string.Equals(NormalizedDescription, sourceNormalized, StringComparison.Ordinal))
            {
                return null;
            }

            return Description;
        }
    }

    [JsonIgnore]
    public bool HasAmbiguousDescriptionMatch =>
        DuplicateReasons.Contains(StatementImportStore.AmbiguousDescriptionMatch, StringComparer.Ordinal);

    [JsonIgnore]
    public bool AmbiguousMatchPending =>
        !Skip &&
        !Override &&
        ReplaceTransactionId is null &&
        HasAmbiguousDescriptionMatch;
}

public sealed record ImportReviewSummaryRecord(Guid Id,
                                               Guid FinancialAccountId,
                                               string SourceKind,
                                               string? SourceFilename,
                                               DateOnly? StartDate,
                                               DateOnly? EndDate,
                                               int Version,
                                               string Status,
                                               DateTime ExpiresAt,
                                               long AccountImportVersion,
                                               string StatementFingerprint,
                                               string SummaryHash,
                                               int TotalRows,
                                               int ImportedCount,
                                               int SuppressedCount,
                                               int SkippedCount,
                                               int InvalidUnskippedCount,
                                               int DescriptionDecisionCount,
                                               int AmbiguousMatchPendingCount,
                                               int WithinFilePendingCount,
                                               int PossibleDuplicateCount,
                                               int ExactOverrideCount,
                                               int CategorisedCount,
                                               bool StatementOverride,
                                               int StatementOverrideCount,
                                               long PayloadBytes,
                                               DateTime CreatedAt,
                                               DateTime UpdatedAt,
                                               ReconciliationCounts? Reconciliation = null,
                                               bool NeedsRefresh = false);

public sealed record ImportReviewPage(IReadOnlyList<ImportReviewRowRecord> Rows,
                                      int Total,
                                      int Page,
                                      int PageSize);

public sealed record ImportReviewDetail(ImportReviewSummaryRecord Summary, ImportReviewPage Page);

public sealed record ImportOpenReviewSummary(Guid Id,
                                             Guid FinancialAccountId,
                                             string SourceKind,
                                             DateOnly? StartDate,
                                             DateOnly? EndDate,
                                             int Version,
                                             DateTime ExpiresAt,
                                             int TotalRows,
                                             int ImportedCount,
                                             int SuppressedCount,
                                             int SkippedCount,
                                             DateTime CreatedAt);

public sealed record ImportStatementSummary(Guid Id,
                                            Guid FinancialAccountId,
                                            string SourceType,
                                            string StatementLabel,
                                            string? SourceFilename,
                                            DateOnly StartDate,
                                            DateOnly EndDate,
                                            int TotalRows,
                                            int ImportedCount,
                                            int SuppressedCount,
                                            int SkippedCount,
                                            int PossibleDuplicateCount,
                                            int ExactOverrideCount,
                                            int StatementOverrideCount,
                                            bool IsHidden,
                                            int Version,
                                            long LiveHiddenCount,
                                            DateTime CreatedAt,
                                            DateTime UpdatedAt,
                                            ReconciliationCounts? Reconciliation = null,
                                            int ActiveDecisions = 0);

public sealed record ImportPreviousStatement(Guid Id,
                                             string SourceType,
                                             DateOnly StartDate,
                                             DateOnly EndDate,
                                             string? SourceFilename,
                                             DateTime CreatedAt);

public sealed record ImportTagRecord(Guid Id, string DisplayName);

public sealed record ImportStatementRowRecord(Guid Id,
                                              int SourceRowNumber,
                                              int? SourcePage,
                                              DateOnly TransactionDate,
                                              string Description,
                                              long AmountCents,
                                              bool IsHiddenByUser,
                                              bool EffectiveHidden,
                                              IReadOnlyList<ImportTagRecord> Tags);

public sealed record ImportStatementDetail(ImportStatementSummary Summary,
                                           IReadOnlyList<ImportStatementRowRecord> Rows,
                                           int Page,
                                           int PageSize,
                                           long ExpectedTransactionCount,
                                           ActiveEvidence[]? Evidence = null,
                                           int EvidencePage = 1);

public sealed record ImportHistoryPage(IReadOnlyList<ImportStatementSummary> Items, string? NextCursor);

public sealed record ImportDeleteResult(bool Deleted, long DeletedTransactionCount);

public sealed record ImportCommitResult(ImportStatementSummary Summary, bool Replayed);

public sealed record ImportAbandonResult(bool Committed, ImportCommitResult? Commit);

public sealed record ImportDecision(Guid RowId,
                                    bool? Skip,
                                    bool? Override,
                                    string? WithinFileState,
                                    string? WithinFileGroup,
                                    string? WithinFileAction,
                                    Guid[]? SelectedTagIds,
                                    Guid? SelectedCategoryId,
                                    bool HasSelectedCategory,
                                    bool ResetCategoryToSuggestion,
                                    bool? KeepWithoutDescription = null,
                                    string? Description = null,
                                    bool? ReplaceExistingDescription = null,
                                    Guid? ReplaceTransactionId = null,
                                    string? ReconciliationAction = null,
                                    Guid? MatchTarget = null);

public sealed class ImportStoreException(string error) : Exception(error)
{
    public string Error { get; } = error;
}

public sealed class StatementRepeatException(IReadOnlyList<Guid> existingImportIds)
    : Exception(ImportErrorCodes.StatementRepeat)
{
    public IReadOnlyList<Guid> ExistingImportIds { get; } = existingImportIds;
}

public static class ImportErrorCodes
{
    public const string NotFound = "not_found";
    public const string InvalidRequest = "invalid_request";
    public const string ProcessingLimit = "processing_limit";
    public const string ReviewExpired = "review_expired";
    public const string ReviewStale = "review_stale";
    public const string VersionConflict = "version_conflict";
    public const string StatementRepeat = "statement_repeat";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string AccountArchived = "account_archived";
    public const string IdentityConflict = "identity_conflict";
    public const string TagUnavailable = "tag_unavailable";
    public const string CategoryUnavailable = "category_unavailable";
    public const string NoIncludedRows = "no_included_rows";
    public const string InvalidRows = "invalid_rows";
    public const string DuplicateDecisionRequired = "duplicate_decision_required";
    public const string DescriptionDecisionRequired = "description_decision_required";
    public const string ImportDeleted = "import_deleted";
}

/// <summary>
/// Durable, customer-scoped statement import authority: reviews, duplicate
/// snapshots, receipts, history, and the statement lifecycle. Every query is
/// scoped by <c>customer_id</c>; financial source text never enters a log.
/// </summary>
public sealed partial class StatementImportStore
{
    private static readonly JsonSerializerOptions _storageJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const int ReviewRowInsertBatchSize = 2_000;
    private const int TransactionInsertBatchSize = 2_000;
    private const int TagLinkInsertBatchSize = 5_000;

    public const string AmbiguousDescriptionMatch = "ambiguous_description_match";

    private const string StatementSummarySql = """
        SELECT s.id AS "Id",
               s.financial_account_id AS "FinancialAccountId",
               s.source_type AS "SourceType",
               s.statement_label AS "StatementLabel",
               s.source_filename AS "SourceFilename",
               s.start_date AS "StartDate",
               s.end_date AS "EndDate",
               s.total_rows AS "TotalRows",
               s.imported_count AS "ImportedCount",
               s.suppressed_count AS "SuppressedCount",
               s.skipped_count AS "SkippedCount",
               s.possible_duplicate_count AS "PossibleDuplicateCount",
               s.exact_override_count AS "ExactOverrideCount",
               s.statement_override_count AS "StatementOverrideCount",
               s.reconciliation_counts::text AS "ReconciliationCounts",
               (SELECT COUNT(*) FROM statement_reconciliations d WHERE d.customer_id = s.customer_id AND d.supporting_import_id = s.id) AS "ActiveDecisions",
               s.is_hidden AS "IsHidden",
               s.version AS "Version",
               COALESCE((
                   SELECT COUNT(*) FROM transactions t
                   WHERE t.customer_id = s.customer_id AND t.statement_import_id = s.id
                     AND (s.is_hidden OR t.is_hidden_by_user)
               ), 0) AS "LiveHiddenCount",
               s.created_at AS "CreatedAt",
               s.updated_at AS "UpdatedAt"
        FROM statement_imports s
        WHERE s.customer_id = {0} AND s.id = {1}
        """;

    private const string HistorySql = """
        SELECT s.id AS "Id",
               s.financial_account_id AS "FinancialAccountId",
               s.source_type AS "SourceType",
               s.statement_label AS "StatementLabel",
               s.source_filename AS "SourceFilename",
               s.start_date AS "StartDate",
               s.end_date AS "EndDate",
               s.total_rows AS "TotalRows",
               s.imported_count AS "ImportedCount",
               s.suppressed_count AS "SuppressedCount",
               s.skipped_count AS "SkippedCount",
               s.possible_duplicate_count AS "PossibleDuplicateCount",
               s.exact_override_count AS "ExactOverrideCount",
               s.statement_override_count AS "StatementOverrideCount",
               s.reconciliation_counts::text AS "ReconciliationCounts",
               (SELECT COUNT(*) FROM statement_reconciliations d WHERE d.customer_id = s.customer_id AND d.supporting_import_id = s.id) AS "ActiveDecisions",
               s.is_hidden AS "IsHidden",
               s.version AS "Version",
               COALESCE(h.live_hidden_count, 0) AS "LiveHiddenCount",
               s.created_at AS "CreatedAt",
               s.updated_at AS "UpdatedAt"
        FROM statement_imports s
        LEFT JOIN LATERAL (
            SELECT COUNT(*) FILTER (WHERE s.is_hidden OR t.is_hidden_by_user) AS live_hidden_count
            FROM transactions t
            WHERE t.customer_id = s.customer_id AND t.statement_import_id = s.id
        ) h ON TRUE
        WHERE s.customer_id = {0}
          AND (CAST({1} AS uuid) IS NULL OR s.financial_account_id = CAST({1} AS uuid))
          AND ({2} = 'all'
               OR ({2} = 'hidden' AND (s.is_hidden OR COALESCE(h.live_hidden_count, 0) > 0))
               OR ({2} = 'visible' AND NOT s.is_hidden AND COALESCE(h.live_hidden_count, 0) = 0))
          AND (CAST({3} AS timestamptz) IS NULL OR (s.created_at, s.id) < (CAST({3} AS timestamptz), CAST({4} AS uuid)))
        ORDER BY s.created_at DESC, s.id DESC
        LIMIT {5}
        """;

    private readonly IImportFaultInjector _faults;
    private readonly IImportReviewReadObserver _readObserver;
    private readonly IDbContextFactory<ArgusDbContext> _contextFactory;

    public StatementImportStore(IImportFaultInjector faults,
                                IDbContextFactory<ArgusDbContext> contextFactory,
                                IImportReviewReadObserver readObserver)
    {
        _faults = faults;
        _contextFactory = contextFactory;
        _readObserver = readObserver;
    }

    public async Task<ImportAccountRecord?> GetAccountAsync(FinanceAuthority authority, Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var account = await GetAccountAsync(scope.Context, authority.CustomerId, accountId, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return account;
    }

    public async Task<ImportReviewDetail> CreateReviewAsync(FinanceAuthority authority,
                                                            Guid accountId,
                                                            StatementSourceKind sourceKind,
                                                            ParserConfig config,
                                                            DateOnly startDate,
                                                            DateOnly endDate,
                                                            ParsedStatement parsed,
                                                            string? sourceFilename = null,
                                                            CancellationToken cancellationToken = default,
                                                            CorrectionSource? correction = null)
    {
        Guid customerId = authority.CustomerId;
        if (parsed.Rows.Count == 0)
        {
            throw new ImportStoreException(ImportErrorCodes.NoIncludedRows);
        }
        if (parsed.Rows.Count > ImportLimits.MaxDataRows)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }

        long estimatedPayloadBytes = EstimatePayload(parsed, config);
        var reviewId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var expiresAt = now.AddHours(ImportLimits.ReviewLifetimeHours);

        await using var scope = await CustomerDbScope.OpenExclusiveAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        await LockQuotaAsync(context, customerId, cancellationToken);
        long usedPayloadBytes = await EnforceQuotaAsync(context, customerId, estimatedPayloadBytes, cancellationToken);

        var account = await LockAccountAsync(context, customerId, accountId, cancellationToken);
        if (account.IsArchived)
        {
            throw new ImportStoreException(ImportErrorCodes.AccountArchived);
        }
        if (!string.Equals(account.Currency, "ZAR", StringComparison.Ordinal))
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }

        await CategoryDefaults.EnsureSeededAsync(context, customerId, customerLocked: true, cancellationToken);

        var snapshot = await ComputeDuplicateSnapshotAsync(context, customerId, accountId, parsed.SourceType, parsed.Rows, null, cancellationToken);
        var rows = snapshot.Rows.Select(WithReviewDefaults).ToArray();
        string statementFingerprint = StatementIdentity.ComputeStatementFingerprint(parsed.Rows, startDate, endDate);
        await BindDecisionsAsync(context, customerId, accountId, parsed, startDate, endDate, statementFingerprint, correction, rows, cancellationToken);
        long payloadBytes = EstimatePayload(parsed, config, rows);
        if (usedPayloadBytes + payloadBytes > ImportLimits.MaxOpenReviewPayloadBytes)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }
        var counts = CountRows(rows);
        string summaryHash = ComputeSummaryHash(reviewId, 1, rows, counts, statementOverride: false);

        await InsertReviewAsync(
            context,
            reviewId,
            customerId,
            accountId,
            parsed.SourceType,
            sourceFilename,
            config,
            startDate,
            endDate,
            now,
            expiresAt,
            account.ImportVersion,
            statementFingerprint,
            summaryHash,
            counts,
            payloadBytes,
            rows,
            cancellationToken);

        await scope.CommitAsync(cancellationToken);

        var summary = new ImportReviewSummaryRecord(
            reviewId,
            accountId,
            parsed.SourceType,
            sourceFilename,
            startDate,
            endDate,
            1,
            "Prepared",
            expiresAt,
            account.ImportVersion,
            statementFingerprint,
            summaryHash,
            counts.TotalRows,
            counts.Imported,
            counts.Suppressed,
            counts.Skipped,
            rows.Count(row => row.ValidationCodes.Length > 0 && !row.Skip),
            CountDescriptionDecisions(rows),
            CountAmbiguousMatches(rows),
            rows.Count(row => row.WithinFileState == "pending" && !row.Skip),
            counts.PossibleDuplicates,
            0,
            CountCategorised(rows),
            false,
            0,
            payloadBytes,
            now,
            now,
            Counts(rows));
        ImportReviewRowRecord[] ordered = rows
            .OrderBy(row => row.TransactionDate is null ? 1 : 0)
            .ThenBy(row => row.TransactionDate)
            .ThenBy(row => row.SourceRowNumber)
            .ThenBy(row => row.RowId)
            .ToArray();
        var page = new ImportReviewPage(ordered.Take(ImportLimits.DefaultPageSize).ToArray(), ordered.Length, 1, ImportLimits.DefaultPageSize);

        return new ImportReviewDetail(summary, page);
    }

    public async Task<IReadOnlyList<ImportOpenReviewSummary>> ListOpenReviewsAsync(FinanceAuthority authority, CancellationToken cancellationToken = default)
    {
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;
        Guid customerId = authority.CustomerId;
        List<ImportReview> reviews = await context.ImportReviews
            .FromSqlInterpolated($"""
                SELECT * FROM import_reviews
                WHERE customer_id = {customerId} AND status = 'Prepared' AND expires_at > NOW()
                ORDER BY created_at DESC, id DESC
                LIMIT 50
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var items = reviews
            .Select(review => new ImportOpenReviewSummary(
                review.Id,
                review.FinancialAccountId,
                review.SourceKind,
                review.StartDate,
                review.EndDate,
                review.Version,
                review.ExpiresAt,
                review.TotalRows,
                review.ImportedCount,
                review.SuppressedCount,
                review.SkippedCount,
                review.CreatedAt))
            .ToList();
        await scope.CommitAsync(cancellationToken);

        return items;
    }

    public async Task<ImportReviewDetail> GetReviewAsync(FinanceAuthority authority,
                                                         Guid reviewId,
                                                         int page,
                                                         int pageSize,
                                                         string sortDirection = "asc",
                                                         bool possibleDuplicatesOnly = false,
                                                         bool untaggedOnly = false,
                                                         bool repeatsInFileOnly = false,
                                                         bool excludePossibleDuplicates = false,
                                                         string? description = null,
                                                         CancellationToken cancellationToken = default,
                                                         bool pendingOnly = false,
                                                         bool excludeComparison = false)
    {
        Guid customerId = authority.CustomerId;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, ImportLimits.MaxPageSize);
        string? normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? null
            : StatementText.NormalizeDescription(description).Normalized;

        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;
        // Hold one shared review-header lock across the header, page and count
        // projections. Writers and cleanup take FOR UPDATE on the same row;
        // this read cannot mix a header from one version with rows from another.
        await LockReviewHeaderSharedAsync(context, customerId, reviewId, cancellationToken);
        var summary = await ReadReviewHeaderAsync(context, customerId, reviewId, false, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (summary.Status == "Expired" || summary.ExpiresAt <= DateTime.UtcNow)
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewExpired);
        }
        if (summary.Status != "Prepared")
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        await _readObserver.AfterHeaderBeforeRowsAsync(reviewId, cancellationToken);

        bool descending = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var rows = await ReadReviewRowsAsync(context, reviewId, page, pageSize, descending, possibleDuplicatesOnly, untaggedOnly, repeatsInFileOnly, excludePossibleDuplicates, normalizedDescription, cancellationToken, pendingOnly, excludeComparison);
        int total = await CountReviewRowsAsync(context, reviewId, possibleDuplicatesOnly, untaggedOnly, repeatsInFileOnly, excludePossibleDuplicates, normalizedDescription, cancellationToken, pendingOnly, excludeComparison);
        if (summary.Reconciliation == null ||
            !await context.FinancialAccounts.AnyAsync(a => a.CustomerId == customerId && a.Id == summary.FinancialAccountId && a.ImportVersion == summary.AccountImportVersion, cancellationToken))
        {
            // Keep the review reachable for refresh, but never return old target
            // identifiers or descriptions after ownership could have changed.
            summary = summary with { NeedsRefresh = true };
            rows = rows.Select(r => r with
            {
                DuplicateState = "none",
                DuplicateReasons = [],
                MatchingTransactionIds = [],
                MatchingImportIds = [],
                NearCandidates = [],
                NearCandidateTotal = 0,
                ReplaceTransactionId = null,
                Reconciliation = null,
            }).ToArray();
        }
        await scope.CommitAsync(cancellationToken);

        return new ImportReviewDetail(summary, new ImportReviewPage(rows, total, page, pageSize));
    }

    public async Task<ImportReviewSummaryRecord> PatchReviewAsync(FinanceAuthority authority,
                                                                  Guid reviewId,
                                                                  int expectedVersion,
                                                                  IReadOnlyList<ImportDecision> decisions,
                                                                  bool? statementOverride,
                                                                  CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (decisions.Count > ImportLimits.MaxReviewDecisionsPerRequest)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }
        if (decisions.Select(decision => decision.RowId).Distinct().Count() != decisions.Count)
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }

        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        var accountId = await ReviewAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (accountId is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        await LockQuotaAsync(context, customerId, cancellationToken);
        ImportAccountRecord locked = await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);
        var summary = await ReadReviewHeaderAsync(context, customerId, reviewId, true, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        EnsureEditable(summary, expectedVersion);
        if (summary.Reconciliation == null || locked.ImportVersion != summary.AccountImportVersion)
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);

        if (IsCategoryOnlyPatch(decisions, statementOverride))
        {
            var categoryOnly = await PatchCategoryOnlyAsync(context, customerId, reviewId, summary, decisions, cancellationToken);
            await scope.CommitAsync(cancellationToken);
            return categoryOnly;
        }

        var rows = (await ReadReviewRowsAsync(context, reviewId, 1, int.MaxValue, descending: false, possibleDuplicatesOnly: false, untaggedOnly: false, repeatsInFileOnly: false, excludePossibleDuplicates: false, description: null, cancellationToken: cancellationToken)).ToList();
        var byId = rows.ToDictionary(row => row.RowId);
        ValidateActions(decisions, byId);
        foreach (var decision in decisions)
        {
            if (!byId.TryGetValue(decision.RowId, out var row))
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }

            if (decision.WithinFileAction is not null)
            {
                if (decision.WithinFileGroup is null ||
                    decision.WithinFileAction is not ("keep_all" or "skip_all") ||
                    decision.HasSelectedCategory ||
                    decision.ResetCategoryToSuggestion ||
                    decision.Description is not null ||
                    decision.ReplaceExistingDescription is not null ||
                    decision.ReplaceTransactionId is not null)
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                string state = decision.WithinFileAction == "keep_all" ? "keep" : "skip";
                bool skip = decision.WithinFileAction == "skip_all";
                var groupRows = byId.Values.Where(row => row.WithinFileGroup == decision.WithinFileGroup).ToList();
                if (groupRows.Count == 0)
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                await SetWithinFileGroupAsync(context, reviewId, decision.WithinFileGroup, state, skip, cancellationToken);
                foreach (var groupRow in groupRows)
                {
                    byId[groupRow.RowId] = groupRow with
                    {
                        WithinFileState = state,
                        Skip = skip,
                        Override = skip ? false : groupRow.Override,
                        Reconciliation = ApplyAction(groupRow, decision, skip),
                    };
                }
                continue;
            }

            bool skipValue = decision.ReconciliationAction != null ? decision.ReconciliationAction is "skip" or "acknowledge_exact" : decision.Skip ?? row.Skip;
            bool overrideValue = decision.Override ?? row.Override;
            bool keepWithoutDescriptionValue = decision.KeepWithoutDescription ?? row.KeepWithoutDescription;
            string descriptionValue = row.Description;
            string normalizedDescriptionValue = row.NormalizedDescription;
            if (decision.Description is not null)
            {
                if (!row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal))
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                if (decision.Description.Trim().Length == 0)
                {
                    string source = row.RawValues.TryGetValue("description", out string? sourceDescription) &&
                                    sourceDescription is not null
                        ? sourceDescription
                        : string.Empty;
                    (string fallbackDisplay, string fallbackNormalized, _, bool fallbackTooLong) = StatementText.NormalizeDescription(source);
                    if (fallbackTooLong)
                    {
                        throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                    }
                    descriptionValue = fallbackDisplay;
                    normalizedDescriptionValue = fallbackNormalized;
                }
                else
                {
                    (string enteredDisplay, string enteredNormalized, _, bool tooLong) = StatementText.NormalizeDescription(decision.Description);
                    if (tooLong)
                    {
                        throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                    }
                    descriptionValue = enteredDisplay;
                    normalizedDescriptionValue = enteredNormalized;
                }
                var candidateRow = row with
                {
                    Description = descriptionValue,
                    NormalizedDescription = normalizedDescriptionValue,
                };
                if (candidateRow.EnteredDescription is not null)
                {
                    keepWithoutDescriptionValue = false;
                }
            }

            Guid? replaceTransactionIdValue = row.ReplaceTransactionId;
            if (decision.ReplaceExistingDescription == true)
            {
                if (decision.Description is not null ||
                    decision.ReplaceTransactionId is not Guid requestedReplaceId ||
                    decision.Skip == true ||
                    decision.Override == true ||
                    !await IsValidReplacementTargetAsync(
                        context,
                        customerId,
                        accountId.Value,
                        summary.SourceKind,
                        row,
                        requestedReplaceId,
                        cancellationToken))
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                replaceTransactionIdValue = requestedReplaceId;
                skipValue = false;
                overrideValue = false;
            }
            else if (decision.ReplaceExistingDescription == false ||
                     (decision.Description is not null && row.ReplaceTransactionId is not null))
            {
                replaceTransactionIdValue = null;
            }
            if (overrideValue && row.DuplicateState is not ("suppressed" or "suppressed_within_file") && !row.HasAmbiguousDescriptionMatch)
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }

            string withinFileState = row.WithinFileState;
            if (decision.WithinFileState is not null)
            {
                if (row.WithinFileGroup is null || decision.WithinFileState is not ("keep" or "skip"))
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                withinFileState = decision.WithinFileState;
                skipValue = decision.WithinFileState == "skip";
            }
            if (skipValue && overrideValue)
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }
            if (skipValue || overrideValue)
            {
                if (decision.ReplaceExistingDescription == true)
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                replaceTransactionIdValue = null;
            }

            var selectedTagIds = decision.SelectedTagIds is null ? row.SelectedTagIds : decision.SelectedTagIds.Distinct().ToArray();
            if (selectedTagIds.Length > 100)
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }
            var newlySelected = selectedTagIds.Except(row.SelectedTagIds).ToArray();
            if (newlySelected.Length > 0 && !await TagsAvailableAsync(context, customerId, newlySelected, cancellationToken))
            {
                throw new ImportStoreException(ImportErrorCodes.TagUnavailable);
            }

            Guid? selectedCategoryId = row.SelectedCategoryId;
            bool categoryDecided = row.CategoryDecided;
            if (decision.ResetCategoryToSuggestion)
            {
                if (decision.HasSelectedCategory)
                {
                    throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
                }
                selectedCategoryId = row.SuggestedCategoryId;
                categoryDecided = false;
            }
            else if (decision.HasSelectedCategory)
            {
                if (decision.SelectedCategoryId is Guid categoryId &&
                    !await CategorySelectableAsync(context, customerId, categoryId, cancellationToken))
                {
                    throw new ImportStoreException(ImportErrorCodes.CategoryUnavailable);
                }
                selectedCategoryId = decision.SelectedCategoryId;
                categoryDecided = true;
            }

            await UpdateRowDecisionsAsync(
                context,
                row.RowId,
                descriptionValue,
                normalizedDescriptionValue,
                skipValue,
                overrideValue,
                replaceTransactionIdValue,
                keepWithoutDescriptionValue,
                withinFileState,
                selectedTagIds,
                selectedCategoryId,
                categoryDecided,
                cancellationToken);

            byId[row.RowId] = row with
            {
                Description = descriptionValue,
                NormalizedDescription = normalizedDescriptionValue,
                Reconciliation = ApplyAction(row, decision, skipValue),
                Skip = skipValue,
                Override = overrideValue,
                ReplaceTransactionId = replaceTransactionIdValue,
                KeepWithoutDescription = keepWithoutDescriptionValue,
                WithinFileState = withinFileState,
                SelectedTagIds = selectedTagIds,
                SelectedCategoryId = selectedCategoryId,
                CategoryDecided = categoryDecided,
            };
        }

        var decidedRows = byId.Values.OrderBy(row => row.SourceRowNumber).ThenBy(row => row.RowId).ToArray();
        var decisionMap = decidedRows.ToDictionary(row => row.RowId, Allocation);
        var snapshot = await ComputeDuplicateSnapshotAsync(context, customerId, accountId.Value, summary.SourceKind, decidedRows.Select(ToParsedRow).ToArray(), decisionMap, cancellationToken);
        var freshById = snapshot.Rows.ToDictionary(row => row.RowId);
        var updatedRows = new List<ImportReviewRowRecord>(decidedRows.Length);
        foreach (var oldRow in decidedRows)
        {
            var fresh = freshById[oldRow.RowId];
            ImportReviewRowRecord merged;
            if (oldRow.Skip)
            {
                merged = oldRow with
                {
                    WithinFileState = oldRow.WithinFileGroup is null ? "none" : "skip",
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    ReplaceTransactionId = null,
                };
            }
            else if (oldRow.Override)
            {
                // An overridden row is deliberately excluded from occurrence
                // matching; retain its classification and let it take a fresh slot.
                merged = oldRow with
                {
                    WithinFileState = fresh.WithinFileGroup is null
                        ? "none"
                        : fresh.WithinFileState == "pending" ? "pending" : oldRow.WithinFileState,
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    ReplaceTransactionId = null,
                };
            }
            else if (oldRow.ReplaceTransactionId is not null)
            {
                string withinState = fresh.WithinFileGroup is null ? "none" : oldRow.WithinFileGroup == fresh.WithinFileGroup && oldRow.WithinFileState is "keep" or "skip" ? oldRow.WithinFileState : fresh.WithinFileState;
                merged = fresh with
                {
                    Skip = false,
                    Override = false,
                    ReplaceTransactionId = oldRow.ReplaceTransactionId,
                    KeepWithoutDescription = oldRow.KeepWithoutDescription,
                    SelectedTagIds = oldRow.SelectedTagIds,
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    SelectedCategoryId = oldRow.SelectedCategoryId,
                    CategoryDecided = oldRow.CategoryDecided,
                    WithinFileState = withinState,
                };
            }
            else
            {
                string withinState = fresh.WithinFileGroup is null ? "none" : oldRow.WithinFileGroup == fresh.WithinFileGroup && oldRow.WithinFileState is "keep" or "skip" ? oldRow.WithinFileState : fresh.WithinFileState;
                merged = fresh with
                {
                    Skip = false,
                    Override = false,
                    ReplaceTransactionId = null,
                    KeepWithoutDescription = oldRow.KeepWithoutDescription,
                    SelectedTagIds = oldRow.SelectedTagIds,
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    SelectedCategoryId = oldRow.SelectedCategoryId,
                    CategoryDecided = oldRow.CategoryDecided,
                    WithinFileState = withinState,
                };
            }
            updatedRows.Add(merged);
        }
        ResolveGraph(updatedRows, byId, freshById, false);
        foreach (ImportReviewRowRecord merged in updatedRows) await UpdateDuplicateSnapshotAsync(context, merged, cancellationToken);

        bool overrideFlag = statementOverride ?? summary.StatementOverride;
        int oldRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(rows, _storageJson));
        int newRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(updatedRows, _storageJson));
        long payloadBytes = Math.Max(0, summary.PayloadBytes + newRowsJson - oldRowsJson);
        var (openReviews, usedPayload) = await QuotaUsageExcludingAsync(context, customerId, reviewId, cancellationToken);
        if (openReviews >= ImportLimits.MaxOpenReviewsPerCustomer || usedPayload + payloadBytes > ImportLimits.MaxOpenReviewPayloadBytes)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }
        var counts = CountRows(updatedRows);
        int version = summary.Version + 1;
        string hash = ComputeSummaryHash(reviewId, version, updatedRows, counts, overrideFlag);
        await UpdateReviewSummaryAsync(context, reviewId, version, counts, hash, overrideFlag, payloadBytes, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return summary with
        {
            Version = version,
            SummaryHash = hash,
            TotalRows = counts.TotalRows,
            ImportedCount = counts.Imported,
            SuppressedCount = counts.Suppressed,
            SkippedCount = counts.Skipped,
            InvalidUnskippedCount = updatedRows.Count(row => row.ValidationCodes.Length > 0 && !row.Skip),
            DescriptionDecisionCount = CountDescriptionDecisions(updatedRows),
            AmbiguousMatchPendingCount = CountAmbiguousMatches(updatedRows),
            WithinFilePendingCount = updatedRows.Count(row => row.WithinFileState == "pending" && !row.Skip),
            PossibleDuplicateCount = counts.PossibleDuplicates,
            ExactOverrideCount = counts.ExactOverrides,
            CategorisedCount = CountCategorised(updatedRows),
            Reconciliation = Counts(updatedRows),
            StatementOverride = overrideFlag,
            StatementOverrideCount = overrideFlag ? 1 : 0,
            PayloadBytes = payloadBytes,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static bool IsCategoryOnlyPatch(IReadOnlyList<ImportDecision> decisions, bool? statementOverride)
    {
        if (statementOverride is not null || decisions.Count == 0)
        {
            return false;
        }
        foreach (ImportDecision decision in decisions)
        {
            if (decision.ReconciliationAction != null || decision.MatchTarget != null ||
                decision.Skip is not null ||
                decision.Override is not null ||
                decision.KeepWithoutDescription is not null ||
                decision.Description is not null ||
                decision.ReplaceExistingDescription is not null ||
                decision.ReplaceTransactionId is not null ||
                decision.WithinFileState is not null ||
                decision.WithinFileGroup is not null ||
                decision.WithinFileAction is not null ||
                decision.SelectedTagIds is not null)
            {
                return false;
            }
            if (decision.HasSelectedCategory == decision.ResetCategoryToSuggestion)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Isolated category-only lane. It reads the full review to keep the
    /// existing counts and digest format, but writes only the explicitly named
    /// rows' selected category and provenance. Stored suggestions, duplicate
    /// state, inclusion, tags and the statement override are never rewritten.
    /// </summary>
    private static async Task<ImportReviewSummaryRecord> PatchCategoryOnlyAsync(ArgusDbContext context,
                                                                                Guid customerId,
                                                                                Guid reviewId,
                                                                                ImportReviewSummaryRecord summary,
                                                                                IReadOnlyList<ImportDecision> decisions,
                                                                                CancellationToken cancellationToken)
    {
        var rows = (await ReadReviewRowsAsync(context, reviewId, 1, int.MaxValue, descending: false, possibleDuplicatesOnly: false, untaggedOnly: false, repeatsInFileOnly: false, excludePossibleDuplicates: false, description: null, cancellationToken: cancellationToken)).ToList();
        var byId = rows.ToDictionary(row => row.RowId);
        foreach (ImportDecision decision in decisions)
        {
            if (!byId.ContainsKey(decision.RowId))
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }
        }

        Guid[] categoryIds = decisions
            .Where(decision => decision.HasSelectedCategory && decision.SelectedCategoryId is not null)
            .Select(decision => decision.SelectedCategoryId!.Value)
            .Distinct()
            .ToArray();
        if (categoryIds.Length > 0 &&
            !await CategoriesSelectableAsync(context, customerId, categoryIds, cancellationToken))
        {
            throw new ImportStoreException(ImportErrorCodes.CategoryUnavailable);
        }

        var updatedById = rows.ToDictionary(row => row.RowId, row => row);
        var targets = new List<(Guid RowId, Guid? SelectedCategoryId, bool CategoryDecided)>(decisions.Count);
        foreach (ImportDecision decision in decisions)
        {
            ImportReviewRowRecord row = byId[decision.RowId];
            Guid? selectedCategoryId;
            bool categoryDecided;
            if (decision.ResetCategoryToSuggestion)
            {
                // Restore is advisory: copy the stored suggestion without
                // recomputing it or turning it into a deliberate assignment.
                selectedCategoryId = row.SuggestedCategoryId;
                categoryDecided = false;
            }
            else
            {
                selectedCategoryId = decision.SelectedCategoryId;
                categoryDecided = true;
            }

            updatedById[row.RowId] = row with
            {
                SelectedCategoryId = selectedCategoryId,
                CategoryDecided = categoryDecided,
            };
            targets.Add((row.RowId, selectedCategoryId, categoryDecided));
        }

        var updatedRows = rows.Select(row => updatedById[row.RowId]).ToArray();
        var counts = CountRows(updatedRows);
        int version = summary.Version + 1;
        string hash = ComputeSummaryHash(reviewId, version, updatedRows, counts, summary.StatementOverride);
        int oldRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(rows, _storageJson));
        int newRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(updatedRows, _storageJson));
        long payloadBytes = Math.Max(0, summary.PayloadBytes + newRowsJson - oldRowsJson);
        var (openReviews, usedPayload) = await QuotaUsageExcludingAsync(context, customerId, reviewId, cancellationToken);
        if (openReviews >= ImportLimits.MaxOpenReviewsPerCustomer ||
            usedPayload + payloadBytes > ImportLimits.MaxOpenReviewPayloadBytes)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }

        foreach (var target in targets)
        {
            await UpdateTargetRowCategoryAsync(context, reviewId, target.RowId, target.SelectedCategoryId, target.CategoryDecided, cancellationToken);
        }

        await UpdateReviewSummaryAsync(context, reviewId, version, counts, hash, summary.StatementOverride, payloadBytes, cancellationToken);

        return summary with
        {
            Version = version,
            SummaryHash = hash,
            TotalRows = counts.TotalRows,
            ImportedCount = counts.Imported,
            SuppressedCount = counts.Suppressed,
            SkippedCount = counts.Skipped,
            InvalidUnskippedCount = updatedRows.Count(row => row.ValidationCodes.Length > 0 && !row.Skip),
            DescriptionDecisionCount = CountDescriptionDecisions(updatedRows),
            AmbiguousMatchPendingCount = CountAmbiguousMatches(updatedRows),
            WithinFilePendingCount = updatedRows.Count(row => row.WithinFileState == "pending" && !row.Skip),
            PossibleDuplicateCount = counts.PossibleDuplicates,
            ExactOverrideCount = counts.ExactOverrides,
            CategorisedCount = CountCategorised(updatedRows),
            StatementOverride = summary.StatementOverride,
            StatementOverrideCount = summary.StatementOverrideCount,
            PayloadBytes = payloadBytes,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static async Task UpdateTargetRowCategoryAsync(ArgusDbContext context,
                                                           Guid reviewId,
                                                           Guid rowId,
                                                           Guid? selectedCategoryId,
                                                           bool categoryDecided,
                                                           CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_review_rows
            SET selected_category_id = {selectedCategoryId},
                category_decided = {categoryDecided},
                updated_at = NOW()
            WHERE review_id = {reviewId} AND row_id = {rowId}
            """, cancellationToken);
    }

    private static async Task LockReviewHeaderSharedAsync(ArgusDbContext context,
                                                          Guid customerId,
                                                          Guid reviewId,
                                                          CancellationToken cancellationToken)
    {
        await context.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value"
            FROM import_reviews
            WHERE customer_id = {customerId} AND id = {reviewId}
            FOR SHARE
            """).ToListAsync(cancellationToken);
    }

    public async Task<ImportReviewSummaryRecord> RefreshReviewAsync(FinanceAuthority authority,
                                                                    Guid reviewId,
                                                                    int expectedVersion,
                                                                    CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        var accountId = await ReviewAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (accountId is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        await LockQuotaAsync(context, customerId, cancellationToken);
        var account = await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);
        var summary = await ReadReviewHeaderAsync(context, customerId, reviewId, true, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        EnsureEditable(summary, expectedVersion);

        var existingRows = await ReadReviewRowsAsync(context, reviewId, 1, int.MaxValue, descending: false, possibleDuplicatesOnly: false, untaggedOnly: false, repeatsInFileOnly: false, excludePossibleDuplicates: false, description: null, cancellationToken: cancellationToken);
        int oldRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(existingRows, _storageJson));
        var decisionMap = existingRows.ToDictionary(row => row.RowId, Allocation);
        var parsedRows = existingRows.Select(ToParsedRow).ToArray();
        var snapshot = await ComputeDuplicateSnapshotAsync(context, customerId, accountId.Value, summary.SourceKind, parsedRows, decisionMap, cancellationToken);
        var freshById = snapshot.Rows.ToDictionary(row => row.RowId);
        var refreshed = new List<ImportReviewRowRecord>(existingRows.Count);
        foreach (var oldRow in existingRows)
        {
            var fresh = freshById[oldRow.RowId];
            ImportReviewRowRecord refreshedRow;
            if (oldRow.Skip)
            {
                refreshedRow = oldRow with
                {
                    WithinFileState = oldRow.WithinFileGroup is null ? "none" : "skip",
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    SuggestedCategoryEvidence = fresh.SuggestedCategoryEvidence,
                    SelectedCategoryId = oldRow.CategoryDecided ? oldRow.SelectedCategoryId : fresh.SuggestedCategoryId,
                    ReplaceTransactionId = null,
                };
            }
            else if (oldRow.Override)
            {
                bool stillSuppressed = fresh.DuplicateState is "suppressed" or "suppressed_within_file";
                refreshedRow = stillSuppressed
                    ? oldRow with
                    {
                        SuggestedCategoryId = fresh.SuggestedCategoryId,
                        SuggestedCategoryEvidence = fresh.SuggestedCategoryEvidence,
                        SelectedCategoryId = oldRow.CategoryDecided ? oldRow.SelectedCategoryId : fresh.SuggestedCategoryId,
                        ReplaceTransactionId = null,
                    }
                    : fresh with
                    {
                        Skip = false,
                        Override = false,
                        ReplaceTransactionId = null,
                        KeepWithoutDescription = oldRow.KeepWithoutDescription,
                        SelectedTagIds = oldRow.SelectedTagIds,
                        SuggestedCategoryId = fresh.SuggestedCategoryId,
                        SelectedCategoryId = oldRow.CategoryDecided ? oldRow.SelectedCategoryId : fresh.SuggestedCategoryId,
                        CategoryDecided = oldRow.CategoryDecided,
                    };
            }
            else if (oldRow.ReplaceTransactionId is not null)
            {
                Guid? retainedReplace = oldRow.ReplaceTransactionId is Guid currentTarget &&
                    await IsValidReplacementTargetAsync(
                        context,
                        customerId,
                        accountId.Value,
                        summary.SourceKind,
                        fresh,
                        currentTarget,
                        cancellationToken)
                    ? currentTarget
                    : null;
                string withinState = fresh.WithinFileGroup is null ? "none" : oldRow.WithinFileGroup == fresh.WithinFileGroup && oldRow.WithinFileState is "keep" or "skip" ? oldRow.WithinFileState : fresh.WithinFileState;
                refreshedRow = fresh with
                {
                    Skip = false,
                    Override = false,
                    ReplaceTransactionId = retainedReplace,
                    KeepWithoutDescription = oldRow.KeepWithoutDescription,
                    SelectedTagIds = oldRow.SelectedTagIds,
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    SelectedCategoryId = oldRow.CategoryDecided ? oldRow.SelectedCategoryId : fresh.SuggestedCategoryId,
                    CategoryDecided = oldRow.CategoryDecided,
                    WithinFileState = withinState,
                };
            }
            else
            {
                string withinState = fresh.WithinFileGroup is null ? "none" : oldRow.WithinFileGroup == fresh.WithinFileGroup && oldRow.WithinFileState is "keep" or "skip" ? oldRow.WithinFileState : fresh.WithinFileState;
                refreshedRow = fresh with
                {
                    Skip = false,
                    Override = false,
                    ReplaceTransactionId = null,
                    KeepWithoutDescription = oldRow.KeepWithoutDescription,
                    SelectedTagIds = oldRow.SelectedTagIds,
                    SuggestedCategoryId = fresh.SuggestedCategoryId,
                    SelectedCategoryId = oldRow.CategoryDecided ? oldRow.SelectedCategoryId : fresh.SuggestedCategoryId,
                    CategoryDecided = oldRow.CategoryDecided,
                    WithinFileState = withinState,
                };
            }
            refreshed.Add(refreshedRow);
        }
        if (existingRows.Any(r => r.Reconciliation == null))
        {
            if (summary.StartDate == null || summary.EndDate == null ||
                StatementIdentity.ComputeStatementFingerprint(parsedRows, summary.StartDate.Value, summary.EndDate.Value) != summary.StatementFingerprint)
                throw new ImportStoreException(ImportErrorCodes.ReviewStale);

            Dictionary<Guid, (int Slot, ReconciliationSlotRange? Range)> slots = [];
            int slot = 1;
            foreach (IGrouping<string, ParsedStatementRow> group in parsedRows.GroupBy(StatementIdentity.RowSignature).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                ReconciliationSlotRange? range = group.Count() > 1 ? new(slot, group.Count()) : null;
                foreach (ParsedStatementRow row in group)
                {
                    slots.Add(row.RowId, (slot++, range));
                }
            }
            existingRows = existingRows.Select(r => r with
            {
                Reconciliation = r.Reconciliation ?? new(slots[r.RowId].Slot, [], Action: r.Skip && !IsSuppressedRow(r) ? "skip" : null,
                    ExactDefault: r.Skip && IsSuppressedRow(r), SlotRange: slots[r.RowId].Range),
            }).ToArray();
        }
        (IReadOnlyList<ImportReviewRowRecord> rebound, HashSet<Guid> changedHistory) = await RebindHistoryAsync(context, customerId, summary, existingRows, cancellationToken);
        ResolveGraph(refreshed, rebound.ToDictionary(r => r.RowId), freshById, true, changedHistory);
        foreach (ImportReviewRowRecord refreshedRow in refreshed) await UpdateDuplicateSnapshotAsync(context, refreshedRow, cancellationToken);

        int newRowsJson = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(refreshed, _storageJson));
        long payloadBytes = Math.Max(0, summary.PayloadBytes + newRowsJson - oldRowsJson);
        var (openReviews, usedPayload) = await QuotaUsageExcludingAsync(context, customerId, reviewId, cancellationToken);
        if (openReviews >= ImportLimits.MaxOpenReviewsPerCustomer || usedPayload + payloadBytes > ImportLimits.MaxOpenReviewPayloadBytes)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }
        var counts = CountRows(refreshed);
        int version = summary.Version + 1;
        string hash = ComputeSummaryHash(reviewId, version, refreshed, counts, summary.StatementOverride);
        await UpdateReviewSummaryAsync(context, reviewId, version, counts, hash, summary.StatementOverride, payloadBytes, cancellationToken);
        await UpdateReviewAccountVersionAsync(context, reviewId, account.ImportVersion, cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return summary with
        {
            Version = version,
            SummaryHash = hash,
            TotalRows = counts.TotalRows,
            ImportedCount = counts.Imported,
            SuppressedCount = counts.Suppressed,
            SkippedCount = counts.Skipped,
            InvalidUnskippedCount = refreshed.Count(row => row.ValidationCodes.Length > 0 && !row.Skip),
            DescriptionDecisionCount = CountDescriptionDecisions(refreshed),
            AmbiguousMatchPendingCount = CountAmbiguousMatches(refreshed),
            WithinFilePendingCount = refreshed.Count(row => row.WithinFileState == "pending" && !row.Skip),
            PossibleDuplicateCount = counts.PossibleDuplicates,
            ExactOverrideCount = counts.ExactOverrides,
            CategorisedCount = CountCategorised(refreshed),
            Reconciliation = Counts(refreshed),
            PayloadBytes = payloadBytes,
            AccountImportVersion = account.ImportVersion,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    public async Task<ImportAbandonResult> AbandonReviewAsync(FinanceAuthority authority,
                                                              Guid reviewId,
                                                              int expectedVersion,
                                                              CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        // A committed import purges the review header, so resolve a terminal
        // operation from its receipt before looking for the review.
        var receiptAccountId = await ReceiptAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (receiptAccountId is not null)
        {
            await LockAccountAsync(context, customerId, receiptAccountId.Value, cancellationToken);
            var terminal = await ReadReceiptAsync(context, customerId, reviewId, true, cancellationToken);
            if (terminal is not null)
            {
                if (terminal.State == "Deleted")
                {
                    throw new ImportStoreException(ImportErrorCodes.ImportDeleted);
                }
                var statement = await ReadStatementSummaryAsync(context, customerId, terminal.StatementImportId!.Value, cancellationToken);
                if (statement is not null)
                {
                    await scope.CommitAsync(cancellationToken);
                    return new ImportAbandonResult(true, new ImportCommitResult(statement, true));
                }
            }
        }

        var accountId = await ReviewAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (accountId is null)
        {
            var lateReceiptAccount = await ReceiptAccountIdAsync(context, customerId, reviewId, cancellationToken);
            if (lateReceiptAccount is not null)
            {
                await LockAccountAsync(context, customerId, lateReceiptAccount.Value, cancellationToken);
                var lateReceipt = await ReadReceiptAsync(context, customerId, reviewId, true, cancellationToken);
                if (lateReceipt is not null)
                {
                    if (lateReceipt.State == "Deleted")
                    {
                        throw new ImportStoreException(ImportErrorCodes.ImportDeleted);
                    }
                    var lateStatement = await ReadStatementSummaryAsync(context, customerId, lateReceipt.StatementImportId!.Value, cancellationToken);
                    if (lateStatement is not null)
                    {
                        await scope.CommitAsync(cancellationToken);
                        return new ImportAbandonResult(true, new ImportCommitResult(lateStatement, true));
                    }
                }
            }
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);

        var racedReceipt = await ReadReceiptAsync(context, customerId, reviewId, false, cancellationToken);
        if (racedReceipt is not null)
        {
            if (racedReceipt.State == "Deleted")
            {
                throw new ImportStoreException(ImportErrorCodes.ImportDeleted);
            }
            var statement = await ReadStatementSummaryAsync(context, customerId, racedReceipt.StatementImportId!.Value, cancellationToken);
            if (statement is not null)
            {
                await scope.CommitAsync(cancellationToken);
                return new ImportAbandonResult(true, new ImportCommitResult(statement, true));
            }
        }

        var summary = await ReadReviewHeaderAsync(context, customerId, reviewId, true, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (summary.Status == "Expired")
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewExpired);
        }
        if (summary.Status == "Abandoned")
        {
            await scope.CommitAsync(cancellationToken);
            return new ImportAbandonResult(false, null);
        }
        EnsureEditable(summary, expectedVersion);

        await context.ImportReviewRows
            .Where(row => row.ReviewId == reviewId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.Database.ExecuteSqlInterpolatedAsync($$"""
            UPDATE import_reviews
            SET status = 'Abandoned',
                parser_config = '{}'::jsonb,
                start_date = NULL,
                end_date = NULL,
                statement_fingerprint = '',
                summary_hash = '',
                total_rows = 0,
                imported_count = 0,
                suppressed_count = 0,
                skipped_count = 0,
                possible_duplicate_count = 0,
                exact_override_count = 0,
                statement_override = FALSE,
                statement_override_count = 0,
                payload_bytes = 0,
                version = version + 1,
                updated_at = NOW()
            WHERE customer_id = {{customerId}} AND id = {{reviewId}}
            """, cancellationToken);

        await scope.CommitAsync(cancellationToken);

        return new ImportAbandonResult(false, null);
    }

    // --- Duplicate snapshot ------------------------------------------------

    private static bool SupportsAmbiguousDescriptionResolution(string sourceType) =>
        sourceType is "fnb_cheque_pdf" or "fnb_credit_card_pdf";

    private async Task<DuplicateSnapshot> ComputeDuplicateSnapshotAsync(ArgusDbContext context,
                                                                        Guid customerId,
                                                                        Guid accountId,
                                                                        string sourceKind,
                                                                        IReadOnlyList<ParsedStatementRow> parsedRows,
                                                                        IReadOnlyDictionary<Guid, RowDecision>? decisions,
                                                                        CancellationToken cancellationToken)
    {
        var incoming = parsedRows.Select((row, index) => ToIncoming(row, index)).Where(row => row is not null).Select(row => row!).ToList();

        string[] identityKeys = incoming.Select(row => row.IdentityKey).Distinct(StringComparer.Ordinal).ToArray();
        string[] namespaces = incoming.Where(row => row.Namespace is not null).Select(row => row.Namespace!).Distinct(StringComparer.Ordinal).ToArray();
        string[] ids = incoming.Where(row => row.Value is not null).Select(row => row.Value!).Distinct(StringComparer.Ordinal).ToArray();
        decimal[] amounts = incoming.Select(row => row.Cents / 100m).Distinct().ToArray();
        DateOnly[] dates = incoming.Select(row => row.Date).Distinct().ToArray();
        dates = dates.SelectMany(StatementReconciliationPolicy.Neighbours).Distinct().ToArray();

        var existing = new Dictionary<Guid, ExistingRow>();
        if (identityKeys.Length > 0)
        {
            foreach (var row in await QueryExistingAsync(
                         context, customerId, accountId,
                         query => query.Where(transaction => identityKeys.Contains(transaction.IdentityKey)),
                         cancellationToken))
            {
                existing[row.Id] = row;
            }
        }
        if (namespaces.Length > 0 && ids.Length > 0)
        {
            foreach (var row in await QueryExistingAsync(
                         context, customerId, accountId,
                         query => query.Where(transaction =>
                             namespaces.Contains(transaction.SourceIdNamespace!) &&
                             ids.Contains(transaction.SourceIdValue!)),
                         cancellationToken))
            {
                existing[row.Id] = row;
            }
        }
        if (amounts.Length > 0 && dates.Length > 0)
        {
            foreach (var row in await QueryExistingAsync(
                         context, customerId, accountId,
                         query => query.Where(transaction =>
                             amounts.Contains(transaction.Amount) &&
                             dates.Contains(transaction.TransactionDate)),
                         cancellationToken))
            {
                existing[row.Id] = row;
            }
        }

        if (existing.Count > 20_000) throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        var existingList = existing.Values.OrderBy(row => row.OccurrenceIndex).ThenBy(row => row.Id).ToList();
        foreach (var group in existingList.GroupBy(row => row.IdentityKey, StringComparer.Ordinal))
        {
            var first = group.First();
            if (group.Any(row => row.Date != first.Date || row.Cents != first.Cents || row.NormalizedDescription != first.NormalizedDescription))
            {
                throw new ImportStoreException(ImportErrorCodes.IdentityConflict);
            }
        }

        // A digest must resolve to one canonical component set across the whole
        // comparison group, not only for pairs the discriminator matcher accepts.
        // Compare existing and incoming rows before stable-ID filtering so a
        // conflicting (or corrupted) digest fails closed instead of being
        // treated as a new occurrence.
        var canonicalByKey = new Dictionary<string, (DateOnly Date, long Cents, string Description)>(
            StringComparer.Ordinal);
        void CheckCanonical(string key,
                            DateOnly date,
                            long cents,
                            string description)
        {
            if (canonicalByKey.TryGetValue(key, out var first))
            {
                if (first.Date != date || first.Cents != cents || !string.Equals(first.Description, description, StringComparison.Ordinal))
                {
                    throw new ImportStoreException(ImportErrorCodes.IdentityConflict);
                }
                return;
            }
            canonicalByKey[key] = (date, cents, description);
        }
        foreach (var row in existingList)
        {
            CheckCanonical(row.IdentityKey, row.Date, row.Cents, row.NormalizedDescription);
        }
        foreach (var row in incoming)
        {
            CheckCanonical(row.IdentityKey, row.Date, row.Cents, row.NormalizedDescription);
        }
        var existingByIdentity = existingList.GroupBy(row => row.IdentityKey).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var existingByStable = existingList.Where(row => row.Namespace is not null && row.Value is not null).GroupBy(row => (row.Namespace!, row.Value!)).ToDictionary(group => group.Key, group => group.ToList());
        var existingByAmount = existingList.ToLookup(row => (row.Cents, row.Date));

        var snapshots = parsedRows.Select(row => new MutableSnapshot(row)).ToArray();
        int comparisons = 0;

        foreach (var group in incoming.GroupBy(row => row.IdentityKey, StringComparer.Ordinal))
        {
            var incomingGroup = group.OrderBy(row => row.SourceRowNumber).ThenBy(row => row.RowId).ToList();
            var firstIncoming = incomingGroup[0];
            if (incomingGroup.Any(row => row.Date != firstIncoming.Date || row.Cents != firstIncoming.Cents || row.NormalizedDescription != firstIncoming.NormalizedDescription))
            {
                throw new ImportStoreException(ImportErrorCodes.IdentityConflict);
            }
            var groupDecisions = incomingGroup.Select(row => decisions?.GetValueOrDefault(row.RowId) ?? new RowDecision(false, false)).ToArray();
            var nonSkipped = incomingGroup.Where((_, index) => !groupDecisions[index].Skip).ToList();
            var matchable = incomingGroup.Where((_, index) => !groupDecisions[index].Skip && !groupDecisions[index].Override).ToList();
            var existingGroup = existingByIdentity.GetValueOrDefault(group.Key) ?? [];
            bool withinFile = nonSkipped.Count > 1;
            var pairs = MatchOccurrences(matchable, existingGroup, cancellationToken);
            foreach (var pair in pairs)
            {
                if (pair.Incoming.Date != pair.Existing.Date || pair.Incoming.Cents != pair.Existing.Cents || pair.Incoming.NormalizedDescription != pair.Existing.NormalizedDescription)
                {
                    throw new ImportStoreException(ImportErrorCodes.IdentityConflict);
                }
                var snapshot = snapshots[pair.Incoming.Index];
                snapshot.DuplicateState = withinFile ? "suppressed_within_file" : "suppressed";
                snapshot.Reasons.Add("existing_occurrence");
                snapshot.MatchingTransactionIds.Add(pair.Existing.Id);
                snapshot.MatchingImportIds.Add(pair.Existing.StatementImportId);
            }
            if (withinFile)
            {
                foreach (var incomingRow in nonSkipped)
                {
                    var snapshot = snapshots[incomingRow.Index];
                    snapshot.Reasons.Add("within_file");
                    snapshot.WithinFileGroup = group.Key;
                    snapshot.WithinFileState = "pending";
                    if (snapshot.DuplicateState == "none")
                    {
                        snapshot.DuplicateState = "within_file";
                    }
                }
            }

            // A stable ID that appears with changed fallback fields is a review
            // warning, not an automatic rewrite or suppression.
            foreach (var incomingRow in incomingGroup)
            {
                if (incomingRow.Namespace is null || incomingRow.Value is null)
                {
                    continue;
                }

                if (!existingByStable.TryGetValue((incomingRow.Namespace, incomingRow.Value), out var stableMatches))
                {
                    continue;
                }

                foreach (var match in stableMatches)
                {
                    if (++comparisons > 250_000) throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
                    if (match.IdentityKey == incomingRow.IdentityKey)
                    {
                        continue;
                    }

                    var snapshot = snapshots[incomingRow.Index];
                    snapshot.Reasons.Add("stable_id_changed");
                    snapshot.NearCandidates.Add(new Candidate(
                        match.Id.ToString(),
                        "existing",
                        match.StatementImportId.ToString(),
                        match.Date,
                        match.Cents,
                        match.Description,
                        0,
                        ["stable_id_changed"],
                        match.DescriptionUnavailable || match.NormalizedDescription.Length == 0,
                        false));
                }
            }
        }

        HashSet<Guid> reserved = snapshots.SelectMany(s => s.MatchingTransactionIds).ToHashSet();
        foreach (var incomingRow in incoming)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (DateOnly day in StatementReconciliationPolicy.Neighbours(incomingRow.Date))
            {
                foreach (ExistingRow candidate in existingByAmount[(incomingRow.Cents, day)])
                {
                    if (++comparisons > 250_000) throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
                    if (candidate.IdentityKey == incomingRow.IdentityKey ||
                        (candidate.Namespace != null && candidate.Namespace == incomingRow.Namespace))
                    {
                        continue;
                    }

                    bool incomingUnavailable = parsedRows[incomingRow.Index].Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal) ||
                                               incomingRow.NormalizedDescription.Length == 0;
                    bool existingUnavailable = candidate.DescriptionUnavailable || candidate.NormalizedDescription.Length == 0;
                    bool uncertainDescription = incomingUnavailable || existingUnavailable;
                    MutableSnapshot current = snapshots[incomingRow.Index];
                    if (current.Row.IsValid && current.MatchingTransactionIds.Count == 0 && !reserved.Contains(candidate.Id) &&
                        StatementReconciliationPolicy.Opposite(sourceKind, candidate.SourceType) &&
                        StatementReconciliationPolicy.Reason(incomingRow.Date, incomingRow.NormalizedDescription, candidate.Date, candidate.NormalizedDescription, uncertainDescription) is string reason)
                    {
                        current.Edges.Add(new(candidate.Id, candidate.Version, reason));
                    }
                    if (candidate.Date != incomingRow.Date) continue;

                    double similarity = Jaccard(incomingRow.NormalizedDescription, candidate.NormalizedDescription);
                    if (similarity >= 0.5 || uncertainDescription)
                    {
                        bool ambiguous = SupportsAmbiguousDescriptionResolution(sourceKind) &&
                                        string.Equals(candidate.SourceType, sourceKind, StringComparison.Ordinal) &&
                                        uncertainDescription;
                        bool replaceable = ambiguous &&
                                           existingUnavailable &&
                                           string.Equals(candidate.DescriptionProvenance, "unavailable", StringComparison.Ordinal);
                        string[] reasons = ambiguous
                            ? ["near_match", AmbiguousDescriptionMatch]
                            : ["near_match"];
                        var snapshot = snapshots[incomingRow.Index];
                        if (ambiguous)
                        {
                            snapshot.Reasons.Add(AmbiguousDescriptionMatch);
                        }
                        snapshot.NearCandidates.Add(new Candidate(
                            candidate.Id.ToString(),
                            "existing",
                            candidate.StatementImportId.ToString(),
                            candidate.Date,
                            candidate.Cents,
                            candidate.Description,
                            similarity,
                            reasons,
                            existingUnavailable,
                            replaceable));
                    }
                }
            }
        }

        var incomingByAmount = incoming.GroupBy(row => (row.Cents, row.Date)).ToDictionary(group => group.Key, group => group.ToList());
        foreach (var first in incoming)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!incomingByAmount.TryGetValue((first.Cents, first.Date), out var sameAmount))
            {
                continue;
            }

            foreach (var second in sameAmount)
            {
                if (second.Index <= first.Index)
                {
                    continue;
                }

                if (++comparisons > 250_000)
                {
                    throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
                }
                if (first.IdentityKey == second.IdentityKey || (first.Namespace != null && first.Namespace == second.Namespace && first.Value != second.Value)) continue;

                double similarity = Jaccard(first.NormalizedDescription, second.NormalizedDescription);
                bool uncertainDescription = parsedRows[first.Index].Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal) ||
                                            parsedRows[second.Index].Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal) ||
                                            first.NormalizedDescription.Length == 0 ||
                                            second.NormalizedDescription.Length == 0;
                if (similarity < 0.5 && !uncertainDescription)
                {
                    continue;
                }

                bool ambiguous = SupportsAmbiguousDescriptionResolution(sourceKind) && uncertainDescription;
                string[] reasons = ambiguous
                    ? ["near_match", AmbiguousDescriptionMatch]
                    : ["near_match"];
                if (ambiguous)
                {
                    snapshots[first.Index].Reasons.Add(AmbiguousDescriptionMatch);
                    snapshots[second.Index].Reasons.Add(AmbiguousDescriptionMatch);
                }
                snapshots[first.Index].NearCandidates.Add(new Candidate(second.RowId.ToString(), "review", null, second.Date, second.Cents, second.Description, similarity, reasons, false, false));
                snapshots[second.Index].NearCandidates.Add(new Candidate(first.RowId.ToString(), "review", null, first.Date, first.Cents, first.Description, similarity, reasons, false, false));
            }
        }

        foreach (var snapshot in snapshots)
        {
            if (snapshot.NearCandidates.Count > 0)
            {
                snapshot.Reasons.Add("near_match");
            }
        }

        var activeTags = await LoadActiveTagsAsync(context, customerId, cancellationToken);
        string[] normalizedDescriptions = snapshots
            .Select(snapshot => snapshot.Row.NormalizedDescription)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        SuggestionData suggestions = await SuggestionLoader.LoadAsync(
            context, customerId, normalizedDescriptions, cancellationToken);
        foreach (var snapshot in snapshots)
        {
            SuggestionResult result = MerchantSuggestions.Build(
                snapshot.Row.NormalizedDescription, activeTags, suggestions);
            foreach (var tagId in result.TagIds.Take(MerchantSuggestions.MaxSuggestions))
            {
                snapshot.SuggestedTagIds.Add(tagId);
                if (result.TagEvidence.TryGetValue(tagId, out SuggestionEvidence? tagEvidence))
                {
                    snapshot.SuggestedTagEvidence[tagId] = tagEvidence;
                }
            }
            snapshot.SuggestedCategoryId = result.CategoryId;
            snapshot.SuggestedCategoryEvidence = result.CategoryId is Guid categoryId && result.CategoryEvidence is not null
                ? result.CategoryEvidence
                : null;
        }

        var rows = new List<ImportReviewRowRecord>(parsedRows.Count);
        foreach (var snapshot in snapshots)
        {
            var candidates = snapshot.NearCandidates
                .OrderBy(candidate => Math.Abs(candidate.Date.DayNumber - snapshot.Row.TransactionDate!.Value.DayNumber))
                .ThenByDescending(candidate => candidate.Similarity)
                .ThenBy(candidate => candidate.Source, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.CandidateId, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.ImportId, StringComparer.Ordinal)
                .ToArray();
            var visible = candidates.Take(5).Select(candidate => new ImportNearCandidateRecord(
                candidate.CandidateId,
                candidate.Source,
                candidate.ImportId,
                candidate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                StatementText.FormatCents(candidate.Cents),
                candidate.Description,
                Math.Round(candidate.Similarity, 3),
                candidate.Reasons,
                candidate.ExistingDescriptionUnavailable,
                candidate.ExistingDescriptionReplaceable)).ToArray();
            rows.Add(new ImportReviewRowRecord(
                snapshot.Row.RowId,
                snapshot.Row.SourceLine,
                snapshot.Row.SourcePage,
                snapshot.Row.SourceRowNumber,
                new Dictionary<string, string?>(snapshot.Row.RawValues, StringComparer.Ordinal),
                snapshot.Row.TransactionDate,
                snapshot.Row.Description,
                snapshot.Row.NormalizedDescription,
                snapshot.Row.AmountCents,
                snapshot.Row.ValidationCodes.ToArray(),
                snapshot.Row.Warnings.ToArray(),
                snapshot.Row.SourceIdNamespace,
                snapshot.Row.SourceIdValue,
                snapshot.DuplicateState,
                snapshot.Reasons.Distinct(StringComparer.Ordinal).ToArray(),
                snapshot.MatchingTransactionIds.Distinct().ToArray(),
                snapshot.MatchingImportIds.Distinct().ToArray(),
                visible,
                candidates.Length,
                snapshot.WithinFileGroup,
                snapshot.WithinFileState,
                false,
                false,
                false,
                snapshot.SuggestedTagIds.Distinct().ToArray(),
                [],
                snapshot.SuggestedCategoryId,
                snapshot.SuggestedCategoryId,
                false,
                snapshot.SuggestedTagEvidence.Count == 0 ? null : snapshot.SuggestedTagEvidence,
                snapshot.SuggestedCategoryEvidence,
                Reconciliation: new(0, snapshot.Edges.OrderBy(edge => edge.Id).ToArray())));
        }

        return new DuplicateSnapshot(rows);
    }

    private static IncomingRow? ToIncoming(ParsedStatementRow row, int index)
    {
        if (row.TransactionDate is null || row.AmountCents is null)
        {
            return null;
        }

        return new IncomingRow(
            index,
            row.RowId,
            row.SourceRowNumber,
            row.TransactionDate.Value,
            row.AmountCents.Value,
            row.NormalizedDescription,
            row.Description,
            StatementIdentity.ComputeIdentityKey(
                row.TransactionDate.Value, row.AmountCents.Value, row.NormalizedDescription),
            row.SourceIdNamespace,
            row.SourceIdValue,
            row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal));
    }

    private static ParsedStatementRow ToParsedRow(ImportReviewRowRecord row) => new(
        row.RowId,
        row.SourceLine,
        row.SourcePage,
        row.SourceRowNumber,
        row.RawValues,
        row.TransactionDate,
        row.Description,
        row.NormalizedDescription,
        row.AmountCents,
        row.ValidationCodes,
        row.Warnings,
        row.SourceIdNamespace,
        row.SourceIdValue);

    private static List<(IncomingRow Incoming, ExistingRow Existing)> MatchOccurrences(IReadOnlyList<IncomingRow> incoming, IReadOnlyList<ExistingRow> existing, CancellationToken cancellationToken)
    {
        if (incoming.Count == 0 || existing.Count == 0)
        {
            return [];
        }

        if (incoming.All(row => row.Namespace is null) && existing.All(row => row.Namespace is null))
        {
            int count = Math.Min(incoming.Count, existing.Count);
            return Enumerable.Range(0, count).Select(index => (incoming[index], existing[index])).ToList();
        }

        var remainingIncoming = incoming.ToList();
        var remainingExisting = existing.ToList();
        var matched = new List<(IncomingRow, ExistingRow)>();

        void RunStage(
            Func<IncomingRow, ExistingRow, bool> eligible)
        {
            if ((long)remainingIncoming.Count * remainingExisting.Count > 5_000_000)
            {
                throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
            }
            var adjacency = remainingIncoming.Select(row => remainingExisting.Select((candidate, index) => (candidate, index)).Where(pair => eligible(row, pair.candidate)).Select(pair => pair.index).ToList()).ToList();
            int product = adjacency.Sum(list => list.Count);
            if (product > 5_000_000)
            {
                throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
            }
            int[] matchExisting = Enumerable.Repeat(-1, remainingExisting.Count).ToArray();
            bool TryMatch(int incomingIndex, bool[] seen)
            {
                foreach (int existingIndex in adjacency[incomingIndex])
                {
                    if (seen[existingIndex])
                    {
                        continue;
                    }

                    seen[existingIndex] = true;
                    if (matchExisting[existingIndex] == -1 || TryMatch(matchExisting[existingIndex], seen))
                    {
                        matchExisting[existingIndex] = incomingIndex;
                        return true;
                    }
                }

                return false;
            }

            for (int index = 0; index < remainingIncoming.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = TryMatch(index, new bool[remainingExisting.Count]);
            }

            var matchedIncoming = new HashSet<int>();
            for (int existingIndex = 0; existingIndex < matchExisting.Length; existingIndex++)
            {
                int incomingIndex = matchExisting[existingIndex];
                if (incomingIndex < 0)
                {
                    continue;
                }

                matched.Add((remainingIncoming[incomingIndex], remainingExisting[existingIndex]));
                matchedIncoming.Add(incomingIndex);
            }
            remainingIncoming = remainingIncoming.Where((_, index) => !matchedIncoming.Contains(index)).ToList();
            var matchedExisting = matchExisting.Select((incomingIndex, index) => (incomingIndex, index)).Where(pair => pair.incomingIndex >= 0).Select(pair => pair.index).ToHashSet();
            remainingExisting = remainingExisting.Where((_, index) => !matchedExisting.Contains(index)).ToList();
        }

        RunStage((row, candidate) => row.Namespace is not null && candidate.Namespace == row.Namespace && candidate.Value == row.Value);
        RunStage((row, candidate) => row.Namespace is not null && (candidate.Namespace is null || candidate.Namespace != row.Namespace || candidate.Value == row.Value));
        RunStage((row, _) => row.Namespace is null);

        return matched;
    }

    private static double Jaccard(string left, string right)
    {
        if (left.Length == 0 && right.Length == 0)
        {
            return 1;
        }

        if (left.Length == 0 || right.Length == 0)
        {
            return 0;
        }

        var leftTokens = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var rightTokens = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        int intersection = leftTokens.Count(token => rightTokens.Contains(token));
        int union = leftTokens.Count + rightTokens.Count - intersection;

        return union == 0 ? 0 : (double)intersection / union;
    }

    // --- Persistence helpers ------------------------------------------------

    private static async Task<ImportAccountRecord?> GetAccountAsync(ArgusDbContext context,
                                                                    Guid customerId,
                                                                    Guid accountId,
                                                                    CancellationToken cancellationToken)
    {
        return await context.FinancialAccounts
            .AsNoTracking()
            .Where(account => account.CustomerId == customerId && account.Id == accountId)
            .Select(account => new ImportAccountRecord(
                account.Id,
                account.DisplayName,
                account.Currency,
                account.IsArchived,
                account.ImportVersion))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<ImportAccountRecord> LockAccountAsync(ArgusDbContext context,
                                                                    Guid customerId,
                                                                    Guid accountId,
                                                                    CancellationToken cancellationToken)
    {
        List<AccountLockRow> rows = await context.Database.SqlQueryRaw<AccountLockRow>("""
            SELECT id AS "Id", display_name AS "DisplayName", currency AS "Currency",
                   is_archived AS "IsArchived", import_version AS "ImportVersion"
            FROM financial_accounts
            WHERE customer_id = {0} AND id = {1}
            FOR UPDATE
            """, customerId, accountId).ToListAsync(cancellationToken);
        AccountLockRow? row = rows.SingleOrDefault();

        return row is null
            ? throw new ImportStoreException(ImportErrorCodes.NotFound)
            : new ImportAccountRecord(row.Id, row.DisplayName, row.Currency, row.IsArchived, row.ImportVersion);
    }

    private static async Task LockQuotaAsync(ArgusDbContext context,
                                             Guid customerId,
                                             CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO import_quota_locks (customer_id) VALUES ({customerId}) ON CONFLICT DO NOTHING
            """, cancellationToken);
        await context.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM import_quota_locks WHERE customer_id = {customerId} FOR UPDATE
            """).ToListAsync(cancellationToken);
    }

    private static async Task<long> EnforceQuotaAsync(ArgusDbContext context,
                                                      Guid customerId,
                                                      long payloadBytes,
                                                      CancellationToken cancellationToken)
    {
        List<QuotaUsageRow> usage = await context.Database.SqlQuery<QuotaUsageRow>($"""
            SELECT COUNT(*) AS "OpenReviews", COALESCE(SUM(payload_bytes), 0) AS "UsedPayload"
            FROM import_reviews
            WHERE customer_id = {customerId} AND status = 'Prepared' AND expires_at > NOW()
            """).ToListAsync(cancellationToken);
        QuotaUsageRow row = usage.Single();
        if (row.OpenReviews >= ImportLimits.MaxOpenReviewsPerCustomer || row.UsedPayload + payloadBytes > ImportLimits.MaxOpenReviewPayloadBytes)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }

        return row.UsedPayload;
    }

    private static async Task<Guid?> ReviewAccountIdAsync(ArgusDbContext context,
                                                          Guid customerId,
                                                          Guid reviewId,
                                                          CancellationToken cancellationToken)
    {
        return await context.ImportReviews
            .Where(review => review.CustomerId == customerId && review.Id == reviewId)
            .Select(review => (Guid?)review.FinancialAccountId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<ImportReviewSummaryRecord?> ReadReviewHeaderAsync(ArgusDbContext context,
                                                                                Guid customerId,
                                                                                Guid reviewId,
                                                                                bool forUpdate,
                                                                                CancellationToken cancellationToken)
    {
        const string headerSql = """
            SELECT id AS "Id",
                   financial_account_id AS "FinancialAccountId",
                   source_kind AS "SourceKind",
                   source_filename AS "SourceFilename",
                   start_date AS "StartDate",
                   end_date AS "EndDate",
                   version AS "Version",
                   status AS "Status",
                   expires_at AS "ExpiresAt",
                   account_import_version AS "AccountImportVersion",
                   statement_fingerprint AS "StatementFingerprint",
                   summary_hash AS "SummaryHash",
                   total_rows AS "TotalRows",
                   imported_count AS "ImportedCount",
                   suppressed_count AS "SuppressedCount",
                   skipped_count AS "SkippedCount",
                   (SELECT COUNT(*) FROM import_review_rows r
                    WHERE r.review_id = import_reviews.id
                      AND jsonb_array_length(r.validation_codes) > 0 AND r.skip = FALSE) AS "InvalidUnskippedCount",
                   (SELECT COUNT(*) FROM import_review_rows r
                    WHERE r.review_id = import_reviews.id
                      AND r.skip = FALSE AND r.keep_without_description = FALSE
                      AND r.warnings @> '["description_unavailable"]'::jsonb
                      AND (
                          (r.description = 'No description' AND r.normalized_description = ''
                           AND (COALESCE(r.raw_values->>'description', '') = ''
                                OR r.raw_values->>'description' = 'No description'))
                          OR (COALESCE(r.raw_values->>'description', '') <> ''
                              AND r.description = r.raw_values->>'description'
                              AND lower(r.description) = r.normalized_description)
                      )) AS "DescriptionDecisionCount",
                   (SELECT COUNT(*) FROM import_review_rows r
                    WHERE r.review_id = import_reviews.id
                      AND r.skip = FALSE
                      AND r.override = FALSE
                      AND r.replace_transaction_id IS NULL
                      AND r.duplicate_reasons @> '["ambiguous_description_match"]'::jsonb) AS "AmbiguousMatchPendingCount",
                   (SELECT COUNT(*) FROM import_review_rows r
                    WHERE r.review_id = import_reviews.id
                      AND r.within_file_state = 'pending' AND r.skip = FALSE) AS "WithinFilePendingCount",
                   possible_duplicate_count AS "PossibleDuplicateCount",
                   exact_override_count AS "ExactOverrideCount",
                   (SELECT COUNT(*) FROM import_review_rows r
                    WHERE r.review_id = import_reviews.id
                      AND r.skip = FALSE
                      AND r.transaction_date IS NOT NULL AND r.amount_cents IS NOT NULL
                      AND (r.duplicate_state NOT IN ('suppressed', 'suppressed_within_file') OR r.override)
                      AND r.replace_transaction_id IS NULL AND (r.reconciliation_state->>'action') IS DISTINCT FROM 'match'
                      AND r.selected_category_id IS NOT NULL) AS "CategorisedCount",
                   (SELECT CASE WHEN COUNT(reconciliation_state) = COUNT(*) AND COUNT(*) > 0 THEN jsonb_build_object(
                        'candidates', COUNT(*) FILTER (WHERE edges > 0),
                        'singles', COUNT(*) FILTER (WHERE edges = 1),
                        'ambiguous', COUNT(*) FILTER (WHERE edges > 1),
                        'pairs', SUM(edges),
                        'pending', COUNT(*) FILTER (WHERE reconciliation_state->>'pending' IS NOT NULL),
                        'exact', COUNT(*) FILTER (WHERE duplicate_state IN ('suppressed','suppressed_within_file') AND NOT override AND (reconciliation_state->>'action') IS DISTINCT FROM 'skip'),
                        'confirmed', COUNT(*) FILTER (WHERE reconciliation_state->>'action' = 'match')
                    )::text END FROM (
                        SELECT reconciliation_state, duplicate_state, override, jsonb_array_length(reconciliation_state->'edges') AS edges
                        FROM import_review_rows r WHERE r.review_id = import_reviews.id
                    ) decisions) AS "ReconciliationCounts",
                   statement_override AS "StatementOverride",
                   statement_override_count AS "StatementOverrideCount",
                   payload_bytes AS "PayloadBytes",
                   created_at AS "CreatedAt",
                   updated_at AS "UpdatedAt"
            FROM import_reviews
            WHERE customer_id = {0} AND id = {1}
            """;
        string sql = forUpdate ? string.Concat(headerSql, "\nFOR UPDATE") : headerSql;
        List<ReviewHeaderRow> rows = await context.Database
            .SqlQueryRaw<ReviewHeaderRow>(sql, customerId, reviewId)
            .ToListAsync(cancellationToken);
        ReviewHeaderRow? row = rows.SingleOrDefault();

        return row is null
            ? null
            : new ImportReviewSummaryRecord(
                row.Id,
                row.FinancialAccountId,
                row.SourceKind,
                row.SourceFilename,
                row.StartDate,
                row.EndDate,
                row.Version,
                row.Status,
                row.ExpiresAt,
                row.AccountImportVersion,
                row.StatementFingerprint,
                row.SummaryHash,
                row.TotalRows,
                row.ImportedCount,
                row.SuppressedCount,
                row.SkippedCount,
                row.InvalidUnskippedCount,
                row.DescriptionDecisionCount,
                row.AmbiguousMatchPendingCount,
                row.WithinFilePendingCount,
                row.PossibleDuplicateCount,
                row.ExactOverrideCount,
                row.CategorisedCount,
                row.StatementOverride,
                row.StatementOverrideCount,
                row.PayloadBytes,
                row.CreatedAt,
                row.UpdatedAt,
                ReadCounts(row.ReconciliationCounts));
    }

    private static async Task<IReadOnlyList<ImportReviewRowRecord>> ReadReviewRowsAsync(ArgusDbContext context,
                                                                                        Guid reviewId,
                                                                                        int page,
                                                                                        int pageSize,
                                                                                        bool descending,
                                                                                        bool possibleDuplicatesOnly,
                                                                                        bool untaggedOnly,
                                                                                        bool repeatsInFileOnly,
                                                                                        bool excludePossibleDuplicates,
                                                                                        string? description,
                                                                                        CancellationToken cancellationToken,
                                                                                        bool pendingOnly = false,
                                                                                        bool excludeComparison = false)
    {
        string orderBy = descending
            ? "transaction_date DESC NULLS LAST, source_row_number DESC, row_id DESC"
            : "transaction_date ASC NULLS LAST, source_row_number ASC, row_id ASC";
        string normalizedDescription = description ?? string.Empty;
        string descriptionPattern = normalizedDescription.Length == 0
            ? string.Empty
            : "%" + EscapeLike(normalizedDescription) + "%";
        const string rowSql = """
            SELECT row_id AS "RowId",
                   source_line AS "SourceLine",
                   source_page AS "SourcePage",
                   source_row_number AS "SourceRowNumber",
                   raw_values::text AS "RawValues",
                   transaction_date AS "TransactionDate",
                   description AS "Description",
                   normalized_description AS "NormalizedDescription",
                   amount_cents AS "AmountCents",
                   validation_codes::text AS "ValidationCodes",
                   warnings::text AS "Warnings",
                   source_id_namespace AS "SourceIdNamespace",
                   source_id_value AS "SourceIdValue",
                   duplicate_state AS "DuplicateState",
                   duplicate_reasons::text AS "DuplicateReasons",
                   matching_transaction_ids::text AS "MatchingTransactionIds",
                   matching_import_ids::text AS "MatchingImportIds",
                   near_candidates::text AS "NearCandidates",
                   reconciliation_state::text AS "ReconciliationState",
                   near_candidate_total AS "NearCandidateTotal",
                   within_file_group AS "WithinFileGroup",
                   within_file_state AS "WithinFileState",
                   skip AS "Skip",
                   override AS "Override",
                   replace_transaction_id AS "ReplaceTransactionId",
                   keep_without_description AS "KeepWithoutDescription",
                   suggested_tag_ids::text AS "SuggestedTagIds",
                   selected_tag_ids::text AS "SelectedTagIds",
                   suggested_tag_evidence::text AS "SuggestedTagEvidence",
                   suggested_category_id AS "SuggestedCategoryId",
                   suggested_category_evidence::text AS "SuggestedCategoryEvidence",
                   selected_category_id AS "SelectedCategoryId",
                   category_decided AS "CategoryDecided"
            FROM import_review_rows
            WHERE review_id = {0}
              AND ({1} = FALSE OR (
                    skip = FALSE
                    AND (near_candidate_total > 0 OR duplicate_reasons @> '["stable_id_changed"]'::jsonb)
                  ))
              AND ({2} = FALSE OR jsonb_array_length(selected_tag_ids) = 0)
              AND ({3} = FALSE OR within_file_group IS NOT NULL)
              AND ({4} = FALSE OR NOT (
                    duplicate_state <> 'none'
                    OR near_candidate_total > 0
                    OR duplicate_reasons @> '["stable_id_changed"]'::jsonb
                  ))
              AND ({5} = '' OR normalized_description LIKE {6} ESCAPE '\')
              AND (NOT {9} OR reconciliation_state->>'pending' IS NOT NULL)
              AND ({10} = FALSE OR COALESCE(jsonb_array_length(reconciliation_state->'edges'), 0) = 0)
            ORDER BY
            """;
        string sql = string.Concat(rowSql, "\n", orderBy, "\nLIMIT {7} OFFSET {8}");
        List<ReviewRowText> rows = await context.Database.SqlQueryRaw<ReviewRowText>(
            sql,
            reviewId,
            possibleDuplicatesOnly,
            untaggedOnly,
            repeatsInFileOnly,
            excludePossibleDuplicates,
            normalizedDescription,
            descriptionPattern,
            pageSize == int.MaxValue ? 100_000 : pageSize,
            pageSize == int.MaxValue ? 0 : (page - 1) * pageSize, pendingOnly, excludeComparison).ToListAsync(cancellationToken);

        return rows.Select(MapReviewRow).ToList();
    }

    private static ImportReviewRowRecord MapReviewRow(ReviewRowText row) => new(
        row.RowId,
        row.SourceLine,
        row.SourcePage,
        row.SourceRowNumber,
        JsonSerializer.Deserialize<Dictionary<string, string?>>(row.RawValues, _storageJson)
            ?? new Dictionary<string, string?>(),
        row.TransactionDate,
        row.Description,
        row.NormalizedDescription,
        row.AmountCents,
        JsonSerializer.Deserialize<string[]>(row.ValidationCodes, _storageJson) ?? [],
        JsonSerializer.Deserialize<string[]>(row.Warnings, _storageJson) ?? [],
        row.SourceIdNamespace,
        row.SourceIdValue,
        row.DuplicateState,
        JsonSerializer.Deserialize<string[]>(row.DuplicateReasons, _storageJson) ?? [],
        JsonSerializer.Deserialize<Guid[]>(row.MatchingTransactionIds, _storageJson) ?? [],
        JsonSerializer.Deserialize<Guid[]>(row.MatchingImportIds, _storageJson) ?? [],
        JsonSerializer.Deserialize<ImportNearCandidateRecord[]>(row.NearCandidates, _storageJson) ?? [],
        row.NearCandidateTotal,
        row.WithinFileGroup,
        row.WithinFileState,
        row.Skip,
        row.Override,
        row.KeepWithoutDescription,
        JsonSerializer.Deserialize<Guid[]>(row.SuggestedTagIds, _storageJson) ?? [],
        JsonSerializer.Deserialize<Guid[]>(row.SelectedTagIds, _storageJson) ?? [],
        row.SuggestedCategoryId,
        row.SelectedCategoryId,
        row.CategoryDecided,
        ReadTagEvidence(row.SuggestedTagEvidence),
        ReadCategoryEvidence(row.SuggestedCategoryEvidence),
        row.ReplaceTransactionId,
        row.ReconciliationState is null ? null : JsonSerializer.Deserialize<ReconciliationState>(row.ReconciliationState, _storageJson));

    private static Dictionary<Guid, SuggestionEvidence>? ReadTagEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        Dictionary<Guid, SuggestionEvidence> parsed =
            JsonSerializer.Deserialize<Dictionary<Guid, SuggestionEvidence>>(json, _storageJson) ?? [];

        return parsed.Count == 0 ? null : parsed;
    }

    private static SuggestionEvidence? ReadCategoryEvidence(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<SuggestionEvidence>(json, _storageJson);

    private static async Task<int> CountReviewRowsAsync(ArgusDbContext context,
                                                        Guid reviewId,
                                                        bool possibleDuplicatesOnly,
                                                        bool untaggedOnly,
                                                        bool repeatsInFileOnly,
                                                        bool excludePossibleDuplicates,
                                                        string? description,
                                                        CancellationToken cancellationToken,
                                                        bool pendingOnly = false,
                                                        bool excludeComparison = false)
    {
        string normalizedDescription = description ?? string.Empty;
        string descriptionPattern = normalizedDescription.Length == 0
            ? string.Empty
            : "%" + EscapeLike(normalizedDescription) + "%";
        long count = await context.Database.SqlQueryRaw<long>("""
            SELECT COUNT(*) AS "Value"
            FROM import_review_rows
            WHERE review_id = {0}
              AND ({1} = FALSE OR (
                    skip = FALSE
                    AND (near_candidate_total > 0 OR duplicate_reasons @> '["stable_id_changed"]'::jsonb)
                  ))
              AND ({2} = FALSE OR jsonb_array_length(selected_tag_ids) = 0)
              AND ({3} = FALSE OR within_file_group IS NOT NULL)
              AND ({4} = FALSE OR NOT (
                    duplicate_state <> 'none'
                    OR near_candidate_total > 0
                    OR duplicate_reasons @> '["stable_id_changed"]'::jsonb
                  ))
              AND ({5} = '' OR normalized_description LIKE {6} ESCAPE '\')
              AND (NOT {7} OR reconciliation_state->>'pending' IS NOT NULL)
              AND ({8} = FALSE OR COALESCE(jsonb_array_length(reconciliation_state->'edges'), 0) = 0)
            """, reviewId, possibleDuplicatesOnly, untaggedOnly, repeatsInFileOnly, excludePossibleDuplicates, normalizedDescription, descriptionPattern, pendingOnly, excludeComparison).SingleAsync(cancellationToken);

        return (int)count;
    }

    private static string EscapeLike(string value)
    {
        StringBuilder builder = new(value.Length + 8);
        foreach (char character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '%':
                    builder.Append("\\%");
                    break;
                case '_':
                    builder.Append("\\_");
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        return builder.ToString();
    }

    private static async Task InsertReviewAsync(ArgusDbContext context,
                                                Guid reviewId,
                                                Guid customerId,
                                                Guid accountId,
                                                string sourceKind,
                                                string? sourceFilename,
                                                ParserConfig config,
                                                DateOnly startDate,
                                                DateOnly endDate,
                                                DateTime now,
                                                DateTime expiresAt,
                                                long accountImportVersion,
                                                string statementFingerprint,
                                                string summaryHash,
                                                RowCounts counts,
                                                long payloadBytes,
                                                IReadOnlyList<ImportReviewRowRecord> rows,
                                                CancellationToken cancellationToken)
    {
        context.ImportReviews.Add(new ImportReview
        {
            Id = reviewId,
            CustomerId = customerId,
            FinancialAccountId = accountId,
            SourceKind = sourceKind,
            SourceFilename = sourceFilename,
            ParserConfig = ToJsonDocument(config),
            Currency = "ZAR",
            StartDate = startDate,
            EndDate = endDate,
            Version = 1,
            Status = "Prepared",
            ExpiresAt = expiresAt,
            AccountImportVersion = accountImportVersion,
            DuplicatePolicyVersion = ImportLimits.DuplicatePolicyVersion,
            StatementFingerprint = statementFingerprint,
            SummaryHash = summaryHash,
            TotalRows = counts.TotalRows,
            ImportedCount = counts.Imported,
            SuppressedCount = counts.Suppressed,
            SkippedCount = counts.Skipped,
            PossibleDuplicateCount = counts.PossibleDuplicates,
            ExactOverrideCount = 0,
            StatementOverride = false,
            StatementOverrideCount = 0,
            PayloadBytes = payloadBytes,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await context.SaveChangesAsync(cancellationToken);

        // Bounded EF-owned set inserts: each batch is one parameterized
        // unnest statement, so a ten-thousand-row review never builds one
        // unbounded command and never needs a driver COPY.
        foreach (ImportReviewRowRecord[] batch in rows.Chunk(ReviewRowInsertBatchSize))
        {
            await InsertReviewRowBatchAsync(context, batch, reviewId, customerId, now, cancellationToken);
        }
    }

    private static async Task InsertReviewRowBatchAsync(ArgusDbContext context,
                                                        IReadOnlyList<ImportReviewRowRecord> batch,
                                                        Guid reviewId,
                                                        Guid customerId,
                                                        DateTime now,
                                                        CancellationToken cancellationToken)
    {
        int count = batch.Count;
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO import_review_rows (
                row_id, review_id, customer_id, source_line, source_page, source_row_number, raw_values,
                transaction_date, description, normalized_description, amount_cents, source_id_namespace,
                source_id_value, validation_codes, warnings, duplicate_state, duplicate_reasons,
                matching_transaction_ids, matching_import_ids, near_candidates, near_candidate_total,
                within_file_group, within_file_state, skip, override, keep_without_description, suggested_tag_ids, selected_tag_ids,
                suggested_tag_evidence, suggested_category_id, suggested_category_evidence,
                selected_category_id, category_decided, created_at, updated_at, reconciliation_state)
            SELECT t.row_id, t.review_id, t.customer_id, t.source_line, t.source_page, t.source_row_number,
                   CAST(t.raw_values AS jsonb), t.transaction_date, t.description, t.normalized_description,
                   t.amount_cents, t.source_id_namespace, t.source_id_value,
                   CAST(t.validation_codes AS jsonb), CAST(t.warnings AS jsonb), t.duplicate_state,
                   CAST(t.duplicate_reasons AS jsonb), CAST(t.matching_transaction_ids AS jsonb),
                   CAST(t.matching_import_ids AS jsonb), CAST(t.near_candidates AS jsonb),
                   t.near_candidate_total, t.within_file_group, t.within_file_state, t.skip, t.override, t.keep_without_description,
                   CAST(t.suggested_tag_ids AS jsonb), CAST(t.selected_tag_ids AS jsonb),
                   CAST(t.suggested_tag_evidence AS jsonb), t.suggested_category_id,
                   CAST(t.suggested_category_evidence AS jsonb), t.selected_category_id,
                   t.category_decided, t.created_at, t.updated_at, CAST(t.reconciliation_state AS jsonb)
            FROM unnest(
                CAST({batch.Select(row => row.RowId).ToArray()} AS uuid[]),
                CAST({Enumerable.Repeat(reviewId, count).ToArray()} AS uuid[]),
                CAST({Enumerable.Repeat(customerId, count).ToArray()} AS uuid[]),
                CAST({batch.Select(row => row.SourceLine).ToArray()} AS integer[]),
                CAST({batch.Select(row => row.SourcePage).ToArray()} AS integer[]),
                CAST({batch.Select(row => row.SourceRowNumber).ToArray()} AS integer[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.RawValues, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => row.TransactionDate).ToArray()} AS date[]),
                CAST({batch.Select(row => row.Description).ToArray()} AS text[]),
                CAST({batch.Select(row => row.NormalizedDescription).ToArray()} AS text[]),
                CAST({batch.Select(row => row.AmountCents).ToArray()} AS bigint[]),
                CAST({batch.Select(row => row.SourceIdNamespace).ToArray()} AS text[]),
                CAST({batch.Select(row => row.SourceIdValue).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.ValidationCodes, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.Warnings, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => row.DuplicateState).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.DuplicateReasons, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.MatchingTransactionIds, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.MatchingImportIds, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.NearCandidates, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => row.NearCandidateTotal).ToArray()} AS integer[]),
                CAST({batch.Select(row => row.WithinFileGroup).ToArray()} AS text[]),
                CAST({batch.Select(row => row.WithinFileState).ToArray()} AS text[]),
                CAST({batch.Select(row => row.Skip).ToArray()} AS boolean[]),
                CAST({batch.Select(row => row.Override).ToArray()} AS boolean[]),
                CAST({batch.Select(row => row.KeepWithoutDescription).ToArray()} AS boolean[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.SuggestedTagIds, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.SelectedTagIds, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => JsonSerializer.Serialize(row.SuggestedTagEvidence ?? new Dictionary<Guid, SuggestionEvidence>(), _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => row.SuggestedCategoryId).ToArray()} AS uuid[]),
                CAST({batch.Select(row => row.SuggestedCategoryEvidence is null ? null : JsonSerializer.Serialize(row.SuggestedCategoryEvidence, _storageJson)).ToArray()} AS text[]),
                CAST({batch.Select(row => row.SelectedCategoryId).ToArray()} AS uuid[]),
                CAST({batch.Select(row => row.CategoryDecided).ToArray()} AS boolean[]),
                CAST({Enumerable.Repeat(now, count).ToArray()} AS timestamptz[]),
                CAST({Enumerable.Repeat(now, count).ToArray()} AS timestamptz[]),
                CAST({batch.Select(row => StateJson(row)).ToArray()} AS text[])
            ) AS t(
                row_id, review_id, customer_id, source_line, source_page, source_row_number, raw_values,
                transaction_date, description, normalized_description, amount_cents, source_id_namespace,
                source_id_value, validation_codes, warnings, duplicate_state, duplicate_reasons,
                matching_transaction_ids, matching_import_ids, near_candidates, near_candidate_total,
                within_file_group, within_file_state, skip, override, keep_without_description, suggested_tag_ids, selected_tag_ids,
                suggested_tag_evidence, suggested_category_id, suggested_category_evidence,
                selected_category_id, category_decided, created_at, updated_at, reconciliation_state)
            """, cancellationToken);
    }

    private static ImportReviewRow MapReviewRowEntity(ImportReviewRowRecord row, Guid reviewId, Guid customerId, DateTime now) => new()
    {
        RowId = row.RowId,
        ReviewId = reviewId,
        CustomerId = customerId,
        SourceLine = row.SourceLine,
        SourcePage = row.SourcePage,
        SourceRowNumber = row.SourceRowNumber,
        RawValues = ToJsonDocument(row.RawValues),
        TransactionDate = row.TransactionDate,
        Description = row.Description,
        NormalizedDescription = row.NormalizedDescription,
        AmountCents = row.AmountCents,
        SourceIdNamespace = row.SourceIdNamespace,
        SourceIdValue = row.SourceIdValue,
        ValidationCodes = ToJsonDocument(row.ValidationCodes),
        Warnings = ToJsonDocument(row.Warnings),
        DuplicateState = row.DuplicateState,
        DuplicateReasons = ToJsonDocument(row.DuplicateReasons),
        MatchingTransactionIds = ToJsonDocument(row.MatchingTransactionIds),
        MatchingImportIds = ToJsonDocument(row.MatchingImportIds),
        NearCandidates = ToJsonDocument(row.NearCandidates),
        ReconciliationState = row.Reconciliation is null ? null : ToJsonDocument(row.Reconciliation),
        NearCandidateTotal = row.NearCandidateTotal,
        WithinFileGroup = row.WithinFileGroup,
        WithinFileState = row.WithinFileState,
        Skip = row.Skip,
        Override = row.Override,
        ReplaceTransactionId = row.ReplaceTransactionId,
        KeepWithoutDescription = row.KeepWithoutDescription,
        SuggestedTagIds = ToJsonDocument(row.SuggestedTagIds),
        SelectedTagIds = ToJsonDocument(row.SelectedTagIds),
        SuggestedTagEvidence = ToJsonDocument(row.SuggestedTagEvidence ?? new Dictionary<Guid, SuggestionEvidence>()),
        SuggestedCategoryId = row.SuggestedCategoryId,
        SuggestedCategoryEvidence = row.SuggestedCategoryEvidence is null
            ? null
            : ToJsonDocument(row.SuggestedCategoryEvidence),
        SelectedCategoryId = row.SelectedCategoryId,
        CategoryDecided = row.CategoryDecided,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static async Task InsertTransactionBatchAsync(ArgusDbContext context,
                                                           IReadOnlyList<ImportReviewRowRecord> batch,
                                                           Dictionary<string, int> nextOccurrence,
                                                           List<(Guid TransactionId, Guid[] TagIds)> transactionTags,
                                                           Guid customerId,
                                                           Guid accountId,
                                                           Guid statementId,
                                                           string sourceKind,
                                                           Guid categoryId,
                                                           DateTime createdAt,
                                                           CancellationToken cancellationToken)
    {
        int count = batch.Count;
        var ids = new Guid[count];
        var dates = new DateOnly[count];
        var descriptions = new string[count];
        var normalizedDescriptions = new string[count];
        var amounts = new decimal[count];
        var categoryIds = new Guid[count];
        var categoryConfirmed = new bool[count];
        var sourcePages = new int?[count];
        var sourceRowNumbers = new int[count];
        var identityKeys = new string[count];
        var occurrences = new int[count];
        var identityVersions = new int[count];
        var sourceIdNamespaces = new string?[count];
        var sourceIdValues = new string?[count];
        var descriptionUnavailable = new bool[count];
        var descriptionProvenance = new string[count];
        for (int index = 0; index < count; index++)
        {
            ImportReviewRowRecord row = batch[index];
            string identityKey = ComputeIdentityKey(row);
            int occurrence = nextOccurrence.GetValueOrDefault(identityKey, 1);
            nextOccurrence[identityKey] = occurrence + 1;
            Guid transactionId = Guid.NewGuid();
            transactionTags.Add((transactionId, row.SelectedTagIds));
            ids[index] = transactionId;
            dates[index] = row.TransactionDate!.Value;
            descriptions[index] = row.Description;
            normalizedDescriptions[index] = row.NormalizedDescription;
            amounts[index] = row.AmountCents!.Value / 100m;
            categoryIds[index] = row.SelectedCategoryId ?? categoryId;
            categoryConfirmed[index] = row.CategoryDecided;
            sourcePages[index] = row.SourcePage;
            sourceRowNumbers[index] = row.SourceRowNumber;
            identityKeys[index] = identityKey;
            occurrences[index] = occurrence;
            identityVersions[index] = ImportLimits.IdentityVersion;
            sourceIdNamespaces[index] = row.SourceIdNamespace;
            sourceIdValues[index] = row.SourceIdValue;
            descriptionUnavailable[index] = row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal);
            descriptionProvenance[index] = descriptionUnavailable[index] ? "unavailable" : "readable";
        }

        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed, source_type,
                source_page, source_row_number, identity_key, occurrence_index, identity_version,
                source_id_namespace, source_id_value, description_unavailable, description_provenance, is_hidden_by_user, version, created_at, updated_at)
            SELECT t.id, t.customer_id, t.financial_account_id, t.statement_import_id, t.transaction_date,
                   t.description, t.normalized_description, t.amount, t.category_id, t.category_confirmed, t.source_type,
                   t.source_page, t.source_row_number, t.identity_key, t.occurrence_index, t.identity_version,
                   t.source_id_namespace, t.source_id_value, t.description_unavailable, t.description_provenance, t.is_hidden_by_user, t.version, t.created_at, t.updated_at
            FROM unnest(
                CAST({ids} AS uuid[]),
                CAST({Enumerable.Repeat(customerId, count).ToArray()} AS uuid[]),
                CAST({Enumerable.Repeat(accountId, count).ToArray()} AS uuid[]),
                CAST({Enumerable.Repeat(statementId, count).ToArray()} AS uuid[]),
                CAST({dates} AS date[]),
                CAST({descriptions} AS text[]),
                CAST({normalizedDescriptions} AS text[]),
                CAST({amounts} AS numeric[]),
                CAST({categoryIds} AS uuid[]),
                CAST({categoryConfirmed} AS boolean[]),
                CAST({Enumerable.Repeat(sourceKind, count).ToArray()} AS text[]),
                CAST({sourcePages} AS integer[]),
                CAST({sourceRowNumbers} AS integer[]),
                CAST({identityKeys} AS text[]),
                CAST({occurrences} AS integer[]),
                CAST({identityVersions} AS integer[]),
                CAST({sourceIdNamespaces} AS text[]),
                CAST({sourceIdValues} AS text[]),
                CAST({descriptionUnavailable} AS boolean[]),
                CAST({descriptionProvenance} AS text[]),
                CAST({Enumerable.Repeat(false, count).ToArray()} AS boolean[]),
                CAST({Enumerable.Repeat(1, count).ToArray()} AS integer[]),
                CAST({Enumerable.Repeat(createdAt, count).ToArray()} AS timestamptz[]),
                CAST({Enumerable.Repeat(createdAt, count).ToArray()} AS timestamptz[])
            ) AS t(
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed, source_type,
                source_page, source_row_number, identity_key, occurrence_index, identity_version,
                source_id_namespace, source_id_value, description_unavailable, description_provenance, is_hidden_by_user, version, created_at, updated_at)
            """, cancellationToken);
    }

    private static async Task InsertTagLinkBatchAsync(ArgusDbContext context,
                                                      IReadOnlyList<(Guid TransactionId, Guid TagId)> batch,
                                                      Guid customerId,
                                                      DateTime assignedAt,
                                                      CancellationToken cancellationToken)
    {
        int count = batch.Count;
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO transaction_merchant_tags (customer_id, transaction_id, merchant_tag_id, assigned_at)
            SELECT t.customer_id, t.transaction_id, t.merchant_tag_id, t.assigned_at
            FROM unnest(
                CAST({Enumerable.Repeat(customerId, count).ToArray()} AS uuid[]),
                CAST({batch.Select(link => link.TransactionId).ToArray()} AS uuid[]),
                CAST({batch.Select(link => link.TagId).ToArray()} AS uuid[]),
                CAST({Enumerable.Repeat(assignedAt, count).ToArray()} AS timestamptz[])
            ) AS t(customer_id, transaction_id, merchant_tag_id, assigned_at)
            """, cancellationToken);
    }

    private static JsonDocument ToJsonDocument<T>(T value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value, _storageJson));

    private static async Task SetWithinFileGroupAsync(ArgusDbContext context,
                                                      Guid reviewId,
                                                      string group,
                                                      string state,
                                                      bool skip,
                                                      CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_review_rows
            SET within_file_state = {state}, skip = {skip}, override = CASE WHEN {skip} THEN FALSE ELSE override END,
                updated_at = NOW()
            WHERE review_id = {reviewId} AND within_file_group = {group}
            """, cancellationToken);
    }

    private static async Task UpdateRowDecisionsAsync(ArgusDbContext context,
                                                      Guid rowId,
                                                      string description,
                                                      string normalizedDescription,
                                                      bool skip,
                                                      bool overrideValue,
                                                      Guid? replaceTransactionId,
                                                      bool keepWithoutDescription,
                                                      string withinFileState,
                                                      Guid[] selectedTagIds,
                                                      Guid? selectedCategoryId,
                                                      bool categoryDecided,
                                                      CancellationToken cancellationToken)
    {
        string selectedTagsJson = JsonSerializer.Serialize(selectedTagIds, _storageJson);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_review_rows
            SET description = {description},
                normalized_description = {normalizedDescription},
                skip = {skip},
                override = {overrideValue},
                replace_transaction_id = {replaceTransactionId},
                keep_without_description = {keepWithoutDescription},
                within_file_state = {withinFileState},
                selected_tag_ids = CAST({selectedTagsJson} AS jsonb),
                selected_category_id = {selectedCategoryId},
                category_decided = {categoryDecided},
                updated_at = NOW()
            WHERE row_id = {rowId}
            """, cancellationToken);
    }

    private static async Task UpdateDuplicateSnapshotAsync(ArgusDbContext context,
                                                           ImportReviewRowRecord row,
                                                           CancellationToken cancellationToken)
    {
        string duplicateReasons = JsonSerializer.Serialize(row.DuplicateReasons, _storageJson);
        string matchingTransactionIds = JsonSerializer.Serialize(row.MatchingTransactionIds, _storageJson);
        string matchingImportIds = JsonSerializer.Serialize(row.MatchingImportIds, _storageJson);
        string nearCandidates = JsonSerializer.Serialize(row.NearCandidates, _storageJson);
        string suggestedTagIds = JsonSerializer.Serialize(row.SuggestedTagIds, _storageJson);
        string suggestedTagEvidence = JsonSerializer.Serialize(
            row.SuggestedTagEvidence ?? new Dictionary<Guid, SuggestionEvidence>(),
            _storageJson);
        string? suggestedCategoryEvidence = row.SuggestedCategoryEvidence is null
            ? null
            : JsonSerializer.Serialize(row.SuggestedCategoryEvidence, _storageJson);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_review_rows
            SET duplicate_state = {row.DuplicateState},
                reconciliation_state = CAST({StateJson(row)} AS jsonb),
                skip = {row.Skip},
                duplicate_reasons = CAST({duplicateReasons} AS jsonb),
                matching_transaction_ids = CAST({matchingTransactionIds} AS jsonb),
                matching_import_ids = CAST({matchingImportIds} AS jsonb),
                near_candidates = CAST({nearCandidates} AS jsonb),
                near_candidate_total = {row.NearCandidateTotal},
                within_file_group = {row.WithinFileGroup},
                within_file_state = {row.WithinFileState},
                override = {row.Override},
                replace_transaction_id = {row.ReplaceTransactionId},
                suggested_tag_ids = CAST({suggestedTagIds} AS jsonb),
                suggested_tag_evidence = CAST({suggestedTagEvidence} AS jsonb),
                suggested_category_id = {row.SuggestedCategoryId},
                suggested_category_evidence = CAST({suggestedCategoryEvidence} AS jsonb),
                selected_category_id = {row.SelectedCategoryId},
                category_decided = {row.CategoryDecided},
                updated_at = NOW()
            WHERE row_id = {row.RowId}
            """, cancellationToken);
    }

    private static async Task<(long OpenReviews, long UsedPayload)> QuotaUsageExcludingAsync(ArgusDbContext context,
                                                                                             Guid customerId,
                                                                                             Guid reviewId,
                                                                                             CancellationToken cancellationToken)
    {
        List<QuotaUsageRow> usage = await context.Database.SqlQuery<QuotaUsageRow>($"""
            SELECT COUNT(*) AS "OpenReviews", COALESCE(SUM(payload_bytes), 0) AS "UsedPayload"
            FROM import_reviews
            WHERE customer_id = {customerId}
              AND status = 'Prepared'
              AND expires_at > NOW()
              AND id <> {reviewId}
            """).ToListAsync(cancellationToken);
        QuotaUsageRow row = usage.Single();

        return (row.OpenReviews, row.UsedPayload);
    }

    private static async Task UpdateReviewSummaryAsync(ArgusDbContext context,
                                                       Guid reviewId,
                                                       int version,
                                                       RowCounts counts,
                                                       string summaryHash,
                                                       bool statementOverride,
                                                       long payloadBytes,
                                                       CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_reviews
            SET version = {version},
                summary_hash = {summaryHash},
                total_rows = {counts.TotalRows},
                imported_count = {counts.Imported},
                suppressed_count = {counts.Suppressed},
                skipped_count = {counts.Skipped},
                possible_duplicate_count = {counts.PossibleDuplicates},
                exact_override_count = {counts.ExactOverrides},
                statement_override = {statementOverride},
                statement_override_count = {(statementOverride ? 1 : 0)},
                payload_bytes = {payloadBytes},
                updated_at = NOW()
            WHERE id = {reviewId}
            """, cancellationToken);
    }

    private static async Task UpdateReviewAccountVersionAsync(ArgusDbContext context,
                                                              Guid reviewId,
                                                              long accountImportVersion,
                                                              CancellationToken cancellationToken)
    {
        await context.ImportReviews
            .Where(review => review.Id == reviewId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(review => review.AccountImportVersion, accountImportVersion),
                cancellationToken);
    }

    private static async Task<IReadOnlyList<ExistingRow>> QueryExistingAsync(ArgusDbContext context,
                                                                             Guid customerId,
                                                                             Guid accountId,
                                                                             Func<IQueryable<Transaction>, IQueryable<Transaction>> filter,
                                                                             CancellationToken cancellationToken)
    {
        IQueryable<Transaction> query = context.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.CustomerId == customerId && transaction.FinancialAccountId == accountId);
        List<ExistingRow> rows = await filter(query)
            .Take(20_001)
            .Select(transaction => new ExistingRow(
                transaction.Id,
                transaction.IdentityKey,
                transaction.OccurrenceIndex,
                transaction.TransactionDate,
                (long)(transaction.Amount * 100m),
                transaction.NormalizedDescription,
                transaction.Description,
                transaction.SourceIdNamespace,
                transaction.SourceIdValue,
                transaction.SourceType,
                transaction.DescriptionUnavailable,
                transaction.DescriptionProvenance,
                transaction.StatementImportId,
                transaction.Version))
            .ToListAsync(cancellationToken);
        if (rows.Count > 20_000)
        {
            throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        }

        return rows;
    }

    private static void EnsureEditable(ImportReviewSummaryRecord summary, int expectedVersion)
    {
        if (summary.Status == "Expired" || summary.ExpiresAt <= DateTime.UtcNow)
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewExpired);
        }
        if (summary.Status != "Prepared")
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (summary.Version != expectedVersion)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }
    }

    private static bool IsSuppressedRow(ImportReviewRowRecord row) =>
        row.DuplicateState is "suppressed" or "suppressed_within_file";

    /// <summary>
    /// New reviews start with unusable rows excluded: invalid rows would block
    /// commit, and exact duplicates are already suppressed. The customer can
    /// untick either decision.
    /// </summary>
    private static bool DefaultsToSkipped(ImportReviewRowRecord row) =>
        row.ValidationCodes.Length > 0 || IsSuppressedRow(row);

    /// <summary>
    /// Applies the initial review decisions. A default-skipped repeat is stored
    /// with an explicit per-row skip state so it no longer counts as an
    /// unresolved group.
    /// </summary>
    private static ImportReviewRowRecord WithReviewDefaults(ImportReviewRowRecord row)
    {
        bool skip = DefaultsToSkipped(row);

        return row with
        {
            SelectedCategoryId = row.SuggestedCategoryId,
            CategoryDecided = false,
            Skip = skip,
            WithinFileState = row.WithinFileGroup is not null && skip ? "skip" : row.WithinFileState,
        };
    }

    private static RowCounts CountRows(IReadOnlyList<ImportReviewRowRecord> rows)
    {
        int imported = 0;
        int suppressed = 0;
        int possibleDuplicates = 0;
        int exactOverrides = 0;
        foreach (var row in rows)
        {
            bool isSuppressed = IsSuppressedRow(row);
            if (row.Skip)
            {
                if (isSuppressed && row.Reconciliation?.Action != "skip")
                {
                    suppressed++;
                }
                continue;
            }
            if (row.ReplaceTransactionId is not null || row.Reconciliation?.Action == "match")
            {
                suppressed++;
                continue;
            }

            if (isSuppressed && !row.Override)
            {
                suppressed++;
                continue;
            }
            if (row.TransactionDate is not null && row.AmountCents is not null)
            {
                imported++;
            }
            if (isSuppressed && row.Override)
            {
                exactOverrides++;
            }
            if (row.NearCandidateTotal > 0 || row.DuplicateReasons.Contains("stable_id_changed"))
            {
                possibleDuplicates++;
            }
        }
        int total = rows.Count;
        int skipped = total - imported - suppressed;

        return new RowCounts(total, imported, suppressed, skipped, possibleDuplicates, exactOverrides);
    }

    private static int CountCategorised(IReadOnlyList<ImportReviewRowRecord> rows) =>
        rows.Count(row =>
            !row.Skip &&
            row.Reconciliation?.Action != "match" &&
            row.ReplaceTransactionId is null &&
            row.TransactionDate is not null &&
            row.AmountCents is not null &&
            (row.DuplicateState is not ("suppressed" or "suppressed_within_file") || row.Override) &&
            row.SelectedCategoryId is not null);

    private static int CountDescriptionDecisions(IReadOnlyList<ImportReviewRowRecord> rows) =>
        rows.Count(row =>
            !row.Skip &&
            !row.KeepWithoutDescription &&
            row.EnteredDescription is null &&
            row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal));

    private static int CountAmbiguousMatches(IReadOnlyList<ImportReviewRowRecord> rows) =>
        rows.Count(row => row.AmbiguousMatchPending);

    private static bool IsValidReplacementTarget(ImportReviewRowRecord row, Guid replaceTransactionId)
    {
        if (!row.HasAmbiguousDescriptionMatch ||
            (row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal) &&
             row.EnteredDescription is null))
        {
            return false;
        }

        string target = replaceTransactionId.ToString();
        ImportNearCandidateRecord? candidate = row.NearCandidates.FirstOrDefault(candidate =>
            string.Equals(candidate.Source, "existing", StringComparison.Ordinal) &&
            string.Equals(candidate.CandidateId, target, StringComparison.Ordinal) &&
            candidate.ExistingDescriptionUnavailable &&
            candidate.ExistingDescriptionReplaceable &&
            candidate.Reasons.Contains(AmbiguousDescriptionMatch, StringComparer.Ordinal));

        return candidate is not null &&
               !string.Equals(row.Description, candidate.Description, StringComparison.Ordinal);
    }

    private static async Task<bool> IsValidReplacementTargetAsync(ArgusDbContext context,
                                                                  Guid customerId,
                                                                  Guid accountId,
                                                                  string sourceKind,
                                                                  ImportReviewRowRecord row,
                                                                  Guid replaceTransactionId,
                                                                  CancellationToken cancellationToken)
    {
        if (!IsValidReplacementTarget(row, replaceTransactionId))
        {
            return false;
        }

        return await context.Transactions
            .AsNoTracking()
            .AnyAsync(transaction =>
                transaction.CustomerId == customerId &&
                transaction.FinancialAccountId == accountId &&
                transaction.Id == replaceTransactionId &&
                transaction.SourceType == sourceKind &&
                transaction.DescriptionUnavailable &&
                transaction.DescriptionProvenance == "unavailable",
                cancellationToken);
    }

    private static string ComputeSummaryHash(Guid reviewId,
                                             int version,
                                             IReadOnlyList<ImportReviewRowRecord> rows,
                                             RowCounts counts,
                                             bool statementOverride)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> length = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Add("summary-v1");
        Add(reviewId.ToString("N"));
        Add(version.ToString(CultureInfo.InvariantCulture));
        Add(statementOverride ? "1" : "0");
        Add(counts.TotalRows.ToString(CultureInfo.InvariantCulture));
        Add(counts.Imported.ToString(CultureInfo.InvariantCulture));
        Add(counts.Suppressed.ToString(CultureInfo.InvariantCulture));
        Add(counts.Skipped.ToString(CultureInfo.InvariantCulture));
        Add(counts.PossibleDuplicates.ToString(CultureInfo.InvariantCulture));
        Add(counts.ExactOverrides.ToString(CultureInfo.InvariantCulture));
        foreach (var row in rows.OrderBy(row => row.RowId))
        {
            Add(row.RowId.ToString("N"));
            if (row.Reconciliation is not null)
            {
                Add(StateJson(row)!);
                Add(string.Join(',', row.MatchingTransactionIds));
            }
            Add(row.Skip ? "1" : "0");
            Add(row.Override ? "1" : "0");
            Add(row.ReplaceTransactionId?.ToString("N") ?? string.Empty);
            Add(row.KeepWithoutDescription ? "1" : "0");
            Add(row.WithinFileState);
            Add(row.DuplicateState);
            Add(string.Join(',', row.DuplicateReasons.Order(StringComparer.Ordinal)));
            Add(string.Join(',', row.SelectedTagIds.Order()));
            Add(row.SelectedCategoryId?.ToString("N") ?? string.Empty);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static long EstimatePayload(ParsedStatement parsed, ParserConfig config, IReadOnlyList<ImportReviewRowRecord>? rows = null)
    {
        long bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(config, _storageJson));
        foreach (var row in parsed.Rows)
        {
            bytes += Encoding.UTF8.GetByteCount(row.Description);
            bytes += Encoding.UTF8.GetByteCount(row.NormalizedDescription);
            bytes += JsonSerializer.Serialize(row.RawValues, _storageJson).Length;
            bytes += JsonSerializer.Serialize(row.ValidationCodes, _storageJson).Length;
            bytes += JsonSerializer.Serialize(row.Warnings, _storageJson).Length;
        }
        if (rows is not null)
        {
            bytes += Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(rows, _storageJson));
        }

        return bytes;
    }

    // --- Commit and terminal lifecycle -------------------------------------

    public Task<ImportCommitResult> CommitReviewAsync(FinanceAuthority authority,
                                                      Guid reviewId,
                                                      int expectedVersion,
                                                      string confirmedSummaryHash,
                                                      CancellationToken cancellationToken = default) =>
        CommitReviewAsync(authority, reviewId, expectedVersion, confirmedSummaryHash, null, cancellationToken);

    internal async Task<ImportCommitResult> CommitReviewAsync(FinanceAuthority authority,
                                                              Guid reviewId,
                                                              int expectedVersion,
                                                              string confirmedSummaryHash,
                                                              BackendObservation? observation,
                                                              CancellationToken cancellationToken)
    {
        Guid customerId = authority.CustomerId;
        await using var scope = await CustomerDbScope.OpenExclusiveAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        // A denied commit must not seed finance data. Prove the operation
        // belongs to this customer before category initialization; the normal
        // lock-order rechecks below still establish commit authority.
        if (!await OwnedOperationExistsAsync(context, customerId, reviewId, cancellationToken))
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }

        await CategoryDefaults.EnsureSeededAsync(context, customerId, customerLocked: true, cancellationToken);
        string requestDigest = Digest($"commit-v1|{expectedVersion}|{confirmedSummaryHash}");

        // A receipt is the truth after a lost response, including after the
        // review payload has been purged. Resolve the account from the receipt
        // before looking for the review.
        var receiptAccountId = await ReceiptAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (receiptAccountId is not null)
        {
            _ = await LockAccountAsync(context, customerId, receiptAccountId.Value, cancellationToken);
            var replay = await ReplayReceiptAsync(context, customerId, reviewId, requestDigest, cancellationToken);
            await scope.CommitAsync(cancellationToken);
            observation?.Import(ImportMilestone.ReceiptReplay);
            return replay;
        }

        var accountId = await ReviewAccountIdAsync(context, customerId, reviewId, cancellationToken);
        if (accountId is null)
        {
            var lateReceiptAccount = await ReceiptAccountIdAsync(context, customerId, reviewId, cancellationToken);
            if (lateReceiptAccount is not null)
            {
                _ = await LockAccountAsync(context, customerId, lateReceiptAccount.Value, cancellationToken);
                var replay = await ReplayReceiptAsync(context, customerId, reviewId, requestDigest, cancellationToken);
                await scope.CommitAsync(cancellationToken);
                observation?.Import(ImportMilestone.ReceiptReplay);
                return replay;
            }
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        var account = await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);

        // Re-check under the account lock in case a receipt appeared while this
        // request waited for the account.
        var racedReceipt = await ReadReceiptAsync(
            context, customerId, reviewId, false, cancellationToken);
        if (racedReceipt is not null)
        {
            var replay = await ReplayReceiptAsync(context, customerId, reviewId, requestDigest, cancellationToken);
            await scope.CommitAsync(cancellationToken);
            observation?.Import(ImportMilestone.ReceiptReplay);
            return replay;
        }

        var review = await ReadReviewHeaderAsync(context, customerId, reviewId, true, cancellationToken);
        if (review is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (review.Status == "Expired")
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewExpired);
        }
        await ThrowIfCommitExpiredAsync(context, review.ExpiresAt, cancellationToken);
        if (review.Status != "Prepared")
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (review.Version != expectedVersion || review.SummaryHash != confirmedSummaryHash)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }
        if (review.AccountImportVersion != account.ImportVersion)
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);
        }
        if (account.IsArchived)
        {
            throw new ImportStoreException(ImportErrorCodes.AccountArchived);
        }
        if (!string.Equals(account.Currency, "ZAR", StringComparison.Ordinal))
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }

        var rows = await ReadReviewRowsAsync(context, reviewId, 1, int.MaxValue, descending: false, possibleDuplicatesOnly: false, untaggedOnly: false, repeatsInFileOnly: false, excludePossibleDuplicates: false, description: null, cancellationToken: cancellationToken);
        if (rows.Any(row => row.ValidationCodes.Length > 0 && !row.Skip))
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRows);
        }
        if (rows.Any(row => !row.Skip &&
                           !row.KeepWithoutDescription &&
                           row.EnteredDescription is null &&
                           row.Warnings.Contains(ValidationCodes.DescriptionUnavailable, StringComparer.Ordinal)))
        {
            throw new ImportStoreException(ImportErrorCodes.DescriptionDecisionRequired);
        }
        if (rows.Any(row => row.AmbiguousMatchPending))
        {
            throw new ImportStoreException(ImportErrorCodes.DuplicateDecisionRequired);
        }
        if (rows.Any(row => row.WithinFileState == "pending" && !row.Skip))
        {
            throw new ImportStoreException(ImportErrorCodes.DuplicateDecisionRequired);
        }
        if (rows.Any(row => row.Skip && row.Override))
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }
        await CheckGraphAsync(context, customerId, review, rows, cancellationToken);
        var validRows = rows.Where(row => row.TransactionDate is not null && row.AmountCents is not null).ToList();
        if (validRows.Count == 0 || validRows.All(row => row.Skip && (!IsSuppressedRow(row) || row.Reconciliation?.Action == "skip")))
        {
            throw new ImportStoreException(ImportErrorCodes.NoIncludedRows);
        }
        var included = rows.Where(row =>
            !row.Skip &&
            row.Reconciliation?.Action != "match" &&
            row.ReplaceTransactionId is null &&
            (row.DuplicateState is not ("suppressed" or "suppressed_within_file") || row.Override)).ToList();
        var replacementRows = rows.Where(row => !row.Skip && row.ReplaceTransactionId is not null).ToList();
        if (replacementRows.Select(row => row.ReplaceTransactionId).Distinct().Count() != replacementRows.Count)
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }
        foreach (ImportReviewRowRecord replacementRow in replacementRows)
        {
            if (replacementRow.ReplaceTransactionId is not Guid target ||
                !await IsValidReplacementTargetAsync(
                    context,
                    customerId,
                    accountId.Value,
                    review.SourceKind,
                    replacementRow,
                    target,
                    cancellationToken))
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }
        }
        if (included.Any(row => row.TransactionDate is null || row.AmountCents is null))
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRows);
        }

        var counts = CountRows(rows);
        if (counts.TotalRows != review.TotalRows ||
            counts.Imported != review.ImportedCount ||
            counts.Suppressed != review.SuppressedCount ||
            counts.Skipped != review.SkippedCount ||
            counts.PossibleDuplicates != review.PossibleDuplicateCount ||
            counts.ExactOverrides != review.ExactOverrideCount)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }

        var categoryId = await FindSystemCategoryAsync(context, customerId, cancellationToken);
        if (categoryId is null)
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }

        var tagIds = included.SelectMany(row => row.SelectedTagIds).Distinct().OrderBy(id => id).ToArray();
        if (tagIds.Length > 0 && !await TagsAvailableAsync(context, customerId, tagIds, cancellationToken))
        {
            throw new ImportStoreException(ImportErrorCodes.TagUnavailable);
        }
        _faults.OnStep("tags_validated");

        var selectedCategoryIds = included
            .Where(row => row.SelectedCategoryId is not null)
            .Select(row => row.SelectedCategoryId!.Value)
            .Distinct()
            .Order()
            .ToArray();
        if (selectedCategoryIds.Length > 0 &&
            !await CategoriesSelectableAsync(context, customerId, selectedCategoryIds, cancellationToken))
        {
            throw new ImportStoreException(ImportErrorCodes.CategoryUnavailable);
        }

        await ThrowIfCommitExpiredAsync(context, review.ExpiresAt, cancellationToken);

        var fingerprintMatches = await FingerprintMatchesAsync(context, customerId, accountId.Value, review.StatementFingerprint, cancellationToken);
        if (fingerprintMatches.Count > 0 && !review.StatementOverride)
        {
            throw new StatementRepeatException(fingerprintMatches);
        }
        int fingerprintOccurrence = await NextFingerprintOccurrenceAsync(context, customerId, accountId.Value, review.StatementFingerprint, cancellationToken);

        var statementId = Guid.NewGuid();
        string label = BuildStatementLabel(review);
        string overrideSummary = JsonSerializer.Serialize(new
        {
            exact_row_ids = rows
                .Where(row => row.DuplicateState is "suppressed" or "suppressed_within_file")
                .Where(row => row.Override)
                .Select(row => row.RowId)
                .ToArray(),
            exact_count = counts.ExactOverrides,
            statement_override = review.StatementOverride,
        }, _storageJson);
        var createdAt = DateTime.UtcNow;
        await ApplyDescriptionReplacementsAsync(
            context, customerId, accountId.Value, review.SourceKind, replacementRows, createdAt, cancellationToken);

        context.StatementImports.Add(new StatementImport
        {
            Id = statementId,
            CustomerId = customerId,
            FinancialAccountId = accountId.Value,
            SourceType = review.SourceKind,
            StatementLabel = label,
            SourceFilename = review.SourceFilename,
            StatementFingerprint = review.StatementFingerprint,
            StartDate = review.StartDate!.Value,
            EndDate = review.EndDate!.Value,
            TotalRows = counts.TotalRows,
            ImportedCount = counts.Imported,
            SuppressedCount = counts.Suppressed,
            SkippedCount = counts.Skipped,
            Version = 1,
            FingerprintOccurrence = fingerprintOccurrence,
            DuplicatePolicyVersion = ImportLimits.DuplicatePolicyVersion,
            PossibleDuplicateCount = counts.PossibleDuplicates,
            ExactOverrideCount = counts.ExactOverrides,
            StatementOverrideCount = review.StatementOverride ? 1 : 0,
            OverrideSummary = JsonDocument.Parse(overrideSummary),
            ReconciliationCounts = review.Reconciliation == null ? null : ToJsonDocument(review.Reconciliation),
            IsHidden = false,
            HiddenAt = null,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        });
        await context.SaveChangesAsync(cancellationToken);
        _faults.OnStep("statement_inserted");

        string[] identityKeys = included.Select(ComputeIdentityKey).Distinct(StringComparer.Ordinal).ToArray();
        var maxOccurrences = await MaxOccurrencesAsync(context, customerId, accountId.Value, identityKeys, cancellationToken);
        var nextOccurrence = maxOccurrences.ToDictionary(pair => pair.Key, pair => pair.Value + 1, StringComparer.Ordinal);
        var transactionTags = new List<(Guid TransactionId, Guid[] TagIds)>(included.Count);
        foreach (ImportReviewRowRecord[] batch in included.Chunk(TransactionInsertBatchSize))
        {
            await InsertTransactionBatchAsync(
                context, batch, nextOccurrence, transactionTags, customerId, accountId.Value, statementId, review.SourceKind, categoryId.Value, createdAt, cancellationToken);
        }
        _faults.OnStep("transactions_inserted");

        var links = transactionTags.SelectMany(pair => pair.TagIds.Select(tagId => (pair.TransactionId, TagId: tagId))).ToArray();
        foreach (var batch in links.Chunk(TagLinkInsertBatchSize))
        {
            await InsertTagLinkBatchAsync(context, batch, customerId, createdAt, cancellationToken);
        }
        _faults.OnStep("tag_links_inserted");
        await SaveDecisionsAsync(context, customerId, accountId.Value, statementId, rows, cancellationToken);
        _faults.OnStep("reconciliation_saved");

        string resultJson = JsonSerializer.Serialize(new
        {
            statement_import_id = statementId,
            total_rows = counts.TotalRows,
            imported_count = counts.Imported,
            suppressed_count = counts.Suppressed,
            skipped_count = counts.Skipped,
            possible_duplicate_count = counts.PossibleDuplicates,
            exact_override_count = counts.ExactOverrides,
            statement_override_count = review.StatementOverride ? 1 : 0,
        }, _storageJson);
        context.ImportCommitReceipts.Add(new ImportCommitReceipt
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            OperationId = reviewId,
            FinancialAccountId = accountId.Value,
            RequestDigest = requestDigest,
            State = "Committed",
            StatementImportId = statementId,
            Result = JsonDocument.Parse(resultJson),
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        });
        await context.SaveChangesAsync(cancellationToken);
        _faults.OnStep("receipt_inserted");

        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE financial_accounts
            SET import_version = import_version + 1, updated_at = NOW()
            WHERE customer_id = {customerId} AND id = {accountId.Value}
            """, cancellationToken);

        await context.ImportReviewRows
            .Where(row => row.ReviewId == reviewId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.ImportReviews
            .Where(review => review.CustomerId == customerId && review.Id == reviewId)
            .ExecuteDeleteAsync(cancellationToken);

        var summary = await ReadStatementSummaryAsync(context, customerId, statementId, cancellationToken) ?? throw new ImportStoreException(ImportErrorCodes.NotFound);
        _faults.OnStep("before_commit");
        await ThrowIfCommitExpiredAsync(context, review.ExpiresAt, cancellationToken);
        try
        {
            await scope.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or (NpgsqlException and not PostgresException))
        {
            // Without a returned commit acknowledgement, no first commit can be
            // established here. The receipt remains the business authority.
            observation?.CommitUncertain();
            throw;
        }

        observation?.Import(ImportMilestone.FirstCommit);
        _faults.OnStep("after_commit_before_response");

        return new ImportCommitResult(summary, false);
    }

    private static async Task ThrowIfCommitExpiredAsync(ArgusDbContext context,
                                                        DateTime expiresAt,
                                                        CancellationToken cancellationToken)
    {
        bool expired = await context.Database
            .SqlQuery<bool>($$"""
                SELECT clock_timestamp() >= {{expiresAt}} AS "Value"
                """)
            .SingleAsync(cancellationToken);
        if (expired)
        {
            throw new ImportStoreException(ImportErrorCodes.ReviewExpired);
        }
    }

    private static async Task<ImportCommitResult> ReplayReceiptAsync(ArgusDbContext context,
                                                                     Guid customerId,
                                                                     Guid reviewId,
                                                                     string requestDigest,
                                                                     CancellationToken cancellationToken)
    {
        var receipt = await ReadReceiptAsync(context, customerId, reviewId, true, cancellationToken) ?? throw new ImportStoreException(ImportErrorCodes.NotFound);
        if (receipt.State == "Deleted")
        {
            throw new ImportStoreException(ImportErrorCodes.ImportDeleted);
        }
        if (receipt.RequestDigest != requestDigest)
        {
            throw new ImportStoreException(ImportErrorCodes.IdempotencyConflict);
        }
        var summary = await ReadStatementSummaryAsync(context, customerId, receipt.StatementImportId!.Value, cancellationToken) ?? throw new ImportStoreException(ImportErrorCodes.NotFound);

        return new ImportCommitResult(summary, true);
    }

    /// <summary>
    /// Returns the most recently committed statements for one owned account and
    /// source format. FNB CSV and ZIP share a format family so the upload screen
    /// shows the last FNB coverage regardless of which archive form was used.
    /// </summary>
    public async Task<IReadOnlyList<ImportPreviousStatement>> ListPreviousStatementsAsync(FinanceAuthority authority,
                                                                                          Guid financialAccountId,
                                                                                          string sourceType,
                                                                                          int limit,
                                                                                          CancellationToken cancellationToken = default)
    {
        if (!StatementSourceKinds.TryParse(sourceType, out StatementSourceKind sourceKind))
        {
            return [];
        }

        string[] sourceTypes = sourceKind switch
        {
            StatementSourceKind.Fnb => ["fnb_csv", "fnb_zip"],
            StatementSourceKind.StandardBankPdf => ["standard_bank_pdf"],
            StatementSourceKind.FnbCreditCardPdf => ["fnb_credit_card_pdf"],
            StatementSourceKind.FnbChequePdf => ["fnb_cheque_pdf"],
            _ => ["generic_csv"],
        };
        int boundedLimit = Math.Clamp(limit, 1, 10);
        Guid customerId = authority.CustomerId;

        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        List<ImportPreviousStatement> statements = await scope.Context.StatementImports
            .AsNoTracking()
            .Where(statement => statement.CustomerId == customerId &&
                                statement.FinancialAccountId == financialAccountId &&
                                sourceTypes.Contains(statement.SourceType))
            .OrderByDescending(statement => statement.CreatedAt)
            .ThenByDescending(statement => statement.Id)
            .Take(boundedLimit)
            .Select(statement => new ImportPreviousStatement(
                statement.Id,
                statement.SourceType,
                statement.StartDate,
                statement.EndDate,
                statement.SourceFilename,
                statement.CreatedAt))
            .ToListAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return statements;
    }

    public async Task<ImportHistoryPage> ListHistoryAsync(FinanceAuthority authority,
                                                          Guid? accountId,
                                                          string? state,
                                                          string? cursor,
                                                          int limit,
                                                          CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        limit = Math.Clamp(limit, 1, 100);
        state = state is "visible" or "hidden" ? state : "all";
        DateTime? cursorCreated = null;
        Guid? cursorId = null;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            (cursorCreated, cursorId) = DecodeCursor(cursor);
        }

        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;
        List<StatementSummaryRow> rows = await context.Database
            .SqlQueryRaw<StatementSummaryRow>(
                HistorySql,
                customerId,
                (object)(accountId ?? (object)DBNull.Value),
                state,
                (object)(cursorCreated ?? (object)DBNull.Value),
                (object)(cursorId ?? (object)DBNull.Value),
                limit + 1)
            .ToListAsync(cancellationToken);
        var items = rows.Select(ToStatementSummary).ToList();
        if (items.Count <= limit)
        {
            await scope.CommitAsync(cancellationToken);
            return new ImportHistoryPage(items, null);
        }

        items.RemoveAt(items.Count - 1);
        await scope.CommitAsync(cancellationToken);

        return new ImportHistoryPage(items, EncodeCursor(items[^1].CreatedAt, items[^1].Id));
    }

    public async Task<ImportStatementDetail> GetStatementAsync(FinanceAuthority authority,
                                                               Guid statementId,
                                                               int page,
                                                               int pageSize,
                                                               CancellationToken cancellationToken = default,
                                                               int evidencePage = 1)
    {
        Guid customerId = authority.CustomerId;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, ImportLimits.MaxPageSize);
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;
        var summary = await ReadStatementSummaryAsync(context, customerId, statementId, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }

        long expectedTransactionCount = await context.Transactions
            .LongCountAsync(
                transaction => transaction.CustomerId == customerId && transaction.StatementImportId == statementId,
                cancellationToken);
        var rows = await ReadStatementRowsAsync(context, customerId, statementId, page, pageSize, cancellationToken);
        if (evidencePage is < 1 or > 1000) throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        ActiveEvidence[] evidence = await (from d in context.StatementReconciliations.AsNoTracking()
                                           join t in context.Transactions.AsNoTracking() on d.TargetTransactionId equals t.Id into matches
                                           from target in matches.DefaultIfEmpty()
                                           where d.CustomerId == customerId && d.SupportingImportId == statementId
                                           orderby d.SourceSlot
                                           select new ActiveEvidence(d.SourceSlot, d.Decision, d.SupportingDate, d.TargetTransactionId, (Guid?)target.StatementImportId, (DateOnly?)target.TransactionDate))
            .Skip((evidencePage - 1) * 20).Take(20).ToArrayAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);

        return new ImportStatementDetail(summary, rows, page, pageSize, expectedTransactionCount, evidence, evidencePage);
    }

    public async Task<ImportStatementSummary> SetStatementVisibilityAsync(FinanceAuthority authority,
                                                                          Guid statementId,
                                                                          bool hidden,
                                                                          int expectedVersion,
                                                                          long expectedTransactionCount,
                                                                          bool confirm,
                                                                          CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!confirm)
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }
        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;
        var accountId = await StatementAccountIdAsync(context, customerId, statementId, cancellationToken);
        if (accountId is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);
        var summary = await LockStatementAsync(context, customerId, statementId, cancellationToken);
        if (summary is null)
        {
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (summary.Version != expectedVersion)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }
        long count = await StatementTransactionCountAsync(context, customerId, statementId, cancellationToken);
        if (count != expectedTransactionCount)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }
        if (summary.IsHidden == hidden)
        {
            await scope.CommitAsync(cancellationToken);
            return summary;
        }
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE statement_imports
            SET is_hidden = {hidden},
                hidden_at = CASE WHEN {hidden} THEN NOW() ELSE NULL END,
                version = version + 1,
                updated_at = NOW()
            WHERE customer_id = {customerId} AND id = {statementId}
            """, cancellationToken);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE transactions
            SET version = version + 1, updated_at = NOW()
            WHERE customer_id = {customerId} AND statement_import_id = {statementId}
            """, cancellationToken);
        var updated = await ReadStatementSummaryAsync(context, customerId, statementId, cancellationToken) ?? throw new ImportStoreException(ImportErrorCodes.NotFound);
        await scope.CommitAsync(cancellationToken);

        return updated;
    }

    public async Task<ImportDeleteResult> DeleteStatementAsync(FinanceAuthority authority,
                                                               Guid statementId,
                                                               int expectedVersion,
                                                               long expectedTransactionCount,
                                                               bool confirm,
                                                               CancellationToken cancellationToken = default)
    {
        Guid customerId = authority.CustomerId;
        if (!confirm)
        {
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }
        string deletionDigest = Digest($"delete-v1|{expectedVersion}|{expectedTransactionCount}|true");

        await using var scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, cancellationToken);
        var context = scope.Context;

        var accountId = await StatementAccountIdAsync(context, customerId, statementId, cancellationToken);
        if (accountId is not null)
        {
            await LockAccountAsync(context, customerId, accountId.Value, cancellationToken);
        }

        var statement = await LockStatementAsync(context, customerId, statementId, cancellationToken);
        if (statement is null)
        {
            var tombstone = await ReadDeletionReceiptAsync(context, customerId, statementId, cancellationToken);
            if (tombstone is not null && tombstone.DeletionDigest == deletionDigest && tombstone.DeletionExpectedCount == expectedTransactionCount)
            {
                await scope.CommitAsync(cancellationToken);
                return new ImportDeleteResult(true, expectedTransactionCount);
            }
            throw new ImportStoreException(ImportErrorCodes.NotFound);
        }
        if (statement.Version != expectedVersion)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }
        long count = await StatementTransactionCountAsync(context, customerId, statementId, cancellationToken);
        if (count != expectedTransactionCount)
        {
            throw new ImportStoreException(ImportErrorCodes.VersionConflict);
        }

        await context.Transactions
            .Where(transaction => transaction.CustomerId == customerId && transaction.StatementImportId == statementId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.StatementImports
            .Where(statement => statement.CustomerId == customerId && statement.Id == statementId)
            .ExecuteDeleteAsync(cancellationToken);

        var receipt = await ReadReceiptByStatementAsync(context, customerId, statementId, cancellationToken);
        string resultJson = JsonSerializer.Serialize(new { statement_import_id = statementId, deleted = true, deleted_transaction_count = count, }, _storageJson);
        if (receipt is null)
        {
            // The legacy fallback predates commit receipts and must keep the
            // database clock, exactly as the pre-conversion INSERT did.
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO import_commit_receipts (
                    id, customer_id, operation_id, financial_account_id, request_digest,
                    state, statement_import_id, result, deletion_digest, deletion_expected_count,
                    created_at, updated_at)
                VALUES (
                    {Guid.NewGuid()}, {customerId}, {statementId}, {statement.FinancialAccountId}, {deletionDigest},
                    'Deleted', {statementId}, CAST({resultJson} AS jsonb), {deletionDigest}, {count},
                    NOW(), NOW())
                """, cancellationToken);
        }
        else
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE import_commit_receipts
                SET state = 'Deleted',
                    result = CAST({resultJson} AS jsonb),
                    deletion_digest = {deletionDigest},
                    deletion_expected_count = {count},
                    updated_at = NOW()
                WHERE id = {receipt.Id}
                """, cancellationToken);
        }
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE financial_accounts
            SET import_version = import_version + 1, updated_at = NOW()
            WHERE customer_id = {customerId} AND id = {statement.FinancialAccountId}
            """, cancellationToken);

        await scope.CommitAsync(cancellationToken);

        return new ImportDeleteResult(true, count);
    }

    public async Task CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Database
            .SqlQueryRaw<string>("SELECT argus_cleanup_import_reviews()::text AS \"Value\"")
            .SingleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // --- Receipt, statement, and row helpers --------------------------------

    /// <summary>
    /// Resolves whether a commit operation is already owned by the caller
    /// before any category seeding occurs. A prepared review or a retained
    /// receipt both establish ownership; anything else must return the same
    /// 404 as an unknown operation.
    /// </summary>
    private static async Task<bool> OwnedOperationExistsAsync(ArgusDbContext context,
                                                              Guid customerId,
                                                              Guid operationId,
                                                              CancellationToken cancellationToken)
    {
        bool reviewExists = await context.ImportReviews
            .AnyAsync(review => review.CustomerId == customerId && review.Id == operationId, cancellationToken);
        if (reviewExists)
        {
            return true;
        }

        return await context.ImportCommitReceipts
            .AnyAsync(receipt => receipt.CustomerId == customerId && receipt.OperationId == operationId, cancellationToken);
    }

    private static async Task<Guid?> ReceiptAccountIdAsync(ArgusDbContext context,
                                                           Guid customerId,
                                                           Guid operationId,
                                                           CancellationToken cancellationToken)
    {
        return await context.ImportCommitReceipts
            .Where(receipt => receipt.CustomerId == customerId && receipt.OperationId == operationId)
            .Select(receipt => (Guid?)receipt.FinancialAccountId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<ReceiptRecord?> ReadReceiptAsync(ArgusDbContext context,
                                                               Guid customerId,
                                                               Guid operationId,
                                                               bool forUpdate,
                                                               CancellationToken cancellationToken)
    {
        const string receiptSql = """
            SELECT id AS "Id", customer_id AS "CustomerId", operation_id AS "OperationId",
                   financial_account_id AS "FinancialAccountId", request_digest AS "RequestDigest",
                   state AS "State", statement_import_id AS "StatementImportId", result::text AS "ResultJson",
                   deletion_digest AS "DeletionDigest", deletion_expected_count AS "DeletionExpectedCount"
            FROM import_commit_receipts
            WHERE customer_id = {0} AND operation_id = {1}
            """;
        string sql = forUpdate ? string.Concat(receiptSql, "\nFOR UPDATE") : receiptSql;
        List<ReceiptRow> rows = await context.Database
            .SqlQueryRaw<ReceiptRow>(sql, customerId, operationId)
            .ToListAsync(cancellationToken);

        return rows.SingleOrDefault() is { } row ? ToReceiptRecord(row) : null;
    }

    private static async Task<ReceiptRecord?> ReadDeletionReceiptAsync(ArgusDbContext context,
                                                                       Guid customerId,
                                                                       Guid statementId,
                                                                       CancellationToken cancellationToken)
    {
        List<ReceiptRow> rows = await context.Database.SqlQueryRaw<ReceiptRow>("""
            SELECT id AS "Id", customer_id AS "CustomerId", operation_id AS "OperationId",
                   financial_account_id AS "FinancialAccountId", request_digest AS "RequestDigest",
                   state AS "State", statement_import_id AS "StatementImportId", result::text AS "ResultJson",
                   deletion_digest AS "DeletionDigest", deletion_expected_count AS "DeletionExpectedCount"
            FROM import_commit_receipts
            WHERE customer_id = {0} AND statement_import_id = {1}
              AND state = 'Deleted'
            """, customerId, statementId).ToListAsync(cancellationToken);

        return rows.SingleOrDefault() is { } row ? ToReceiptRecord(row) : null;
    }

    private static async Task<ReceiptRecord?> ReadReceiptByStatementAsync(ArgusDbContext context,
                                                                          Guid customerId,
                                                                          Guid statementId,
                                                                          CancellationToken cancellationToken)
    {
        List<ReceiptRow> rows = await context.Database.SqlQueryRaw<ReceiptRow>("""
            SELECT id AS "Id", customer_id AS "CustomerId", operation_id AS "OperationId",
                   financial_account_id AS "FinancialAccountId", request_digest AS "RequestDigest",
                   state AS "State", statement_import_id AS "StatementImportId", result::text AS "ResultJson",
                   deletion_digest AS "DeletionDigest", deletion_expected_count AS "DeletionExpectedCount"
            FROM import_commit_receipts
            WHERE customer_id = {0} AND statement_import_id = {1}
            ORDER BY created_at DESC
            LIMIT 1
            """, customerId, statementId).ToListAsync(cancellationToken);

        return rows.SingleOrDefault() is { } row ? ToReceiptRecord(row) : null;
    }

    private static ReceiptRecord ToReceiptRecord(ReceiptRow row) => new(
        row.Id,
        row.CustomerId,
        row.OperationId,
        row.FinancialAccountId,
        row.RequestDigest,
        row.State,
        row.StatementImportId,
        row.ResultJson,
        row.DeletionDigest,
        row.DeletionExpectedCount);

    private static async Task<Guid?> StatementAccountIdAsync(ArgusDbContext context,
                                                             Guid customerId,
                                                             Guid statementId,
                                                             CancellationToken cancellationToken)
    {
        return await context.StatementImports
            .Where(statement => statement.CustomerId == customerId && statement.Id == statementId)
            .Select(statement => (Guid?)statement.FinancialAccountId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<ImportStatementSummary?> LockStatementAsync(ArgusDbContext context,
                                                                          Guid customerId,
                                                                          Guid statementId,
                                                                          CancellationToken cancellationToken)
    {
        List<StatementSummaryRow> rows = await context.Database
            .SqlQueryRaw<StatementSummaryRow>(StatementSummarySql + "\nFOR UPDATE", customerId, statementId)
            .ToListAsync(cancellationToken);

        return rows.SingleOrDefault() is { } row ? ToStatementSummary(row) : null;
    }

    private static async Task<long> StatementTransactionCountAsync(ArgusDbContext context,
                                                                   Guid customerId,
                                                                   Guid statementId,
                                                                   CancellationToken cancellationToken)
    {
        return await context.Transactions
            .LongCountAsync(
                transaction => transaction.CustomerId == customerId && transaction.StatementImportId == statementId,
                cancellationToken);
    }

    private static async Task<ImportStatementSummary?> ReadStatementSummaryAsync(ArgusDbContext context,
                                                                                 Guid customerId,
                                                                                 Guid statementId,
                                                                                 CancellationToken cancellationToken)
    {
        List<StatementSummaryRow> rows = await context.Database
            .SqlQueryRaw<StatementSummaryRow>(StatementSummarySql, customerId, statementId)
            .ToListAsync(cancellationToken);

        return rows.SingleOrDefault() is { } row ? ToStatementSummary(row) : null;
    }

    private static ImportStatementSummary ToStatementSummary(StatementSummaryRow row) => new(
        row.Id,
        row.FinancialAccountId,
        row.SourceType,
        row.StatementLabel,
        row.SourceFilename,
        row.StartDate,
        row.EndDate,
        row.TotalRows,
        row.ImportedCount,
        row.SuppressedCount,
        row.SkippedCount,
        row.PossibleDuplicateCount,
        row.ExactOverrideCount,
        row.StatementOverrideCount,
        row.IsHidden,
        row.Version,
        row.LiveHiddenCount,
        row.CreatedAt,
        row.UpdatedAt,
        ReadCounts(row.ReconciliationCounts),
        row.ActiveDecisions);

    private static async Task<IReadOnlyList<ImportStatementRowRecord>> ReadStatementRowsAsync(ArgusDbContext context,
                                                                                              Guid customerId,
                                                                                              Guid statementId,
                                                                                              int page,
                                                                                              int pageSize,
                                                                                              CancellationToken cancellationToken)
    {
        var rows = await (
            from transaction in context.Transactions.AsNoTracking()
            join statement in context.StatementImports
                on new { transaction.CustomerId, Id = transaction.StatementImportId } equals new { statement.CustomerId, Id = statement.Id }
            where transaction.CustomerId == customerId && transaction.StatementImportId == statementId
            orderby transaction.SourceRowNumber, transaction.Id
            select new
            {
                transaction.Id,
                transaction.SourceRowNumber,
                transaction.SourcePage,
                transaction.TransactionDate,
                transaction.Description,
                transaction.Amount,
                transaction.IsHiddenByUser,
                StatementHidden = statement.IsHidden,
            })
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        Guid[] ids = rows.Select(row => row.Id).ToArray();
        var tagRows = await (
            from link in context.TransactionMerchantTags.AsNoTracking()
            join tag in context.MerchantTags
                on new { link.CustomerId, Id = link.MerchantTagId } equals new { tag.CustomerId, Id = tag.Id }
            where link.CustomerId == customerId && ids.Contains(link.TransactionId)
            orderby tag.DisplayName, tag.Id
            select new { link.TransactionId, tag.Id, tag.DisplayName })
            .ToListAsync(cancellationToken);
        var tags = new Dictionary<Guid, List<ImportTagRecord>>();
        foreach (var tagRow in tagRows)
        {
            if (!tags.TryGetValue(tagRow.TransactionId, out List<ImportTagRecord>? list))
            {
                list = [];
                tags[tagRow.TransactionId] = list;
            }
            list.Add(new ImportTagRecord(tagRow.Id, tagRow.DisplayName));
        }

        return rows
            .Select(row => new ImportStatementRowRecord(
                row.Id,
                row.SourceRowNumber,
                row.SourcePage,
                row.TransactionDate,
                row.Description,
                (long)(row.Amount * 100m),
                row.IsHiddenByUser,
                row.StatementHidden || row.IsHiddenByUser,
                tags.GetValueOrDefault(row.Id) ?? []))
            .ToArray();
    }

    private static async Task<IReadOnlyList<(Guid Id, string[] Tokens)>> LoadActiveTagsAsync(ArgusDbContext context,
                                                                                             Guid customerId,
                                                                                             CancellationToken cancellationToken)
    {
        var rows = await context.MerchantTags
            .AsNoTracking()
            .Where(tag => tag.CustomerId == customerId && !tag.IsArchived)
            .OrderBy(tag => tag.NormalizedName)
            .ThenBy(tag => tag.Id)
            .Select(tag => new { tag.Id, tag.NormalizedName })
            .ToListAsync(cancellationToken);

        return rows
            .Select(tag => (tag.Id, tag.NormalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
    }

    private static async Task<Guid?> FindSystemCategoryAsync(ArgusDbContext context,
                                                             Guid customerId,
                                                             CancellationToken cancellationToken)
    {
        return await context.Categories
            .Where(category => category.CustomerId == customerId && category.IsSystem)
            .Select(category => (Guid?)category.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<bool> TagsAvailableAsync(ArgusDbContext context,
                                                       Guid customerId,
                                                       Guid[] tagIds,
                                                       CancellationToken cancellationToken)
    {
        List<Guid> available = await context.Database.SqlQuery<Guid>($"""
            SELECT id FROM merchant_tags
            WHERE customer_id = {customerId} AND id = ANY({tagIds}) AND is_archived = FALSE
            ORDER BY id
            FOR UPDATE
            """).ToListAsync(cancellationToken);

        return available.Count == tagIds.Length;
    }

    private static async Task<bool> CategorySelectableAsync(ArgusDbContext context,
                                                            Guid customerId,
                                                            Guid categoryId,
                                                            CancellationToken cancellationToken)
    {
        return await context.Categories
            .AnyAsync(
                category => category.CustomerId == customerId &&
                            category.Id == categoryId &&
                            !category.IsArchived &&
                            !category.IsSystem,
                cancellationToken);
    }

    private static async Task<bool> CategoriesSelectableAsync(ArgusDbContext context,
                                                              Guid customerId,
                                                              Guid[] categoryIds,
                                                              CancellationToken cancellationToken)
    {
        List<Guid> available = await context.Database.SqlQuery<Guid>($"""
            SELECT id FROM categories
            WHERE customer_id = {customerId} AND id = ANY({categoryIds})
              AND is_archived = FALSE AND is_system = FALSE
            ORDER BY id
            FOR SHARE
            """).ToListAsync(cancellationToken);

        return available.Count == categoryIds.Length;
    }

    private static async Task<IReadOnlyList<Guid>> FingerprintMatchesAsync(ArgusDbContext context,
                                                                           Guid customerId,
                                                                           Guid accountId,
                                                                           string fingerprint,
                                                                           CancellationToken cancellationToken)
    {
        return await context.StatementImports
            .AsNoTracking()
            .Where(statement => statement.CustomerId == customerId &&
                                statement.FinancialAccountId == accountId &&
                                statement.StatementFingerprint == fingerprint)
            .OrderBy(statement => statement.CreatedAt)
            .ThenBy(statement => statement.Id)
            .Select(statement => statement.Id)
            .ToListAsync(cancellationToken);
    }

    private static async Task<int> NextFingerprintOccurrenceAsync(ArgusDbContext context,
                                                                  Guid customerId,
                                                                  Guid accountId,
                                                                  string fingerprint,
                                                                  CancellationToken cancellationToken)
    {
        int? max = await context.StatementImports
            .Where(statement => statement.CustomerId == customerId &&
                                statement.FinancialAccountId == accountId &&
                                statement.StatementFingerprint == fingerprint)
            .MaxAsync(statement => (int?)statement.FingerprintOccurrence, cancellationToken);

        return (max ?? 0) + 1;
    }

    private static async Task ApplyDescriptionReplacementsAsync(ArgusDbContext context,
                                                                 Guid customerId,
                                                                 Guid accountId,
                                                                 string sourceKind,
                                                                 IReadOnlyList<ImportReviewRowRecord> replacementRows,
                                                                 DateTime updatedAt,
                                                                 CancellationToken cancellationToken)
    {
        foreach (ImportReviewRowRecord row in replacementRows)
        {
            Guid targetId = row.ReplaceTransactionId!.Value;
            string identityKey = ComputeIdentityKey(row);
            int updated = await context.Database.ExecuteSqlInterpolatedAsync($"""
                WITH next AS (
                    SELECT COALESCE(MAX(occurrence_index), 0) + 1 AS occurrence
                    FROM transactions
                    WHERE customer_id = {customerId}
                      AND financial_account_id = {accountId}
                      AND identity_key = {identityKey}
                      AND id <> {targetId}
                )
                UPDATE transactions
                SET description = {row.Description},
                    normalized_description = {row.NormalizedDescription},
                    description_unavailable = FALSE,
                    description_provenance = 'readable',
                    identity_key = {identityKey},
                    occurrence_index = (SELECT occurrence FROM next),
                    version = version + 1,
                    updated_at = {updatedAt}
                WHERE customer_id = {customerId}
                  AND financial_account_id = {accountId}
                  AND id = {targetId}
                  AND source_type = {sourceKind}
                  AND description_unavailable = TRUE
                  AND description_provenance = 'unavailable'
                """, cancellationToken);
            if (updated != 1)
            {
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            }
        }
    }

    private static async Task<Dictionary<string, int>> MaxOccurrencesAsync(ArgusDbContext context,
                                                                           Guid customerId,
                                                                           Guid accountId,
                                                                           string[] identityKeys,
                                                                           CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (identityKeys.Length == 0)
        {
            return result;
        }

        var rows = await context.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.CustomerId == customerId &&
                                  transaction.FinancialAccountId == accountId &&
                                  identityKeys.Contains(transaction.IdentityKey))
            .GroupBy(transaction => transaction.IdentityKey)
            .Select(group => new { IdentityKey = group.Key, MaxIndex = group.Max(transaction => transaction.OccurrenceIndex) })
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            result[row.IdentityKey] = row.MaxIndex;
        }

        return result;
    }

    private static string ComputeIdentityKey(ImportReviewRowRecord row) => StatementIdentity.ComputeIdentityKey(row.TransactionDate!.Value, row.AmountCents!.Value, row.NormalizedDescription);

    private static string BuildStatementLabel(ImportReviewSummaryRecord review) => $"Statement {review.StartDate!.Value:yyyy-MM-dd} to {review.EndDate!.Value:yyyy-MM-dd}";

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string EncodeCursor(DateTime createdAt, Guid id) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{createdAt:O}|{id}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTime? CreatedAt, Guid? Id) DecodeCursor(string cursor)
    {
        try
        {
            string padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            string text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            int separator = text.IndexOf('|');
            if (separator <= 0 || !DateTime.TryParse(text[..separator], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt) || !Guid.TryParse(text[(separator + 1)..], out var id))
            {
                return (null, null);
            }

            return (createdAt, id);
        }
        catch
        {
            return (null, null);
        }
    }

    private sealed record RowCounts(int TotalRows,
                                    int Imported,
                                    int Suppressed,
                                    int Skipped,
                                    int PossibleDuplicates,
                                    int ExactOverrides);

    private sealed record DuplicateSnapshot(IReadOnlyList<ImportReviewRowRecord> Rows);

    private sealed record RowDecision(bool Skip, bool Override);

    private sealed record IncomingRow(int Index,
                                      Guid RowId,
                                      int SourceRowNumber,
                                      DateOnly Date,
                                      long Cents,
                                      string NormalizedDescription,
                                      string Description,
                                      string IdentityKey,
                                      string? Namespace,
                                      string? Value,
                                      bool DescriptionUnavailable);

    private sealed record ExistingRow(Guid Id,
                                      string IdentityKey,
                                      int OccurrenceIndex,
                                      DateOnly Date,
                                      long Cents,
                                      string NormalizedDescription,
                                      string Description,
                                      string? Namespace,
                                      string? Value,
                                      string SourceType,
                                      bool DescriptionUnavailable,
                                      string DescriptionProvenance,
                                      Guid StatementImportId,
                                      int Version);

    private sealed record Candidate(string CandidateId,
                                    string Source,
                                    string? ImportId,
                                    DateOnly Date,
                                    long Cents,
                                    string Description,
                                    double Similarity,
                                    string[] Reasons,
                                    bool ExistingDescriptionUnavailable,
                                    bool ExistingDescriptionReplaceable);

    private sealed class MutableSnapshot(ParsedStatementRow row)
    {
        public ParsedStatementRow Row { get; } = row;
        public string DuplicateState { get; set; } = "none";
        public List<string> Reasons { get; } = [];
        public List<Guid> MatchingTransactionIds { get; } = [];
        public List<Guid> MatchingImportIds { get; } = [];
        public List<Candidate> NearCandidates { get; } = [];
        public List<ReconciliationEdge> Edges { get; } = [];
        public List<Guid> SuggestedTagIds { get; } = [];
        public Dictionary<Guid, SuggestionEvidence> SuggestedTagEvidence { get; } = [];
        public Guid? SuggestedCategoryId { get; set; }
        public SuggestionEvidence? SuggestedCategoryEvidence { get; set; }
        public string? WithinFileGroup { get; set; }
        public string WithinFileState { get; set; } = "none";
    }

    private sealed record ReceiptRecord(Guid Id,
                                        Guid CustomerId,
                                        Guid OperationId,
                                        Guid FinancialAccountId,
                                        string RequestDigest,
                                        string State,
                                        Guid? StatementImportId,
                                        string ResultJson,
                                        string? DeletionDigest,
                                        long? DeletionExpectedCount);

    private sealed class AccountLockRow
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public bool IsArchived { get; set; }
        public long ImportVersion { get; set; }
    }

    private sealed class QuotaUsageRow
    {
        public long OpenReviews { get; set; }
        public long UsedPayload { get; set; }
    }

    private sealed class ReviewHeaderRow
    {
        public string? ReconciliationCounts { get; set; }
        public Guid Id { get; set; }
        public Guid FinancialAccountId { get; set; }
        public string SourceKind { get; set; } = string.Empty;
        public string? SourceFilename { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? EndDate { get; set; }
        public int Version { get; set; }
        public string Status { get; set; } = string.Empty;
        public DateTime ExpiresAt { get; set; }
        public long AccountImportVersion { get; set; }
        public string StatementFingerprint { get; set; } = string.Empty;
        public string SummaryHash { get; set; } = string.Empty;
        public int TotalRows { get; set; }
        public int ImportedCount { get; set; }
        public int SuppressedCount { get; set; }
        public int SkippedCount { get; set; }
        public int InvalidUnskippedCount { get; set; }
        public int DescriptionDecisionCount { get; set; }
        public int AmbiguousMatchPendingCount { get; set; }
        public int WithinFilePendingCount { get; set; }
        public int PossibleDuplicateCount { get; set; }
        public int ExactOverrideCount { get; set; }
        public int CategorisedCount { get; set; }
        public bool StatementOverride { get; set; }
        public int StatementOverrideCount { get; set; }
        public long PayloadBytes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed class ReviewRowText
    {
        public string? ReconciliationState { get; set; }
        public Guid RowId { get; set; }
        public int SourceLine { get; set; }
        public int? SourcePage { get; set; }
        public int SourceRowNumber { get; set; }
        public string RawValues { get; set; } = "{}";
        public DateOnly? TransactionDate { get; set; }
        public string Description { get; set; } = string.Empty;
        public string NormalizedDescription { get; set; } = string.Empty;
        public long? AmountCents { get; set; }
        public string ValidationCodes { get; set; } = "[]";
        public string Warnings { get; set; } = "[]";
        public string? SourceIdNamespace { get; set; }
        public string? SourceIdValue { get; set; }
        public string DuplicateState { get; set; } = string.Empty;
        public string DuplicateReasons { get; set; } = "[]";
        public string MatchingTransactionIds { get; set; } = "[]";
        public string MatchingImportIds { get; set; } = "[]";
        public string NearCandidates { get; set; } = "[]";
        public int NearCandidateTotal { get; set; }
        public string? WithinFileGroup { get; set; }
        public string WithinFileState { get; set; } = string.Empty;
        public bool Skip { get; set; }
        public bool Override { get; set; }
        public Guid? ReplaceTransactionId { get; set; }
        public bool KeepWithoutDescription { get; set; }
        public string SuggestedTagIds { get; set; } = "[]";
        public string SelectedTagIds { get; set; } = "[]";
        public string SuggestedTagEvidence { get; set; } = "{}";
        public Guid? SuggestedCategoryId { get; set; }
        public string? SuggestedCategoryEvidence { get; set; }
        public Guid? SelectedCategoryId { get; set; }
        public bool CategoryDecided { get; set; }
    }

    private sealed class ReceiptRow
    {
        public Guid Id { get; set; }
        public Guid CustomerId { get; set; }
        public Guid OperationId { get; set; }
        public Guid FinancialAccountId { get; set; }
        public string RequestDigest { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public Guid? StatementImportId { get; set; }
        public string ResultJson { get; set; } = "{}";
        public string? DeletionDigest { get; set; }
        public long? DeletionExpectedCount { get; set; }
    }

    private sealed class StatementSummaryRow
    {
        public string? ReconciliationCounts { get; set; }
        public int ActiveDecisions { get; set; }
        public Guid Id { get; set; }
        public Guid FinancialAccountId { get; set; }
        public string SourceType { get; set; } = string.Empty;
        public string StatementLabel { get; set; } = string.Empty;
        public string? SourceFilename { get; set; }
        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }
        public int TotalRows { get; set; }
        public int ImportedCount { get; set; }
        public int SuppressedCount { get; set; }
        public int SkippedCount { get; set; }
        public int PossibleDuplicateCount { get; set; }
        public int ExactOverrideCount { get; set; }
        public int StatementOverrideCount { get; set; }
        public bool IsHidden { get; set; }
        public int Version { get; set; }
        public long LiveHiddenCount { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
